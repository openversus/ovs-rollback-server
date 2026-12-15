#!/usr/bin/env bash
# Synthetic players, each behind its own P2P node, on the local bench.
#
#   p2p-bench.sh up        publish the node, start synthetic players $PLAYERS (default "1 2": they queue 1v1 and match
#                          each other; PLAYERS=1 for a game against the OpenVersus client, which brings its own node),
#                          and start a node in each player's network namespace; the player connects to 127.0.0.1:57000,
#                          its node, and reports that port at /api/identify as the client does.
#                          Per-player settings: SYNTHETIC_ARGS_N (exported), e.g. SYNTHETIC_ARGS_3="--Queue:Mode casual".
#   p2p-bench.sh logs N    follow player N's node
#   p2p-bench.sh rdv       follow the rendezvous
#   p2p-bench.sh down      stop the nodes and the players (and a rendezvous this script started)
#
# Each node writes its input records (Node__InputRecordDirectory=/records, one file per match from the mesh build on;
# the host-design node ignores the setting) to $LOGS/records/N on this machine. LOGS defaults to /tmp/p2p-bench.
#   p2p-bench.sh compare MATCHID   run OVSRollbackNode/tools/compare-input-records.py (python3 -I) over every node's
#                          record of that match, $LOGS/records/*/MATCHID.*.inputs; exits with the comparer's code
#                          (2 when the comparer or the records are missing). COMPARER=<path> runs another script.
# Faults, from a throwaway container in player N's network namespace with NET_ADMIN (image ovs-bench-nettools, alpine
# with iproute2 and iptables, built on first use); no privileges on this machine are needed:
#   p2p-bench.sh netem N ARGS...   tc netem on that namespace's eth0, e.g. netem 2 delay 40ms 10ms loss 2%. It shapes
#                          everything the namespace sends on the network: the node's peer and rendezvous traffic and the
#                          player's HTTP and websocket (the game-to-node hop is loopback and is not shaped).
#   p2p-bench.sh netem N clear     remove it
#   p2p-bench.sh cut A B   drop every UDP datagram between players A's and B's namespaces, both ways (iptables INPUT and
#                          OUTPUT in each); the players never send UDP to each other, so this cuts only the node-to-node
#                          path. Their traffic with the rendezvous, the relay and the stack is untouched.
#   p2p-bench.sh uncut A B remove those rules
#   p2p-bench.sh deafen N  drop every UDP datagram arriving in player N's namespace from each other running player's
#                          address (iptables INPUT only, in one call): N's node hears no peer but still sends to them.
#   p2p-bench.sh deafen N off   remove those rules
#   p2p-bench.sh mute N    the mirror of deafen: drop every UDP datagram leaving player N's namespace for each other
#                          running player's address (iptables OUTPUT only, in one call): N's node hears its peers, they hear nothing from it.
#   p2p-bench.sh mute N off     remove those rules
#   p2p-bench.sh kill N    SIGKILL node N's container (a vanished node); its player keeps running, and the stopped
#                          container keeps its log until down.
#
# Fallback test: NO_RDV=1 RELAY=<gateway>:57000 p2p-bench.sh up points the nodes at a dead rendezvous port; after
# the punch timeout both forward to the bench's rollback server on the host, as the relay. NODE_ENV (every node) and
# NODE_ENV_N (node N only, exported) add docker -e options, e.g. NODE_ENV_4="-e Node__Rendezvous=<gateway>:9" leaves only
# node 4 without a rendezvous. NODE_IMAGE_N (node N only, exported) runs node N from another image instead of the one
# `up` builds, e.g. NODE_IMAGE_1=ovs-rollback-node-released for a match that mixes two node versions; the container
# keeps its name, so logs, kill and down work as before.
#
# Needs the bench's compose stack up (ovs-http-server local/compose/bench-compose.sh ps) and
# ~/git/ovs-synthetic-client. The players join the stack's network (NETWORK, default ovs; run.sh) and the nodes share
# their namespaces: they reach the match flow through the router (NODE_SERVER, default http://router:8000), and the
# rendezvous and the relay, which run on the host's network, at the network's gateway. The stack's rendezvous
# (openversus-rendezvous-1) is used when it runs; otherwise this script starts one on the host (UDP 41235). A game on
# this machine is seen by the rendezvous at the address its node used to reach it: for a game against these players,
# the client's P2PRegistry must be an address of this machine that a container can reach (not 127.0.0.1), or the
# rendezvous hands the players' nodes a loopback address. The bench's own rollback server on the host's UDP 57000 is
# not used: each node is the rollback server for its player, and the host node runs the engine for both. Match config
# comes from the bench's /ovs_register (checked by match key).
# The bench's nodes are unlocked (every per-node override above keeps working) and trust the bench's own key pair,
# local/pki/bench (made here on first use if missing); the bench's match flow signs with its private half (the stack
# mounts this directory at /keys: OVS_KEYS_DIR).
set -euo pipefail
cd "$(dirname "$0")/../.."

SYNTHETIC=${SYNTHETIC:-$HOME/git/ovs-synthetic-client}
export NETWORK=${NETWORK:-ovs}
NODE_SERVER=${NODE_SERVER:-http://router:8000}
STACK_RDV=${STACK_RDV:-openversus-rendezvous-1}
IMAGE=ovs-rollback-node
RDV_PORT=${RDV_PORT:-41235}
GAME_PORT=${GAME_PORT:-57000}
LOGS=${LOGS:-/tmp/p2p-bench}
mkdir -p "$LOGS"
LOGS=$(cd "$LOGS" && pwd)   # absolute: docker -v needs it
TOOLS=ovs-bench-nettools

BENCH_KEYS=${BENCH_KEYS:-local/pki/bench}
publish() {
  [ -f "$BENCH_KEYS/node-config-public-key.txt" ] || OVSRollbackNode/tools/new-signing-key.sh "$BENCH_KEYS" >/dev/null
  dotnet publish OVSRollbackNode/OVSRollbackNode.csproj -c Release -r linux-x64 --self-contained false -p:PublishReadyToRun=false \
    -p:NodeUnlocked=true "-p:NodeTrust=$NODE_SERVER $(tr -d '[:space:]' < "$BENCH_KEYS/node-config-public-key.txt")" -o out/node --nologo -v q
  stack_rdv || dotnet publish OVSRendezvous/OVSRendezvous.csproj -c Release -o out/rendezvous --nologo -v q
  docker build -q -t "$IMAGE" -f OVSRollbackNode/Dockerfile . >/dev/null
}

gateway() {
  docker network inspect -f '{{range .IPAM.Config}}{{.Gateway}}{{end}}' "$NETWORK"
}

# Whether the stack's rendezvous is running.
stack_rdv() {
  [ "$(docker inspect -f '{{.State.Running}}' "$STACK_RDV" 2>/dev/null)" = true ]
}

# Runs a shell command in player N's network namespace (which its node shares), with NET_ADMIN on that namespace.
in_netns() {
  local n=$1; shift
  docker image inspect "$TOOLS" >/dev/null 2>&1 \
    || printf 'FROM alpine:3.20\nRUN apk add --no-cache iproute2 iptables\n' | docker build -q -t "$TOOLS" - >/dev/null
  docker run --rm --cap-add NET_ADMIN --network "container:ovs-synthetic-$n" "$TOOLS" sh -c "$*"
}

# Player N's address on the stack's network (its node's too).
address() {
  local ip
  ip=$(docker inspect -f "{{(index .NetworkSettings.Networks \"$NETWORK\").IPAddress}}" "ovs-synthetic-$1" 2>/dev/null) || true
  [ -n "$ip" ] || { echo "no player $1 on $NETWORK" >&2; exit 1; }
  echo "$ip"
}

case "${1:-}" in
  up)
    if ! docker network inspect "$NETWORK" >/dev/null 2>&1; then
      echo "no network $NETWORK: is the bench stack up?" >&2
      exit 1
    fi
    publish
    # The rendezvous, on this machine, reachable from the containers at the network's gateway.
    if [ "${NO_RDV:-}" = 1 ]; then
      echo "NO_RDV: no rendezvous; nodes point at a dead port and must fall back to ${RELAY:-nothing}"
    elif stack_rdv; then
      echo "rendezvous: the stack's ($STACK_RDV)"
    elif [ -f "$LOGS/rendezvous.pid" ] && kill -0 "$(cat "$LOGS/rendezvous.pid")" 2>/dev/null; then
      echo "rendezvous already running (pid $(cat "$LOGS/rendezvous.pid"))"
    else
      nohup dotnet out/rendezvous/OVS.Rollback.Rendezvous.dll "$RDV_PORT" >"$LOGS/rendezvous.log" 2>&1 &
      echo $! >"$LOGS/rendezvous.pid"
      echo "rendezvous: pid $! on UDP $RDV_PORT"
    fi
    PLAYERS=${PLAYERS:-1 2}
    # The players: each connects to its own loopback instead of the address the notification names. A host node
    # answers its game only once every peer path is open, and a real game sends its first NewConnection some 15 s
    # after the perks lock (map loading); the synthetic connects at once, so it waits like the real game does (45 s).
    # shellcheck disable=SC2086
    SYNTHETIC_ARGS="${SYNTHETIC_ARGS:-} --Rollback:Host 127.0.0.1 --Rollback:ConnectTimeoutSeconds 45 --Node:Port $GAME_PORT" "$SYNTHETIC/run.sh" up $PLAYERS
    GW=$(gateway)
    RDV="$GW:$RDV_PORT"; [ "${NO_RDV:-}" = 1 ] && RDV="$GW:9"
    for n in $PLAYERS; do
      own="NODE_ENV_$n"
      image="NODE_IMAGE_$n"
      docker rm -f "$IMAGE-$n" >/dev/null 2>&1 || true
      mkdir -p "$LOGS/records/$n"
      docker run -d --name "$IMAGE-$n" --network "container:ovs-synthetic-$n" \
        -v "$LOGS/records/$n:/records" -e Node__InputRecordDirectory=/records \
        -e Server__BaseUrl="$NODE_SERVER" -e OVS_SERVER="$NODE_SERVER" \
        -e Node__Rendezvous="$RDV" -e Node__RelayFallback="${RELAY:-}" \
        ${NODE_ENV:-} ${!own:-} "${!image:-$IMAGE}" "$GAME_PORT" >/dev/null
      echo "node $n: in player $n's namespace, game port $GAME_PORT, image ${!image:-$IMAGE}"
    done
    ;;
  logs)
    docker logs -f "$IMAGE-${2:?player number}"
    ;;
  rdv)
    if stack_rdv; then docker logs -f "$STACK_RDV"; else tail -f "$LOGS/rendezvous.log"; fi
    ;;
  down)
    ids=$(docker ps -aq --filter "name=^$IMAGE-")
    # shellcheck disable=SC2086
    [ -n "$ids" ] && docker rm -f $ids >/dev/null
    "$SYNTHETIC/run.sh" down
    if [ -f "$LOGS/rendezvous.pid" ]; then kill "$(cat "$LOGS/rendezvous.pid")" 2>/dev/null || true; rm -f "$LOGS/rendezvous.pid"; fi
    echo "stopped"
    ;;
  compare)
    match=${2:?match id}
    comparer=${COMPARER:-OVSRollbackNode/tools/compare-input-records.py}
    if [ ! -f "$comparer" ]; then
      echo "compare: $comparer does not exist in this checkout; nothing compared" >&2
      exit 2
    fi
    shopt -s nullglob
    records=("$LOGS"/records/*/"$match".*.inputs)
    if [ ${#records[@]} -eq 0 ]; then
      echo "compare: no records for match $match under $LOGS/records" >&2
      exit 2
    fi
    exec python3 -I "$comparer" "${records[@]}"
    ;;
  netem)
    n=${2:?player number}; shift 2
    [ $# -gt 0 ] || { echo "netem N ARGS... | netem N clear" >&2; exit 1; }
    if [ "$1" = clear ]; then
      in_netns "$n" "tc qdisc del dev eth0 root"
      echo "netem $n: cleared"
    else
      in_netns "$n" "tc qdisc replace dev eth0 root netem $* && tc qdisc show dev eth0"
    fi
    ;;
  cut|uncut)
    a=${2:?player A}; b=${3:?player B}
    op=-I; [ "$1" = uncut ] && op=-D
    ipa=$(address "$a"); ipb=$(address "$b")
    in_netns "$a" "iptables $op OUTPUT -p udp -d $ipb -j DROP && iptables $op INPUT -p udp -s $ipb -j DROP"
    in_netns "$b" "iptables $op OUTPUT -p udp -d $ipa -j DROP && iptables $op INPUT -p udp -s $ipa -j DROP"
    echo "$1 $a ($ipa) <-> $b ($ipb): UDP"
    ;;
  deafen)
    n=${2:?player number}
    op=-I; [ "${3:-}" = off ] && op=-D
    rules=""
    for name in $(docker ps --format '{{.Names}}' --filter "name=^ovs-synthetic-"); do
      other=${name#ovs-synthetic-}
      [ "$other" = "$n" ] && continue
      rules="$rules iptables $op INPUT -p udp -s $(address "$other") -j DROP &&"
    done
    [ -n "$rules" ] || { echo "deafen $n: no other player runs" >&2; exit 1; }
    in_netns "$n" "$rules iptables -S INPUT"
    echo "deafen $n${3:+ $3}: UDP in from every other player"
    ;;
  mute)
    n=${2:?player number}
    op=-I; [ "${3:-}" = off ] && op=-D
    rules=""
    for name in $(docker ps --format '{{.Names}}' --filter "name=^ovs-synthetic-"); do
      other=${name#ovs-synthetic-}
      [ "$other" = "$n" ] && continue
      rules="$rules iptables $op OUTPUT -p udp -d $(address "$other") -j DROP &&"
    done
    [ -n "$rules" ] || { echo "mute $n: no other player runs" >&2; exit 1; }
    in_netns "$n" "$rules iptables -S OUTPUT"
    echo "mute $n${3:+ $3}: UDP out to every other player"
    ;;
  kill)
    n=${2:?player number}
    docker kill "$IMAGE-$n" >/dev/null
    echo "node $n killed (player $n still runs)"
    ;;
  *)
    sed -n '2,56p' "$0"
    exit 1
    ;;
esac

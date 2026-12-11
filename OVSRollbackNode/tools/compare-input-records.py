#!/usr/bin/env python3
"""Checks that input records of one match agree.

Usage: python3 -I compare-input-records.py FILE FILE...

Each FILE is an engine's input record (RollbackServer.InputRecordDirectory): one "slot frame word" line per frame
sent, slot and frame in decimal, word as 8 hex digits. Every (slot, frame) present in two or more files must carry
one word in all of them.

Exit 0: they agree; prints, per slot, the shared frame range and how many frames are shared.
Exit 1: a difference; prints the first 10 (a file that holds one (slot, frame) twice with two words counts too).
Exit 2: fewer than two files, a file that cannot be read, a line that is not "slot frame word", or no (slot, frame)
        present in two or more files.
"""

import sys

MAX_SHOWN = 10


class BadRecord(Exception):
    pass


def read_record(path):
    """Returns ({(slot, frame): word}, [differences inside the file])."""
    words = {}
    inner = []
    try:
        with open(path, "r", encoding="ascii", newline=None) as f:
            for number, line in enumerate(f, 1):
                text = line.strip()
                if not text:
                    continue
                parts = text.split()
                if (len(parts) != 3 or not parts[0].isdigit() or not parts[1].isdigit() or len(parts[2]) != 8
                        or any(c not in "0123456789abcdefABCDEF" for c in parts[2])):
                    raise BadRecord("%s:%d: not a 'slot frame word' line: %r" % (path, number, text))
                key = (int(parts[0]), int(parts[1]))
                word = int(parts[2], 16)
                old = words.get(key)
                if old is None:
                    words[key] = word
                elif old != word:
                    inner.append("slot %d frame %d: %s has both %08x and %08x" % (key[0], key[1], path, old, word))
    except (OSError, UnicodeDecodeError) as e:
        raise BadRecord("%s: cannot read: %s" % (path, e))
    return words, inner


def main(argv):
    if len(argv) < 2:
        print("usage: compare-input-records.py FILE FILE...", file=sys.stderr)
        return 2

    records = []
    differences = []
    try:
        for path in argv:
            words, inner = read_record(path)
            records.append((path, words))
            differences.extend(inner)
    except BadRecord as e:
        print(e, file=sys.stderr)
        return 2

    # (slot, frame) -> [(path, word), ...] for every file that holds it.
    holders = {}
    for path, words in records:
        for key, word in words.items():
            holders.setdefault(key, []).append((path, word))

    shared = sorted(key for key, held in holders.items() if len(held) >= 2)
    for key in shared:
        held = holders[key]
        first_path, first_word = held[0]
        for path, word in held[1:]:
            if word != first_word:
                differences.append("slot %d frame %d: %s has %08x, %s has %08x"
                                   % (key[0], key[1], first_path, first_word, path, word))

    if differences:
        print("%d difference(s); the first %d:" % (len(differences), min(len(differences), MAX_SHOWN)))
        for text in differences[:MAX_SHOWN]:
            print("  " + text)
        return 1

    if not shared:
        print("no (slot, frame) is present in two or more files", file=sys.stderr)
        return 2

    by_slot = {}
    for slot, frame in shared:
        low, high, count = by_slot.get(slot, (frame, frame, 0))
        by_slot[slot] = (min(low, frame), max(high, frame), count + 1)
    print("%d files agree on %d shared (slot, frame):" % (len(records), len(shared)))
    for slot in sorted(by_slot):
        low, high, count = by_slot[slot]
        print("  slot %d: frames %d..%d, %d shared" % (slot, low, high, count))
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))

// MeshInputLog.cs
namespace OVS.Rollback.P2P
{
    /// <summary>
    /// Every input word of every slot that this node holds for a mesh match, kept for the whole match (no pruning: a
    /// peer may ask for any frame it lacks, and a fix may land on any frame). Mesh frames are numbered from 1, so frame
    /// 0 is never held and a frontier of 0 means nothing held. Frames may arrive in any order and by any route; only
    /// the contiguous run from frame 1 is handed on (to the engine, to peers, to TryGet), so every node tells its game
    /// the same words in the same order. A word, once held, never changes: a different word offered for a held frame
    /// is ignored and counted in <see cref="Conflicts"/>, which must stay 0 (anything else is a bug or a forgery).
    /// Freeze and Fix carry out "Leaving and vanishing": a frozen slot takes nothing past what it holds, so the
    /// coordinator can fix it at the highest frame any node reports; a fixed slot takes nothing past the fix.
    /// </summary>
    public sealed class MeshInputLog(int teamSlots)
    {
        private sealed class SlotLog
        {
            /// <summary>The contiguous run: frame f is at index f - 1.</summary>
            public readonly List<uint> Run = [];
            /// <summary>Frames held past a gap, waiting for the frames before them.</summary>
            public readonly Dictionary<uint, uint> Ahead = [];
            /// <summary>Frames above this are not taken: uint.MaxValue while neither frozen nor fixed.</summary>
            public uint Limit = uint.MaxValue;
            public bool Frozen, Fixed;
            public uint FixedAt;
            public uint Frontier => (uint)Run.Count;
        }

        private readonly SlotLog[] _slots = CreateSlots(teamSlots);

        private static SlotLog[] CreateSlots(int count)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            var slots = new SlotLog[count];
            for (int i = 0; i < count; i++) slots[i] = new SlotLog();
            return slots;
        }

        /// <summary>Offers of a different word for a frame already held. Must stay 0.</summary>
        public int Conflicts { get; private set; }

        /// <summary>The highest frame held contiguously from frame 1; 0: none.</summary>
        public uint Frontier(int slot) => _slots[slot].Frontier;

        /// <summary>
        /// Stores the frames (frame 0 is dropped: mesh frames start at 1). Frames that leave a gap are kept but are not
        /// contiguous. Returns true and the frames that became contiguous by this call (start, values), in order, when
        /// there are any; otherwise false, start 0 and an empty array.
        /// </summary>
        public bool Offer(int slot, uint start, ReadOnlySpan<uint> values, out uint newStart, out uint[] newValues)
        {
            var s = _slots[slot];
            uint before = s.Frontier;
            for (int i = 0; i < values.Length; i++)
            {
                ulong frame = (ulong)start + (ulong)i;
                if (frame == 0) continue;
                if (frame > s.Limit) break;   // frames only rise from here
                Store(s, (uint)frame, values[i]);
            }

            // Pull in what waited behind the gap that just closed.
            while (s.Frontier < s.Limit && s.Ahead.Remove(s.Frontier + 1, out var next))
                s.Run.Add(next);

            uint after = s.Frontier;
            if (after == before)
            {
                newStart = 0;
                newValues = [];
                return false;
            }
            newStart = before + 1;
            newValues = s.Run.GetRange((int)before, (int)(after - before)).ToArray();
            return true;
        }

        private void Store(SlotLog s, uint frame, uint word)
        {
            uint frontier = s.Frontier;
            if (frame <= frontier)
            {
                if (s.Run[(int)(frame - 1)] != word) Conflicts++;
            }
            else if (frame == frontier + 1)
            {
                // A frame that had waited ahead keeps the word it arrived with first.
                if (s.Ahead.Remove(frame, out var waiting))
                {
                    if (waiting != word) Conflicts++;
                    word = waiting;
                }
                s.Run.Add(word);
            }
            else if (s.Ahead.TryGetValue(frame, out var held))
            {
                if (held != word) Conflicts++;
            }
            else
            {
                s.Ahead[frame] = word;
            }
        }

        /// <summary>The word of a frame in the contiguous run. False for frame 0 and for anything past the frontier.</summary>
        public bool TryGet(int slot, uint frame, out uint word)
        {
            var s = _slots[slot];
            if (frame == 0 || frame > s.Frontier)
            {
                word = 0;
                return false;
            }
            word = s.Run[(int)(frame - 1)];
            return true;
        }

        /// <summary>Copies the contiguous frames after <paramref name="after"/>, up to into.Length; returns how many.</summary>
        public int CopyRun(int slot, uint after, Span<uint> into)
        {
            var s = _slots[slot];
            if (after >= s.Frontier) return 0;
            int count = (int)Math.Min((ulong)into.Length, (ulong)(s.Frontier - after));
            for (int i = 0; i < count; i++) into[i] = s.Run[(int)after + i];
            return count;
        }

        /// <summary>
        /// From now Offer ignores frames beyond the current Frontier(slot) (a fix later moves that limit to the fix).
        /// Frames already held past a gap stay, but cannot become contiguous while frozen.
        /// </summary>
        public void Freeze(int slot)
        {
            var s = _slots[slot];
            if (s.Frozen) return;
            s.Frozen = true;
            if (!s.Fixed) s.Limit = s.Frontier;
        }

        public bool IsFrozen(int slot) => _slots[slot].Frozen;

        /// <summary>
        /// A frozen slot that is not fixed takes frames up to <paramref name="lastFrame"/> from now on, without being
        /// fixed (the coordinator fetching what a node reported holding, before it fixes the slot there). The limit only
        /// rises; a slot not frozen, or fixed, is left as it is. Frames already held past a gap up to the new limit become
        /// contiguous at once: returns true and those (start, values), as Offer does; otherwise false, 0 and an empty array.
        /// </summary>
        public bool AcceptFrozenUpTo(int slot, uint lastFrame, out uint newStart, out uint[] newValues)
        {
            var s = _slots[slot];
            newStart = 0;
            newValues = [];
            if (!s.Frozen || s.Fixed || lastFrame <= s.Limit) return false;
            s.Limit = lastFrame;
            uint before = s.Frontier;
            while (s.Frontier < s.Limit && s.Ahead.Remove(s.Frontier + 1, out var next))
                s.Run.Add(next);
            if (s.Frontier == before) return false;
            newStart = before + 1;
            newValues = s.Run.GetRange((int)before, (int)(s.Frontier - before)).ToArray();
            return true;
        }

        /// <summary>
        /// Offer takes frames &lt;= <paramref name="lastFrame"/> only, also when frozen (the nodes fetch what they lack
        /// up to the fix from each other). Frames held past a gap beyond the fix are dropped, so they can never become
        /// contiguous. A contiguous run already past the fix is left as it is: those frames have been handed on.
        /// </summary>
        public void Fix(int slot, uint lastFrame)
        {
            var s = _slots[slot];
            s.Fixed = true;
            s.FixedAt = lastFrame;
            s.Limit = lastFrame;
            foreach (var frame in s.Ahead.Keys.Where(f => f > lastFrame).ToList())
                s.Ahead.Remove(frame);
        }

        public bool IsFixed(int slot) => _slots[slot].Fixed;

        /// <summary>The frame the slot was fixed at; 0 while not fixed.</summary>
        public uint FixedAt(int slot) => _slots[slot].FixedAt;
    }
}

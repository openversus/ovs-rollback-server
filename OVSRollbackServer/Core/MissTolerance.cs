// MissTolerance.cs
namespace OVS.Rollback.Core
{
    /// <summary>
    /// The pure rule for a slot's miss count after the engine predicts it (the per-slot loop outside mesh mode). A
    /// predicted frame is stored with TryAdd, as real inputs are, so a real input that arrives after its frame was
    /// predicted is dropped. If the count stayed at the tolerance, the slot would be predicted up to the horizon on
    /// every tick and a player whose inputs trail the horizon would never get a real frame in again. A player who is
    /// still sending therefore gets a fresh tolerance window after each prediction burst; a silent one does not.
    /// </summary>
    internal static class MissTolerance
    {
        /// <summary>
        /// True when the slot's owner sent an Input message within the tolerance window (toleranceFrames ticks).
        /// </summary>
        public static bool HeardRecently(double sinceLastInputMs, uint toleranceFrames, float tickIntervalMs) =>
            sinceLastInputMs <= toleranceFrames * tickIntervalMs;

        /// <summary>
        /// The miss count to keep after a prediction burst: restarted when the owner was heard from recently,
        /// otherwise unchanged (the slot is predicted again on the next tick).
        /// </summary>
        public static uint AfterPrediction(uint missedCount, bool ownerHeardRecently) =>
            ownerHeardRecently ? 0u : missedCount;
    }
}

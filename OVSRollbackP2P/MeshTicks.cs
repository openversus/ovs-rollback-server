// MeshTicks.cs
namespace OVS.Rollback.P2P
{
    /// <summary>
    /// Converts between Stopwatch ticks (what the engine takes) and microseconds (what the mesh takes), exactly for any
    /// non-negative input. The plain <c>ticks * 1_000_000 / frequency</c> overflows a long on Linux, where the frequency
    /// is 1,000,000,000, after about two and a half hours of uptime; the product is done in 128 bits here.
    /// </summary>
    public static class MeshTicks
    {
        private const long MicrosPerSecond = 1_000_000;

        /// <summary>Stopwatch ticks at <paramref name="frequency"/> ticks a second to whole microseconds (rounded down).</summary>
        public static long ToMicros(long stopwatchTicks, long frequency)
            => (long)((Int128)stopwatchTicks * MicrosPerSecond / frequency);

        /// <summary>Microseconds to Stopwatch ticks at <paramref name="frequency"/> ticks a second (rounded down).</summary>
        public static long ToTicks(long micros, long frequency)
            => (long)((Int128)micros * frequency / MicrosPerSecond);
    }
}

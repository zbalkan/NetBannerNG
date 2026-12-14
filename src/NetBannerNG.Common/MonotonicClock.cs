using System.Diagnostics;

namespace NetBannerNG.Common
{
    /// <summary>Process-relative monotonic elapsed time for deadlines and debounce.</summary>
    public static class MonotonicClock
    {
        private static readonly Stopwatch Clock = Stopwatch.StartNew();

        public static TimeSpan Elapsed => Clock.Elapsed;
    }
}

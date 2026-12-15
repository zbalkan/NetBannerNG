using System.Diagnostics;
using System.Diagnostics.Tracing;

namespace NetBannerNG.Common
{
    /// <summary>Opt-in ETW timings for the desktop rendering pipeline.</summary>
    [EventSource(Name = "NetBannerNG-Rendering", Guid = "BDBD6677-5E50-4E32-9B40-953AA4F4F27B")]
    public sealed class RenderingTelemetry : EventSource
    {
        public static RenderingTelemetry Log { get; } = new();

        private RenderingTelemetry() { }

        [Event(1, Level = EventLevel.Informational)]
        public void Operation(string operation, string surface, long elapsedMicroseconds)
        {
            if (IsEnabled())
            {
                WriteEvent(1, operation, surface, elapsedMicroseconds);
            }
        }

        // Disabled sessions do not allocate a timing scope or take a timestamp.
        [NonEvent]
        public static IDisposable? Measure(string operation, string surface = "") =>
            Log.IsEnabled() ? new Measurement(operation, surface) : null;

        [NonEvent]
        public static void Mark(string operation, string surface = "") =>
            Log.Operation(operation, surface, 0);

        private sealed class Measurement(string operation, string surface) : IDisposable
        {
            private readonly long _startedAt = Stopwatch.GetTimestamp();
            private int _disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                {
                    return;
                }

                var elapsedMicroseconds = (long)((Stopwatch.GetTimestamp() - _startedAt) * (1_000_000d / Stopwatch.Frequency));
                Log.Operation(operation, surface, elapsedMicroseconds);
            }
        }
    }
}

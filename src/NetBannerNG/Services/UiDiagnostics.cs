using System;
using System.Diagnostics;
using System.Threading.Tasks;

namespace NetBannerNG.Services
{
    internal static class UiDiagnostics
    {
        internal static Func<string, Task>? EventLogSinkAsync { get; set; }

        internal static void Report(string message)
        {
            Trace.TraceError(message);
            if (EventLogSinkAsync is { } sink)
            {
                _ = ForwardAsync(sink, message);
            }
        }

        private static async Task ForwardAsync(Func<string, Task> sink, string message)
        {
#pragma warning disable CA1031 // Diagnostics must not interrupt desktop recovery.
            try
            {
                await sink(message).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Trace.TraceError($"Failed to forward UI diagnostic: {ex.Message}");
            }
#pragma warning restore CA1031
        }
    }
}

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using NetBannerNG.Common.Extensions;
using NetBannerNG.Common.NamedPipes;
using NetBannerNG.Services;
using NetBannerNG.Utils;

[assembly: CLSCompliant(true)]

namespace NetBannerNG
{
    /// <summary>
    ///     Interaction logic for App.xaml
    /// </summary>
    public partial class App : Application, IDisposable
    {
        private static bool _isClosing;
        private static int _shutdownStarted;
        private bool disposedValue;
        private readonly AppLifecycleService _lifecycleService = new();

        internal static void ShutDownGracefully() => _ = ShutDownGracefullyAsync();

        internal static async Task ShutDownGracefullyAsync()
        {
            if (Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
            {
                _ = dispatcher.BeginInvoke(new Func<Task>(ShutDownGracefullyAsync));
                return;
            }

            if (Interlocked.Exchange(ref _shutdownStarted, 1) == 1)
            {
                return;
            }

#pragma warning disable CA1031 // Do not catch general exception types
            try
            {
                _isClosing = true;
#pragma warning disable CA2007 // Consider calling ConfigureAwait on the awaited task
                await ((App)Current!)._lifecycleService.ShutdownRuntimeAsync();
#pragma warning restore CA2007 // Consider calling ConfigureAwait on the awaited task
                Current?.Shutdown();
            }
            catch (Exception)
            {
                _isClosing = true;
                Current?.Shutdown();
            }
#pragma warning restore CA1031 // Do not catch general exception types
        }

        private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            UiDiagnostics.Report($"[DispatcherUnhandledException] {e.Exception}");
            // Do not continue executing an unknown, potentially inconsistent UI state.
            e.Handled = true;
            ShutDownGracefully();
        }

        protected override async void OnStartup(StartupEventArgs e)
        {
            DispatcherUnhandledException += OnDispatcherUnhandledException;
#pragma warning disable CA1031 // Do not catch general exception types
            try
            {
                if (!_lifecycleService.EnsureSingleInstance())
                {
                    DumpStartupAbort("EnsureSingleInstance");
                    ShutDownGracefully();
                    return;
                }

                var args = e?.Args ?? Array.Empty<string>();

                if (!AppLifecycleService.EnsureParentIsService())
                {
                    DumpStartupAbort("EnsureParentIsService");
                    ShutDownGracefully();
                    return;
                }

                // If no debugger is attached and the argument --debug was passed, launch the debugger.
                AppLifecycleService.TryLaunchDebugger(args);

#pragma warning disable CA2007 // Consider calling ConfigureAwait on the awaited task
                if (!await TryInitializePipeClientAsync(args))
                {
                    DumpStartupAbort("InitializePipeClientAsync");
                    return;
                }
#pragma warning restore CA2007 // Consider calling ConfigureAwait on the awaited task

                base.OnStartup(e);

#pragma warning disable CA2007 // Consider calling ConfigureAwait on the awaited task
                await _lifecycleService.InitializeRuntimeAsync();
                if (!await _lifecycleService.ReportReadyAsync())
                {
                    DumpStartupAbort("ReportReadyAsync");
                    ShutDownGracefully();
                    return;
                }
#pragma warning restore CA2007 // Consider calling ConfigureAwait on the awaited task
            }
            catch (Exception ex)
            {
#pragma warning disable CA2007 // Consider calling ConfigureAwait on the awaited task
                await Dump(ex);
#pragma warning restore CA2007 // Consider calling ConfigureAwait on the awaited task
                ShutDownGracefully();
            }
#pragma warning restore CA1031 // Do not catch general exception types
        }

        private async Task<bool> TryInitializePipeClientAsync(string[] args)
        {
            var pipeName = ResolvePipeName(args);
#pragma warning disable CA2007 // Consider calling ConfigureAwait on the awaited task
            var initialized = await _lifecycleService.InitializePipeClientAsync(pipeName);
#pragma warning restore CA2007 // Consider calling ConfigureAwait on the awaited task
            if (initialized)
            {
                return true;
            }

#pragma warning disable CA1849 // Call async methods when in an async method
            ShutDownGracefully();
#pragma warning restore CA1849 // Call async methods when in an async method
            return false;
        }

        private static string ResolvePipeName(string[] args)
        {
            var pipeArg = args.FirstOrDefault(a => a.StartsWith("--pipe=", StringComparison.OrdinalIgnoreCase));
            return pipeArg != null && PipeNaming.TryParsePipeName(pipeArg.Substring("--pipe=".Length), out var fromArg)
                ? fromArg
                : PipeNaming.ForSession((uint)Process.GetCurrentProcess().SessionId);
        }

        private static Task Dump(Exception ex)
        {
            var messageStack = ex.GetMessageStack();
            UiDiagnostics.Report($"[ApplicationException] {messageStack}");
            WriteLatestDiagnostic("netbannerng-last-dump.txt", messageStack);
            return Task.CompletedTask;
        }

#pragma warning disable CA1031 // Do not catch general exception types
        private static void DumpStartupAbort(string gate)
        {
            try
            {
                WriteLatestDiagnostic("netbannerng-last-abort.txt", $"Startup aborted at gate: {gate}{Environment.NewLine}PID={Process.GetCurrentProcess().Id}{Environment.NewLine}Session={Process.GetCurrentProcess().SessionId}{Environment.NewLine}When={DateTime.UtcNow:O}");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to write startup-abort marker for {gate}: {ex.Message}");
            }
        }
#pragma warning restore CA1031 // Do not catch general exception types

        private static void WriteLatestDiagnostic(string fileName, string message)
        {
            const int maxCharacters = 16384;
#pragma warning disable CA1031 // Diagnostics are best effort and must not interrupt shutdown.
            try
            {
                var path = Path.Combine(UserHelper.UserTempPath, fileName);
                File.WriteAllText(path, message.Length <= maxCharacters ? message : message.Substring(0, maxCharacters));
                Trace.TraceInformation($"Latest NetBannerNG diagnostic: {path}");
            }
            catch (Exception ex)
            {
                Trace.TraceError($"Unable to save NetBannerNG diagnostic: {ex.Message}");
            }
#pragma warning restore CA1031
        }

        private static bool TryBeginShutdown()
        {
            if (_isClosing)
            {
                return false;
            }

            _isClosing = true;
            return true;
        }

        private void Application_Exit(object sender, ExitEventArgs e)
        {
            if (!TryBeginShutdown())
            {
                return;
            }

            ShutDownGracefully();
        }

        private void Application_SessionEnding(object sender, SessionEndingCancelEventArgs e)
        {
            if (!TryBeginShutdown())
            {
                return;
            }

            ShutDownGracefully();
        }

        protected virtual void Dispose(bool disposing)
        {
            if (!disposedValue)
            {
                if (disposing)
                {
                    DispatcherUnhandledException -= OnDispatcherUnhandledException;
                    _lifecycleService?.Dispose();
                }

                disposedValue = true;
            }
        }

        public void Dispose()
        {
            // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }
    }
}
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows.Threading;
using NetBannerNG.Common;
using NetBannerNG.Common.AppBar;
using NetBannerNG.Utils;
using Monitor = NetBannerNG.Common.Monitor;

namespace NetBannerNG.Services
{
    internal sealed class DisplayOverlayOrchestratorRuntime : IDisplayOverlayOrchestrator
    {
        private readonly IMonitorLayoutPolicy _layoutPolicy;
        private readonly List<Monitor> _previousMonitors = new();
#pragma warning disable CA1859 // Use concrete types when possible for improved performance
        private readonly IMonitorSurfaceCatalog _surfaceCatalog;
#pragma warning restore CA1859 // Use concrete types when possible for improved performance
        private DispatcherTimer? _settingsTimer;
        private IReadOnlyDictionary<string, FullscreenSuppressionState>? _lastSuppression;
        private bool _cleanStart;
        private bool _isInitiated;
        private volatile bool _shutdownInProgress;

        internal DisplayOverlayOrchestratorRuntime()
            : this(new MonitorIdentityProvider(), new MonitorLayoutPolicyProvider())
        {
        }

        internal DisplayOverlayOrchestratorRuntime(IMonitorIdentity monitorIdentity, IMonitorLayoutPolicy layoutPolicy)
        {
            _layoutPolicy = layoutPolicy;
            _surfaceCatalog = new MonitorSurfaceCatalog(monitorIdentity);
        }

        public void ApplyFullscreenSuppressionStates(IReadOnlyDictionary<string, FullscreenSuppressionState> suppressionByGroup)
        {
            _lastSuppression = suppressionByGroup;
            var suppressedCount = suppressionByGroup.Count(kv => kv.Value.IsSuppressed);
            var appTaggedCount = suppressionByGroup.Count(kv => kv.Value.IsSuppressed && !string.IsNullOrWhiteSpace(kv.Value.AppName));
            Debug.WriteLine($"[EVT:4204][OverlayOrchestrator][Suppression][Apply] Updates={suppressionByGroup.Count} Suppressed={suppressedCount} Tagged={appTaggedCount}");
            foreach (var group in _surfaceCatalog.Snapshot())
            {
                var isFullscreen = suppressionByGroup.TryGetValue(group.GroupId, out var state) && state.IsSuppressed;
                group.SetSuppressed(isFullscreen);
            }
        }

        public void BeginShutdown()
        {
            _shutdownInProgress = true;
            if (_settingsTimer is not null)
            {
                _settingsTimer.Stop();
                _settingsTimer.Tick -= OnSettingsTick;
                _settingsTimer = null;
            }

            _lastSuppression = null;
            Debug.WriteLine($"[EVT:4208][OverlayOrchestrator][Shutdown][Begin] CatalogCount={_surfaceCatalog.Count} Initiated={_isInitiated}");
        }

        public void CloseAllSurfaces()
        {
            var groups = _surfaceCatalog.Snapshot(clear: true);
            Debug.WriteLine($"[EVT:4203][OverlayOrchestrator][Shutdown][CloseAll] Groups={groups.Count}");
            _isInitiated = false;
            using (AppBarFunctions.Batch())
            {
                foreach (var g in groups)
                {
                    g.Close();
                }
            }
        }

        public void Init(bool clean)
        {
            _shutdownInProgress = false;
            _cleanStart = clean;
            _ = Settings.Instance.Refresh();
            System.Windows.Application.Current.MainWindow = new Launcher();
            System.Windows.Application.Current.MainWindow.Show();
        }

        public void InitiateAllSurfaces()
        {
            if (_isInitiated)
            {
                return;
            }

            using var timing = RenderingTelemetry.Measure("Overlay.Initiate");
            ResetPreviousMonitors();
            var groupsToShow = _surfaceCatalog.Reconcile(_previousMonitors, _cleanStart);
            Debug.WriteLine($"[EVT:4201][OverlayOrchestrator][Reconcile][Initiate] MonitorCount={_previousMonitors.Count} GroupsToShow={groupsToShow.Count} CleanStart={_cleanStart}");
            ShowGroups(groupsToShow);
            if (_surfaceCatalog.HasPendingRecovery || _surfaceCatalog.Snapshot().Any(group => group.NeedsRecovery))
            {
                throw new InvalidOperationException("Initial monitor surfaces are not healthy.");
            }

            _isInitiated = true;
            _cleanStart = true;
            _settingsTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(5) };
            _settingsTimer.Tick += OnSettingsTick;
            _settingsTimer.Start();
        }

        private void OnSettingsTick(object? sender, EventArgs e) => RefreshCore(forceTopology: false);

        public void Refresh() => RefreshCore(forceTopology: true);

        private void RefreshCore(bool forceTopology)
        {
            using var timing = RenderingTelemetry.Measure(forceTopology ? "Overlay.TopologyRefresh" : "Overlay.SettingsTick");
            if (_shutdownInProgress)
            {
                return;
            }

#pragma warning disable CA1031 // A failed refresh must not stop scheduled recovery.
            try
            {
                var changes = Settings.Instance.Refresh();
                var recreate = (changes & SettingsChange.Layout) != 0;
                var groups = _surfaceCatalog.Snapshot();
                var recoveryDue = _surfaceCatalog.HasPendingRecovery || groups.Any(group => group.RecoveryDue);
                if (forceTopology || recreate || recoveryDue)
                {
                    using (AppBarFunctions.Batch())
                    {
                        ResetPreviousMonitors();
                        var groupsToShow = _surfaceCatalog.Reconcile(_previousMonitors, clean: false, recreateExisting: recreate);
                        ShowGroups(groupsToShow);
                        if (groupsToShow.Count > 0 && _lastSuppression is not null)
                        {
                            ApplyFullscreenSuppressionStates(_lastSuppression);
                        }
                    }
                }

                if (!recreate && (changes & SettingsChange.Presentation) != 0)
                {
                    foreach (var group in _surfaceCatalog.Snapshot())
                    {
                        foreach (var window in group.CreateLaunchEntries())
                        {
                            try
                            {
                                window.Render(false);
                            }
                            catch (Exception ex)
                            {
                                group.RecordRenderFailure("PresentationRefresh", ex);
                            }
                        }
                    }
                }

                _isInitiated = _surfaceCatalog.Count > 0;
            }
            catch (Exception ex)
            {
                UiDiagnostics.Report($"[OverlayOrchestrator][Refresh] {ex}");
            }
#pragma warning restore CA1031
        }
        private void ResetPreviousMonitors()
        {
            _previousMonitors.Clear();
            _previousMonitors.AddRange(Monitor.AllMonitors);
        }

        private void ShowGroups(IEnumerable<IMonitorSurfaceSet> groups)
        {
            using var timing = RenderingTelemetry.Measure("Overlay.ShowGroups");
            var orderedGroups = groups.OrderByDescending(g => g.Monitor.IsPrimary).ThenBy(g => g.Monitor.Bounds.Y).ThenBy(g => g.Monitor.Bounds.X).ToList();
            if (orderedGroups.Count == 0)
            {
                Debug.WriteLine("[EVT:4209][OverlayOrchestrator][ShowGroups][NoOp] Reason=NoGroups");
                return;
            }
            var stopwatch = Stopwatch.StartNew();
            long firstBannerShownAtMs = -1;

            foreach (var group in orderedGroups)
            {
                using var groupTiming = RenderingTelemetry.Measure("Group.Show", group.GroupId);
                var launchEntries = group.CreateLaunchEntries().ToList();
                using (AppBarFunctions.Batch())
                {
                    foreach (var window in launchEntries)
                    {
                        if (!group.TryShowWindow(window, out var error) && error != null)
                        {
                            Debug.WriteLine($"[EVT:4103][MonitorGroup][Show][{group.GroupId}] Window={window.GetType().Name} failed: {error}");
                        }
                    }

                    foreach (var window in launchEntries.Where(w => w.IsVisible))
                    {
#pragma warning disable CA1031 // Isolate per-surface layout failures.
                        try
                        {
                            _layoutPolicy.ApplyMonitorBounds(window, group.Monitor);
                            window.Render(true);
                            var shownAtMs = stopwatch.ElapsedMilliseconds;
                            if (firstBannerShownAtMs < 0 && window is Borders.Banner)
                            {
                                firstBannerShownAtMs = shownAtMs;
                                Debug.WriteLine($"[RenderPerf] First Banner shown at +{firstBannerShownAtMs}ms");
                            }
                        }
                        catch (Exception ex)
                        {
                            group.RecordRenderFailure("Layout", ex);
                        }
#pragma warning restore CA1031
                    }
                }

#pragma warning disable CA1031 // Keep other monitor groups independent.
                try
                {
                    group.ApplyPostDockVisualState();
                }
                catch (Exception ex)
                {
                    group.RecordRenderFailure("PostDock", ex);
                }
#pragma warning restore CA1031
            }

            _cleanStart = true;
        }
    }
}
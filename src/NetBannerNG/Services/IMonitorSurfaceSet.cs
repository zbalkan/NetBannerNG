using System;
using System.Collections.Generic;
using NetBannerNG.Borders;
using Monitor = NetBannerNG.Common.Monitor;

namespace NetBannerNG.Services
{
    internal interface IMonitorSurfaceSet
    {
        Monitor Monitor { get; }
        string GroupId { get; }

        bool NeedsRecovery { get; }

        bool RecoveryDue { get; }

        void RecordRenderFailure(string stage, Exception error);

        IEnumerable<BorderBase> CreateLaunchEntries();

        bool MatchesMonitor(Monitor monitor);

        bool HasMonitorLayoutChanged(Monitor monitor);

        void ApplyPostDockVisualState();

        void SetSuppressed(bool isSuppressed);

        void Close();

        bool TryShowWindow(BorderBase window, out Exception? error);
    }
}
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using static NetBannerNG.Common.Native.DwmApi;
using static NetBannerNG.Common.Native.NativeTypes;
using static NetBannerNG.Common.Native.Shell32;
using static NetBannerNG.Common.Native.User32;

namespace NetBannerNG.Common.AppBar
{
    /// <summary>
    /// <see href="https://github.com/PhilipRieck/WpfAppBar"/>
    /// </summary>
    public static class AppBarFunctions
    {
        private const int ScMinimize = 0xF020;
        private const int SizeMinimized = 1;
        private const uint SwpHideWindow = 0x0080;
        private const int WmShowWindow = 0x0018;
        private const int WmSize = 0x0005;
        private const int WmSysCommand = 0x0112;
        private const int WmWindowPosChanging = 0x0046;
        private static readonly IntPtr HwndTopMost = new(-1);

        private static readonly Dictionary<Window, RegisterInfo> RegisteredWindowInfo = new();
        private static readonly object RegisteredWindowInfoSync = new();

        private static int _batchDepth;

        private static long _posChangedHandled;

        private static long _posChangedReceived;

        private static long _posChangedSkippedBatch;

        private static long _posChangedSkippedDebounce;

        private static long _posChangedSkippedSettle;

        private static long _suppressPosChangedUntilTicks;

        private delegate void ResizeDelegate(Window appbarWindow, Rect rect);

        private static bool IsBatchActive => Volatile.Read(ref _batchDepth) > 0;

        /// <summary>
        /// Begin a batched dock sequence. While the returned scope is undisposed, ScheduleResize
        /// runs DoResize synchronously and the WndProc ignores ABN_POSCHANGED so the shell does
        /// not race the in-progress dock. Disposing the scope decrements the depth and, when the
        /// last batch ends, arms an 800 ms settle window that filters trailing notifications.
        /// Reference-counted, so nested or overlapping callers compose safely.
        /// </summary>
        public static IDisposable Batch()
        {
            _ = Interlocked.Increment(ref _batchDepth);
            return new BatchScope();
        }

        /// <summary>
        /// Mark a single appbar window as suppressed (or restore it). While suppressed, that
        /// window's WndProc skips the anti-hide guards (SC_MINIMIZE, WM_SHOWWINDOW(false),
        /// ABN_WINDOWARRANGE) so the caller's explicit Hide() stays in effect. Only this
        /// window is affected -- bars on other monitors keep their guards active.
        /// </summary>
        public static void SetWindowSuppression(Window? appbarWindow, bool suppressed)
        {
            if (appbarWindow is null)
            {
                return;
            }

            appbarWindow.GetRegisterInfo().IsSuppressed = suppressed;
        }

        private sealed class BatchScope : IDisposable
        {
            private int _disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                {
                    return;
                }

                var depth = Interlocked.Decrement(ref _batchDepth);
                if (depth < 0)
                {
                    Interlocked.Exchange(ref _batchDepth, 0);
                    depth = 0;
                }

                if (depth == 0)
                {
                    var settleUntil = (MonotonicClock.Elapsed + TimeSpan.FromMilliseconds(800)).Ticks;
                    Interlocked.Exchange(ref _suppressPosChangedUntilTicks, settleUntil);
                }
            }
        }
        public static void SetAppBar(Window appbarWindow, DockEdge edge, string messageKey, FrameworkElement? childElement = null, bool topMost = true)
        {
            if (appbarWindow is null)
            {
                throw new ArgumentNullException(nameof(appbarWindow));
            }
            if (string.IsNullOrWhiteSpace(messageKey))
            {
                throw new ArgumentException("AppBar callback message key must be set.", nameof(messageKey));
            }

            using var timing = RenderingTelemetry.Measure(edge == DockEdge.None ? "AppBar.Undock" : "AppBar.Dock", messageKey);
            Debug.WriteLine($"Started docking window {appbarWindow} to {Enum.GetName(typeof(DockEdge), edge)} (topMost = {topMost}).");
            if (childElement != null)
            {
                Debug.Indent();
                Debug.WriteLine($"Size will be arranged for child element '{childElement.Name}' of type {childElement.GetType()}.");
                Debug.Unindent();
            }

            var info = appbarWindow.GetRegisterInfo().DockWithChild(edge, childElement, messageKey);
            var appBarData = new APPBARDATA().WithWindow(appbarWindow);

            if (edge == DockEdge.None)
            {
                // A window that never acquired an HWND cannot have registered an AppBar.
                // Treat this as an idempotent no-op rather than calling DWM APIs with HWND 0.
                // If registration did occur, retain the normal ABM_REMOVE path.
                if (appBarData.hWnd == IntPtr.Zero && !info.IsRegistered)
                {
                    info.DockedSize = null;
                    return;
                }

                // When docked, hiding on Peek and Show Desktop actions was blocked.
                // Restore normal desktop window manager attributes.
                appBarData.Unregister(info).NormalizeHideBehavior();
                RestoreWindow(appbarWindow);
                return;
            }

            // Set desktop window manager attributes to prevent window
            // from being hidden when peeking at the desktop or when
            // the 'show desktop' button is pressed
            appBarData.Register(info).PreventHideOnPeek();

            appbarWindow.StyleForDocking(topMost);

            AbSetPos(info, appbarWindow, childElement);
        }

        // Why twice?
        private static void AbSetPos(RegisterInfo info, Window? appbarWindow, FrameworkElement? childElement)
        {
            if (info is null)
            {
                throw new ArgumentNullException(nameof(info));
            }

            if (appbarWindow is null)
            {
                throw new ArgumentNullException(nameof(appbarWindow));
            }

            using var timing = RenderingTelemetry.Measure("AppBar.Position", info.CallbackMessageKey);
            var barData = new APPBARDATA().FromWindow(appbarWindow, info.Edge);

            Debug.WriteLine($"Attempting to get work area of window {appbarWindow}.");

            var sizeInPixels = CalculateActualSize(appbarWindow, childElement);

            var workAreaInPixels = GetActualWorkArea(info);

            barData = barData.CalculateDockedSize(sizeInPixels, workAreaInPixels);

            // The Windows shell rewrites barData.rc through ABM_QUERYPOS AND ABM_SETPOS on
            // multi-monitor setups with non-primary monitors at negative coordinates or
            // different per-monitor DPI -- it relocates the appbar near the primary monitor
            // and collapses its width/height to 0. Snapshot the rectangle we calculated from
            // the per-monitor work area and force it back onto barData after the shell calls,
            // so AsWpfUnits and the subsequent WPF resize see our rectangle, not the shell's.
            var desiredRc = barData.rc;

            barData = barData.SendNewPositionToShell();
            barData.rc = desiredRc;

            // Track DockedSize in physical pixels (same coordinate space as the shell's work
            // area), so GetActualWorkArea's wa.Union(...) actually expands the work area back
            // by the bar's own occupied space. Storing it in DIPs silently no-ops the union
            // on non-100% DPI monitors and turns the ABN_POSCHANGED feedback into a runaway
            // shrink loop.
            info.DockedSize = barData.rc;

            var dockedSize = barData.AsWpfUnits(appbarWindow);

            //This is done async, because WPF will send a resize after a new appbar is added.
            //if we size right away, WPFs resize comes last and overrides us.
            ScheduleResize(info, appbarWindow, dockedSize);

            Debug.WriteLine($"Resized window: {appbarWindow}");
            Debug.WriteLine($"{appbarWindow} new size: {dockedSize} (target pixels: {barData.rc.Left},{barData.rc.Top},{barData.rc.Width},{barData.rc.Height})");
        }

        private static Vector CalculateActualSize(FrameworkElement appbarWindow, FrameworkElement? childElement)
        {
            // Render() sets Window.Height/Width and then calls Dock synchronously, so when we
            // reach here on first dock the visual tree may not have been measured yet and
            // ActualWidth/ActualHeight are 0. Force a synchronous layout pass so the values
            // reflect Window.Height/Width and child arrangement before we hand them off to
            // the shell.
            var measureTarget = childElement ?? (FrameworkElement)appbarWindow;
            if (measureTarget.ActualWidth == 0 || measureTarget.ActualHeight == 0)
            {
                using var timing = RenderingTelemetry.Measure("WPF.UpdateLayout");
                appbarWindow.UpdateLayout();
            }

            return WPFUnitHelper.Transform(
                appbarWindow,
                WPFUnitHelper.TransformTarget.ToPixel,
                new Vector(measureTarget.ActualWidth, measureTarget.ActualHeight));
        }

        private static void DoResize(Window appbarWindow, Rect rect)
        {
            using var timing = RenderingTelemetry.Measure("WPF.Resize");
            appbarWindow.Width = rect.Width;
            appbarWindow.Height = rect.Height;
            appbarWindow.Top = rect.Top;
            appbarWindow.Left = rect.Left;
        }

        // double.IsFinite is unavailable on .NET Framework 4.8.1.
        private static double SanitizeDimension(double value) =>
            double.IsNaN(value) || double.IsInfinity(value) ? 0 : Math.Max(0, value);

        private static Rect GetActualWorkArea(RegisterInfo info)
        {
            using var timing = RenderingTelemetry.Measure("AppBar.ReadWorkArea", info.CallbackMessageKey);
            var hWnd = info.Window?.GetHandle() ?? IntPtr.Zero;
            var cwa = Monitor.GetMonitorWorkArea(hWnd);

            var wa = new Rect(new Point(cwa.Left, cwa.Top), new Point(cwa.Right, cwa.Bottom));

            if (info.DockedSize != null)
            {
                wa.Union(info.DockedSize.Value);
            }

            Debug.WriteLine($"Captured actual work area: {wa}");
            return wa;
        }

        private static bool IsInPostBatchSettleWindow() => MonotonicClock.Elapsed.Ticks < Interlocked.Read(ref _suppressPosChangedUntilTicks);
        private static void RestoreWindow(Window appbarWindow)
        {
            var info = appbarWindow.GetRegisterInfo();
            appbarWindow.RestoreStyle(info);
            info.DockedSize = null;
            // OriginalPosition may be negative on secondary monitors; OriginalSize must not be.
            var restoreWidth = SanitizeDimension(info.OriginalSize.Width);
            var restoreHeight = SanitizeDimension(info.OriginalSize.Height);
            var rect = new Rect(info.OriginalPosition.X, info.OriginalPosition.Y, restoreWidth, restoreHeight);
            ScheduleResize(info, appbarWindow, rect);
        }

        private static void ScheduleResize(RegisterInfo info, Window appbarWindow, Rect rect)
        {
            if (IsBatchActive)
            {
                info.PendingResizeOperation?.Abort();
                info.PendingResizeOperation = null;
                DoResize(appbarWindow, rect);
                return;
            }

            info.PendingResizeOperation?.Abort();
            info.PendingResizeOperation = appbarWindow.Dispatcher.BeginInvoke(
                // Loaded runs after initial layout/measure has completed for this dispatcher turn,
                // but before ContextIdle. That keeps shell-position correction responsive while
                // still avoiding immediate-size races with WPF's own startup resize messages.
                DispatcherPriority.Loaded,
                new ResizeDelegate(DoResize),
                appbarWindow,
                rect);
        }
        private static APPBARDATA SendAppBarRemovalToShell(APPBARDATA abd)
        {
            using var timing = RenderingTelemetry.Measure("Shell.Remove");
            _ = SHAppBarMessage((int)AbMsg.AbmRemove, ref abd);
            return abd;
        }

        private static APPBARDATA SendNewAppBarToShell(APPBARDATA abd)
        {
            using var timing = RenderingTelemetry.Measure("Shell.New");
            _ = SHAppBarMessage((int)AbMsg.AbmNew, ref abd);
            return abd;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WINDOWPOS
        {
            public IntPtr hwnd;
            public IntPtr hwndInsertAfter;
            public int x;
            public int y;
            public int cx;
            public int cy;
            public uint flags;
        }

        internal class RegisterInfo
        {
            internal long LastPosChangedHandledAtTicks;
            // Per-window suppression flag. Replaces the previous process-wide _suppressionDepth
            // so a MonitorSurfaceSet entering fullscreen suppression on one monitor no longer
            // bypasses anti-hide guards on other monitors' bars.
            internal bool IsSuppressed { get; set; }
            internal int CallbackId { get; set; }
            internal string CallbackMessageKey { get; set; } = string.Empty;
            internal FrameworkElement? ChildElement { get; set; }
            internal MonitorRect? DockedSize { get; set; }
            internal DockEdge Edge { get; set; }
            internal bool IsHandled { get; set; }
            internal bool IsRegistered { get; set; }
            internal Point OriginalPosition { get; set; }
            internal ResizeMode OriginalResizeMode { get; set; }
            internal Size OriginalSize { get; set; }
            internal WindowStyle OriginalStyle { get; set; }
            internal bool OriginalTopmost { get; set; }
            internal DispatcherOperation? PendingResizeOperation { get; set; }
            internal int TaskbarCreatedMessageId { get; set; }
            internal Window? Window { get; set; }
#pragma warning disable RCS1163 // Unused parameter
            internal IntPtr WndProc(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
#pragma warning restore RCS1163 // Unused parameter
            {
                if (TaskbarCreatedMessageId != 0 && msg == TaskbarCreatedMessageId)
                {
                    Debug.WriteLine($"WndProc: received TaskbarCreated for {Window}.");
                    ReRegisterAfterExplorerRestart();
                    return IntPtr.Zero;
                }

                if (!IsSuppressed && msg == WmSysCommand && (wParam.ToInt32() & 0xFFF0) == ScMinimize)
                {
                    Debug.WriteLine($"WndProc: blocked SC_MINIMIZE for AppBar window {Window}.");
                    handled = true;
                    return IntPtr.Zero;
                }

                if (!IsSuppressed)
                {
                    if (msg == WmSize && wParam.ToInt32() == SizeMinimized)
                    {
                        Debug.WriteLine($"WndProc: received SIZE_MINIMIZED for AppBar window {Window}; restoring visibility.");
                        EnsureVisible();
                        handled = true;
                        return IntPtr.Zero;
                    }

                    if (msg == WmShowWindow && wParam == IntPtr.Zero)
                    {
                        Debug.WriteLine($"WndProc: received WM_SHOWWINDOW(false) for AppBar window {Window}; enforcing visibility.");
                        EnsureVisible();
                        handled = true;
                        return IntPtr.Zero;
                    }

                    if (msg == WmWindowPosChanging && lParam != IntPtr.Zero)
                    {
                        var windowPos = Marshal.PtrToStructure<WINDOWPOS>(lParam);
                        if ((windowPos.flags & SwpHideWindow) != 0)
                        {
                            windowPos.flags &= ~SwpHideWindow;
                            Marshal.StructureToPtr(windowPos, lParam, false);
                            Debug.WriteLine($"WndProc: removed SWP_HIDEWINDOW for AppBar window {Window}.");
                        }
                    }
                }

                if (msg != CallbackId)
                {
                    return IntPtr.Zero;
                }

                var appBarNotification = wParam.ToInt32();
                if (appBarNotification == (int)AbNotify.AbnWindowarrange)
                {
                    // Win+D toggle. Skip while THIS window's MonitorSurfaceSet is in
                    // fullscreen suppression so our own Hide path doesn't get re-asserted.
                    // Other monitors' bars are unaffected.
                    if (!IsSuppressed)
                    {
                        Debug.WriteLine($"WndProc: ABN_WINDOWARRANGE for {Window}; enforcing visibility.");
                        EnsureVisible();
                    }
                    handled = true;
                    return IntPtr.Zero;
                }

                if (appBarNotification != (int)AbNotify.AbnPoschanged)
                {
                    return IntPtr.Zero;
                }

                RenderingTelemetry.Mark("Shell.PosChanged.Received", CallbackMessageKey);
                Interlocked.Increment(ref _posChangedReceived);
                if (IsBatchActive)
                {
                    RenderingTelemetry.Mark("Shell.PosChanged.SkippedBatch", CallbackMessageKey);
                    Interlocked.Increment(ref _posChangedSkippedBatch);
                    return IntPtr.Zero;
                }

                if (IsInPostBatchSettleWindow())
                {
                    RenderingTelemetry.Mark("Shell.PosChanged.SkippedSettle", CallbackMessageKey);
                    Interlocked.Increment(ref _posChangedSkippedSettle);
                    return IntPtr.Zero;
                }

                const long debounceWindowTicks = TimeSpan.TicksPerMillisecond * 120;
                var nowTicks = MonotonicClock.Elapsed.Ticks;
                var previousTicks = Interlocked.Read(ref LastPosChangedHandledAtTicks);
                if (previousTicks > 0 && nowTicks - previousTicks < debounceWindowTicks)
                {
                    RenderingTelemetry.Mark("Shell.PosChanged.SkippedDebounce", CallbackMessageKey);
                    Interlocked.Increment(ref _posChangedSkippedDebounce);
                    return IntPtr.Zero;
                }

                // Fix: Use a ref field, not a property or indexer
                Interlocked.Exchange(ref LastPosChangedHandledAtTicks, nowTicks);
                RenderingTelemetry.Mark("Shell.PosChanged.Handled", CallbackMessageKey);
                _ = Interlocked.Increment(ref _posChangedHandled);
                IsHandled = true;
                try
                {
                    AbSetPos(this, Window, ChildElement);
                    handled = true;
                }
                finally
                {
                    IsHandled = false;
                }
                Debug.WriteLine($"WndProc hook: {CallbackId} | Window: {Window} | Edge: {Enum.GetName(typeof(DockEdge), Edge)} | DockedSize: {DockedSize ?? new()}");
                return IntPtr.Zero;
            }

#pragma warning disable IDE0060 // Remove unused parameter

            private void EnsureVisible()
            {
                if (Window is null)
                {
                    return;
                }

                if (Window.WindowState == WindowState.Minimized)
                {
                    Window.WindowState = WindowState.Normal;
                }

                var windowHandle = Window.GetHandle();
                Debug.WriteLine($"EnsureVisible: restoring topmost/show state for {Window} (HWND: {windowHandle}).");
                _ = SetWindowPos(
                    windowHandle,
                    HwndTopMost,
                    0,
                    0,
                    0,
                    0,
                    SetWindowPosFlags.IgnoreMove
                    | SetWindowPosFlags.IgnoreResize
                    | SetWindowPosFlags.DoNotActivate
                    | SetWindowPosFlags.ShowWindow);
            }

            private void ReRegisterAfterExplorerRestart()
#pragma warning restore IDE0060 // Remove unused parameter
            {
                if (!IsRegistered || Window is null)
                {
                    return;
                }

                var appBarData = new APPBARDATA().WithWindow(Window);
                appBarData.uCallbackMessage = (uint)CallbackId;
                using var timing = RenderingTelemetry.Measure("Shell.ExplorerReregister", CallbackMessageKey);
                var registrationResult = SHAppBarMessage((int)AbMsg.AbmNew, ref appBarData);
                if (registrationResult == 0)
                {
                    throw new InvalidOperationException($"Failed to re-register AppBar after Explorer restart for {Window}.");
                }
                AbSetPos(this, Window, ChildElement);
                Window.Topmost = true;
                Debug.WriteLine($"Re-registered AppBar after Explorer restart for {Window}.");
            }
        }
        #region ExtensionMethods

        #region APPBARDATA Extensions

        private static Rect AsWpfUnits(this APPBARDATA barData, FrameworkElement appBarWindowForReference)
        {
            var location = WPFUnitHelper.Transform(appBarWindowForReference, WPFUnitHelper.TransformTarget.ToWpfUnit, new Point(barData.rc.Left, barData.rc.Top));
            // Locations may legitimately be negative on monitors placed left/above primary, but
            // ABM_QUERYPOS/ABM_SETPOS occasionally return a rectangle with Right<Left or Bottom<Top
            // for appbars docked on those monitors. Clamp dimensions so we never hand a negative
            // value to System.Windows.Size, which throws "Width and Height must be non-negative."
            var widthPx = Math.Max(0, barData.rc.Right - barData.rc.Left);
            var heightPx = Math.Max(0, barData.rc.Bottom - barData.rc.Top);
            var dimension = WPFUnitHelper.Transform(appBarWindowForReference, WPFUnitHelper.TransformTarget.ToWpfUnit, new Vector(widthPx, heightPx));
            return new Rect(location, new Size(Math.Max(0, dimension.X), Math.Max(0, dimension.Y)));
        }

        private static APPBARDATA CalculateDockedSize(this APPBARDATA barData, Vector sizeInPixels, Rect workAreaInPixelsF)
        {
            var edge = (DockEdge)barData.uEdge;

            // For Top/Bottom edges the bar's "thickness" is its height; for Left/Right it's the
            // width. Round once at this boundary; downstream code is integer-pixel only.
            var thickness = edge == DockEdge.Top || edge == DockEdge.Bottom
                ? (int)Math.Round(sizeInPixels.Y)
                : (int)Math.Round(sizeInPixels.X);

            var workArea = new MonitorRect
            {
                Left = (int)workAreaInPixelsF.Left,
                Top = (int)workAreaInPixelsF.Top,
                Right = (int)workAreaInPixelsF.Right,
                Bottom = (int)workAreaInPixelsF.Bottom,
            };

            barData.rc = AppBarDockedRect.Calculate(edge, workArea, thickness);
            return barData;
        }

        private static APPBARDATA FromWindow(this APPBARDATA barData, Window appbarWindow, DockEdge edge)
        {
            barData.cbSize = Marshal.SizeOf(barData);
            barData.hWnd = appbarWindow.GetHandle();
            barData.uEdge = (uint)edge;
            return barData;
        }

        private static void NormalizeHideBehavior(this APPBARDATA appBarData)
        {
            SetDwmBoolAttribute(appBarData.hWnd, DWMWINDOWATTRIBUTE.DwmaExcludedFromPeek, false);
            SetDwmBoolAttribute(appBarData.hWnd, DWMWINDOWATTRIBUTE.DwmaDisallowPeek, false);
        }

        private static void PreventHideOnPeek(this APPBARDATA appBarData)
        {
            SetDwmBoolAttribute(appBarData.hWnd, DWMWINDOWATTRIBUTE.DwmaExcludedFromPeek, true);
            SetDwmBoolAttribute(appBarData.hWnd, DWMWINDOWATTRIBUTE.DwmaDisallowPeek, true);
        }

        private static APPBARDATA Register(this APPBARDATA abd, RegisterInfo info)
        {
            if (info.IsRegistered)
            {
                return abd;
            }

            info.IsRegistered = true;
            info.CallbackId = RegisterWindowMessage(info.CallbackMessageKey);
            if (info.CallbackId == 0)
            {
                throw new InvalidOperationException($"Failed to register AppBar callback message '{info.CallbackMessageKey}'.");
            }
            info.TaskbarCreatedMessageId = RegisterWindowMessage("TaskbarCreated");
            if (info.TaskbarCreatedMessageId == 0)
            {
                throw new InvalidOperationException("Failed to register TaskbarCreated message.");
            }
            abd.uCallbackMessage = (uint)info.CallbackId;
            abd = SendNewAppBarToShell(abd);
            Debug.WriteLine($"Registered AppBar window {info.Window} with callback id {info.CallbackId} and TaskbarCreated id {info.TaskbarCreatedMessageId}.");

            var source = HwndSource.FromHwnd(abd.hWnd);
            source?.AddHook(info.WndProc);

            return abd;
        }

        private static APPBARDATA SendNewPositionToShell(this APPBARDATA barData)
        {
            // ABM_QUERYPOS lets the shell propose adjustments to avoid overlapping other appbars,
            // but its proposal is unreliable on non-primary monitors (especially with negative
            // virtual-screen coordinates and per-monitor DPI). Discard its rc edit and commit
            // our originally computed rectangle via ABM_SETPOS so the shell registers the
            // appbar at the position we actually want.
            var desiredRc = barData.rc;
            using (RenderingTelemetry.Measure("Shell.QueryPos"))
            {
                _ = SHAppBarMessage((int)AbMsg.AbmQuerypos, ref barData);
            }
            barData.rc = desiredRc;
            using (RenderingTelemetry.Measure("Shell.SetPos"))
            {
                _ = SHAppBarMessage((int)AbMsg.AbmSetpos, ref barData);
            }
            return barData;
        }

        private static void SetDwmBoolAttribute(IntPtr hWnd, DWMWINDOWATTRIBUTE attribute, bool enabled)
        {
            using var timing = RenderingTelemetry.Measure("DWM.SetAttribute");
            var value = enabled ? 1 : 0;
            var hresult = DwmSetWindowAttribute(hWnd, (int)attribute, ref value, sizeof(int));
            if (hresult != 0)
            {
#pragma warning disable CA2201 // Do not raise reserved exception types
                throw new ExternalException($"DwmSetWindowAttribute failed with HRESULT 0x{hresult:X8}.", hresult);
#pragma warning restore CA2201 // Do not raise reserved exception types
            }
            Debug.WriteLine($"DwmSetWindowAttribute: hwnd={hWnd}, attr={attribute}, value={value}, hr=0x{hresult:X8}");
        }
        private static APPBARDATA Unregister(this APPBARDATA abd, RegisterInfo info)
        {
            if (!info.IsRegistered)
            {
                return abd;
            }

            abd = SendAppBarRemovalToShell(abd);
            info.IsRegistered = false;

            var source = HwndSource.FromHwnd(abd.hWnd);
            source?.RemoveHook(info.WndProc);

            return abd;
        }

        private static APPBARDATA WithWindow(this APPBARDATA appBarData, Window appbarWindow)
        {
            appBarData.cbSize = Marshal.SizeOf(appBarData);
            appBarData.hWnd = appbarWindow.GetHandle();
            return appBarData;
        }

        #endregion APPBARDATA Extensions

        #region Window Extensions

        public static IntPtr GetHandle(this Window window) => new WindowInteropHelper(window).Handle;

        private static RegisterInfo GetRegisterInfo(this Window appbarWindow)
        {
            lock (RegisteredWindowInfoSync)
            {
                RegisterInfo reg;
                if (RegisteredWindowInfo.TryGetValue(appbarWindow, out var value))
                {
                    reg = value;
                }
                else
                {
                    reg = new RegisterInfo
                    {
                        CallbackId = 0,
                        Window = appbarWindow,
                        IsRegistered = false,
                        Edge = DockEdge.Top,
                        OriginalStyle = appbarWindow.WindowStyle,
                        OriginalPosition = new Point(appbarWindow.Left, appbarWindow.Top),
                        OriginalSize = new Size(
                            SanitizeDimension(appbarWindow.ActualWidth),
                            SanitizeDimension(appbarWindow.ActualHeight)),
                        OriginalResizeMode = appbarWindow.ResizeMode,
                        OriginalTopmost = appbarWindow.Topmost,
                        DockedSize = null,
                        CallbackMessageKey = string.Empty
                    };
                    RegisteredWindowInfo.Add(appbarWindow, reg);
                    appbarWindow.Closed += (_, _) => {
                        lock (RegisteredWindowInfoSync)
                        {
                            RegisteredWindowInfo.Remove(appbarWindow);
                        }
                    };
                }

                return reg;
            }
        }

        private static void RestoreStyle(this Window appbarWindow, RegisterInfo info)
        {
            appbarWindow.WindowStyle = info.OriginalStyle;
            appbarWindow.ResizeMode = info.OriginalResizeMode;
            appbarWindow.Topmost = info.OriginalTopmost;
        }

        private static void StyleForDocking(this Window appbarWindow, bool topMost)
        {
            appbarWindow.WindowStyle = WindowStyle.None;
            appbarWindow.ResizeMode = ResizeMode.NoResize;
            appbarWindow.Topmost = topMost;
        }

        #endregion Window Extensions

        private static RegisterInfo DockWithChild(this RegisterInfo info, DockEdge edge, FrameworkElement? childElement, string callbackMessageKey)
        {
            info.Edge = edge;
            info.ChildElement = childElement;
            info.CallbackMessageKey = callbackMessageKey;
            return info;
        }

        #endregion ExtensionMethods
    }
}
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;

namespace DualFusion;

internal enum CompanionRoute
{
    None = 0,
    Profiles,
    Mapping,
    Axes,
    Feel,
    KeyboardMapping,
    Telemetry,
    BtDebug,
    SettingsGeneral,
    SettingsAppearance,
    SettingsDrivers,
    SettingsDebug,
    SettingsAbout,
    Log
}

// Single UI-thread coordinator owning both the Primary Tray Popover (392x552)
// and the reusable Companion Acrylic Popout Window (448x552).
// Prevents premature dismissal across internal focus transfers, nested Flyouts,
// and modal ContentDialogs, while closing both cleanly on a genuine outside click.
internal sealed class TrayCoordinator : IDisposable
{
    internal const int PrimaryWidthDip = 392;
    internal const int PrimaryMinWidthDip = 320;
    internal const int PrimaryBaseHeightDip = 496;
    internal const int PrimaryMinHeightDip = 320;
    internal const int PrimaryMaxHeightDip = 580;
    internal const int CompanionWidthDip = 476;
    internal const int CompanionHeightDip = 556;
    internal const int ShowFocusGraceMs = 380;
    const int PairGapDip = 8;
    const int EdgeMarginDip = 12;

    const int GwlpHwndParent = -8;
    const uint GaRoot = 2;
    const uint GwOwner = 4;
    const int SwMinimize = 6;
    const int SwRestore = 9;

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    static extern nint SetWindowLongPtrW(nint hwnd, int index, nint value);

    [DllImport("user32.dll")]
    static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    static extern nint GetAncestor(nint hwnd, uint flags);

    [DllImport("user32.dll")]
    static extern nint GetWindow(nint hwnd, uint cmd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetCursorPos(out PointInt32 point);

    [DllImport("user32.dll")]
    static extern uint GetDpiForWindow(nint hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool ShowWindow(nint hwnd, int cmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool IsIconic(nint hwnd);

    readonly Window primary;
    readonly Func<Window> companionFactory;
    readonly Action<Action, string>? safeInvoke;
    Window? companion;
    readonly nint primaryHwnd;
    nint companionHwnd;
    readonly DispatcherQueue dispatcher;
    readonly DispatcherQueueTimer recheckTimer;

    int transferDepth;
    int dismissGen;
    int queuedDismissGen = -1;
    int armedTimerGen = -1;
    int nullFgRetries;
    bool deferredDismissWhileTransfer;
    bool pinned;
    bool companionOwned;
    bool primaryEverActivated;
    bool userDragged;
    bool dragging;
    bool darkChrome = true;
    bool companionWarmed;
    bool primaryActiveNotified;
    bool disposed;
    long lastDismissedTick = -1000;
    long showGraceUntil;
    int showRecoveryAttempts;
    int primaryWidthDip = PrimaryWidthDip;
    int primaryHeightDip = PrimaryBaseHeightDip;
    CompanionRoute currentRoute = CompanionRoute.None;
    CompanionRoute? backRoute;

    internal bool IsPinned => pinned;
    internal bool IsPrimaryVisible
    {
        get
        {
            if (disposed) return false;
            try { return primary.AppWindow.IsVisible; } catch { return false; }
        }
    }
    bool IsPrimaryIconic()
    {
        if (disposed) return false;
        try
        {
            if (primary.AppWindow.Presenter is OverlappedPresenter op && op.State == OverlappedPresenterState.Minimized)
                return true;
            return primaryHwnd != 0 && IsIconic(primaryHwnd);
        }
        catch { return false; }
    }
    internal bool IsPrimaryMinimized => IsPrimaryVisible && IsPrimaryIconic();
    internal bool IsPrimaryActiveVisible => IsPrimaryVisible && !IsPrimaryIconic();
    internal bool IsCompanionVisible
    {
        get
        {
            if (disposed || companion == null) return false;
            try { return companion.AppWindow.IsVisible; } catch { return false; }
        }
    }
    internal bool IsAnyVisible => IsPrimaryVisible || IsCompanionVisible;
    internal bool IsAnyActiveVisible => IsPrimaryActiveVisible || IsCompanionVisible;
    internal bool HasOpenPopupAny => HasOpenPopup(primary.Content?.XamlRoot) || HasOpenPopup(companion?.Content?.XamlRoot);
    internal bool HasCompanion => companion != null;
    internal CompanionRoute CurrentRoute => currentRoute;
    internal bool CanGoBack => backRoute.HasValue;
    internal long LastDismissedTick => lastDismissedTick;
    internal bool IsGroupForeground()
    {
        nint fg = GetForegroundWindow();
        return fg != 0 && BelongsToGroup(fg);
    }

    static (RectInt32 WorkArea, RectInt32 OuterBounds) SafeDisplayBounds(PointInt32 point)
    {
        try
        {
            var da = DisplayArea.GetFromPoint(point, DisplayAreaFallback.Primary);
            if (da != null && da.WorkArea.Width > 160 && da.WorkArea.Height > 160)
                return (da.WorkArea, da.OuterBounds);
        }
        catch { }
        try
        {
            var primaryDa = DisplayArea.Primary;
            if (primaryDa != null && primaryDa.WorkArea.Width > 160 && primaryDa.WorkArea.Height > 160)
                return (primaryDa.WorkArea, primaryDa.OuterBounds);
        }
        catch { }
        if (CoreRuntime.TryGetMonitorBoundsForPoint(
                point.X, point.Y, minSize: 160, defaultToNearest: false,
                out int wx, out int wy, out int ww, out int wh,
                out int ox, out int oy, out int ow, out int oh))
        {
            return (new RectInt32(wx, wy, ww, wh), new RectInt32(ox, oy, ow, oh));
        }
        var fallback = new RectInt32(0, 0, 1920, 1080);
        return (fallback, fallback);
    }

    void RunSafe(Action action, string source)
    {
        if (safeInvoke != null) { safeInvoke(action, source); return; }
        try { action(); } catch { }
    }

    internal Func<bool>? IsModalBusy;
    internal Func<bool>? CanAutoDismiss;
    internal Action? GroupDismissing;
    internal Action? GroupDeactivated;
    internal Action<CompanionRoute>? RouteChanged;
    internal Action<bool>? VisibilityChanged;

    internal static bool ShouldAutoDismissOnDeactivate(bool pinned, bool canAutoDismiss) =>
        !pinned && canAutoDismiss;

    internal TrayCoordinator(Window primaryWindow, Func<Window> getCompanionWindow, Action<Action, string>? safeUi = null)
    {
        primary = primaryWindow;
        companionFactory = getCompanionWindow;
        safeInvoke = safeUi;
        primaryHwnd = WinRT.Interop.WindowNative.GetWindowHandle(primary);
        dispatcher = primary.DispatcherQueue;

        recheckTimer = dispatcher.CreateTimer();
        recheckTimer.Interval = TimeSpan.FromMilliseconds(50);
        recheckTimer.IsRepeating = false;
        recheckTimer.Tick += (_, _) => RunSafe(() => EvaluateDismiss(armedTimerGen, allowRetry: false), "TrayDismissTimer");

        primary.Activated += (_, e) => RunSafe(() =>
        {
            if (e.WindowActivationState == WindowActivationState.Deactivated)
            {
                ScheduleDismissCheck();
            }
            else
            {
                CancelDismissCheck();
                SyncPrimaryActiveVisibilityAfterExternalChange();
            }
        }, "PrimaryActivated");

        try { primary.AppWindow.Changed += OnPrimaryWindowChanged; } catch { }
    }

    void OnPrimaryWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (disposed) return;
        if (args.DidPresenterChange || args.DidVisibilityChange || args.DidSizeChange)
            RunSafe(SyncPrimaryActiveVisibilityAfterExternalChange, "PrimaryWindowChanged");
    }

    internal void SyncPrimaryActiveVisibilityAfterExternalChange()
    {
        if (disposed || transferDepth > 0) return;
        bool activeNow = IsPrimaryActiveVisible;
        if (activeNow == primaryActiveNotified) return;
        primaryActiveNotified = activeNow;
        if (!activeNow && IsPrimaryMinimized)
            DismissGroupCommon(clearUserDragged: false, recordDismissTime: false);
        VisibilityChanged?.Invoke(activeNow);
    }

    Window EnsureCompanionWindow()
    {
        if (companion != null) return companion;
        companion = companionFactory();
        companionHwnd = WinRT.Interop.WindowNative.GetWindowHandle(companion);
        if (pinned && companion.AppWindow.Presenter is OverlappedPresenter p2) p2.IsAlwaysOnTop = true;
        companion.Activated += OnCompanionActivated;
        return companion;
    }

    void OnCompanionActivated(object sender, WindowActivatedEventArgs e)
    {
        if (!ReferenceEquals(sender, companion)) return;
        RunSafe(() =>
        {
            if (e.WindowActivationState == WindowActivationState.Deactivated) ScheduleDismissCheck();
            else CancelDismissCheck();
        }, "CompanionActivated");
    }

    internal void ReleaseCompanion()
    {
        if (companion != null)
        {
            try { companion.Activated -= OnCompanionActivated; } catch { }
        }
        if (companionOwned && companionHwnd != 0)
        {
            try { SetWindowLongPtrW(companionHwnd, GwlpHwndParent, 0); } catch { }
        }
        companion = null;
        companionHwnd = 0;
        companionOwned = false;
        companionWarmed = false;
        backRoute = null;
        currentRoute = CompanionRoute.None;
    }

    internal void EnsureOwnerLink()
    {
        if (companionOwned || primaryHwnd == 0 || companionHwnd == 0) return;
        try
        {
            SetWindowLongPtrW(companionHwnd, GwlpHwndParent, primaryHwnd);
            companionOwned = true;
        }
        catch { }
    }

    internal IDisposable BeginTransfer()
    {
        transferDepth++;
        CancelDismissCheck();
        return new TransferLease(this);
    }

    sealed class TransferLease(TrayCoordinator owner) : IDisposable
    {
        bool released;
        public void Dispose()
        {
            if (released) return;
            released = true;
            owner.transferDepth = Math.Max(0, owner.transferDepth - 1);
            if (owner.transferDepth == 0 && owner.deferredDismissWhileTransfer)
            {
                owner.deferredDismissWhileTransfer = false;
                if (owner.IsAnyVisible && !owner.disposed)
                    owner.ScheduleDismissCheck();
            }
        }
    }

    internal void SetPinned(bool value)
    {
        pinned = value;
        if (primary.AppWindow.Presenter is OverlappedPresenter p1) p1.IsAlwaysOnTop = value;
        if (companion?.AppWindow.Presenter is OverlappedPresenter p2) p2.IsAlwaysOnTop = value;
        if (!value && IsAnyVisible) ScheduleDismissCheck();
    }

    internal void SetChromeDark(bool isDark) => darkChrome = isDark;

    internal void MarkUserDragged() => userDragged = true;

    internal void BeginDrag()
    {
        dragging = true;
        userDragged = true;
        CancelDismissCheck();
    }

    internal void EndDrag()
    {
        dragging = false;
    }

    internal void SetPrimaryHeight(int heightDip) => SetPrimarySize(primaryWidthDip, heightDip);

    internal void SetPrimarySize(int widthDip, int heightDip)
    {
        int clampedW = Math.Clamp(widthDip, PrimaryMinWidthDip, PrimaryWidthDip);
        int clampedH = Math.Clamp(heightDip, PrimaryMinHeightDip, PrimaryMaxHeightDip);
        if (clampedW == primaryWidthDip && clampedH == primaryHeightDip) return;
        primaryWidthDip = clampedW;
        primaryHeightDip = clampedH;
        if (IsPrimaryVisible)
        {
            PlacePrimary(preservePosition: userDragged);
            if (IsCompanionVisible) PlaceCompanion();
        }
    }

    void RestorePrimaryFromMinimized()
    {
        if (disposed) return;
        try
        {
            if (primary.AppWindow.Presenter is OverlappedPresenter op)
            {
                try { op.Restore(); return; } catch { }
            }
        }
        catch { }
        if (primaryHwnd != 0)
        {
            try { ShowWindow(primaryHwnd, SwRestore); } catch { }
        }
    }

    internal void ShowPrimary(bool activate = true)
    {
        if (disposed) return;
        using var _ = BeginTransfer();
        bool wasMinimized = IsPrimaryIconic();
        if (wasMinimized) RestorePrimaryFromMinimized();
        if (!IsPrimaryVisible || wasMinimized)
        {
            userDragged = false;
            PlacePrimary(preservePosition: false);
        }
        primary.AppWindow.Show(!App.Testing && activate);
        GlassBackdrop.ApplyChrome(primaryHwnd, darkChrome, GlassBackdrop.IsHighContrast());
        if (!App.Testing && activate)
        {
            showGraceUntil = Environment.TickCount64 + ShowFocusGraceMs;
            showRecoveryAttempts = 0;
            primary.Activate();
            primaryEverActivated = true;
            Shell.BringToForegroundSafe(primaryHwnd);
        }
        if (IsCompanionVisible) PlaceCompanion();
        primaryActiveNotified = true;
        VisibilityChanged?.Invoke(true);
    }

    internal void WarmUpCompanion(Action? prepareTemplates = null, Action? clearTemplates = null)
    {
        if (App.Testing || disposed || companionWarmed || IsCompanionVisible || currentRoute != CompanionRoute.None)
            return;
        companionWarmed = true;
        using var _ = BeginTransfer();
        try
        {
            var cwWin = EnsureCompanionWindow();
            double scale = Math.Max(1.0, GetDpiForWindow(companionHwnd) / 96.0);
            int cw = (int)Math.Ceiling(CompanionWidthDip * scale);
            int ch = (int)Math.Ceiling(CompanionHeightDip * scale);
            EnsureOwnerLink();
            prepareTemplates?.Invoke();
            cwWin.AppWindow.MoveAndResize(new RectInt32(-32000, -32000, cw, ch));
            cwWin.AppWindow.Show(false);
            GlassBackdrop.ApplyChrome(companionHwnd, darkChrome, GlassBackdrop.IsHighContrast());
            dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (disposed || currentRoute != CompanionRoute.None) return;
                try { cwWin.AppWindow.Hide(); } catch { }
                clearTemplates?.Invoke();
            });
        }
        catch { }
    }

    internal void OpenRoute(CompanionRoute route, bool toggleIfSame = true, CompanionRoute? returnTo = null)
    {
        if (route == CompanionRoute.None)
        {
            CloseCompanion();
            return;
        }
        if (toggleIfSame && IsCompanionVisible && currentRoute == route)
        {
            CloseCompanion();
            return;
        }

        using var _ = BeginTransfer();
        bool wasMinimized = IsPrimaryIconic();
        if (wasMinimized) RestorePrimaryFromMinimized();
        if (!IsPrimaryVisible || wasMinimized)
        {
            userDragged = false;
            PlacePrimary(preservePosition: false);
            primary.AppWindow.Show(!App.Testing);
            GlassBackdrop.ApplyChrome(primaryHwnd, darkChrome, GlassBackdrop.IsHighContrast());
            if (!App.Testing && !primaryEverActivated)
            {
                primary.Activate();
                primaryEverActivated = true;
            }
            if (!primaryActiveNotified)
            {
                primaryActiveNotified = true;
                VisibilityChanged?.Invoke(true);
            }
        }

        var cwWin = EnsureCompanionWindow();
        EnsureOwnerLink();
        companionWarmed = true;
        backRoute = returnTo;
        currentRoute = route;
        RouteChanged?.Invoke(route);

        PlaceCompanion();
        cwWin.AppWindow.Show(!App.Testing);
        GlassBackdrop.ApplyChrome(companionHwnd, darkChrome, GlassBackdrop.IsHighContrast());
        if (!App.Testing)
        {
            showGraceUntil = Environment.TickCount64 + ShowFocusGraceMs;
            showRecoveryAttempts = 0;
            cwWin.Activate();
            Shell.BringToForegroundSafe(companionHwnd);
        }
    }

    internal bool GoBack()
    {
        if (backRoute is not CompanionRoute target) return false;
        backRoute = null;
        OpenRoute(target, toggleIfSame: false, returnTo: null);
        return true;
    }

    internal void CloseCompanion(bool restorePrimaryFocus = true)
    {
        if (!IsCompanionVisible && currentRoute == CompanionRoute.None) return;
        using var _ = BeginTransfer();
        backRoute = null;
        currentRoute = CompanionRoute.None;
        try { companion?.AppWindow.Hide(); } catch { }
        RouteChanged?.Invoke(CompanionRoute.None);

        if (restorePrimaryFocus && IsPrimaryVisible && !App.Testing)
        {
            showGraceUntil = Environment.TickCount64 + ShowFocusGraceMs;
            showRecoveryAttempts = 0;
            primary.Activate();
            Shell.BringToForegroundSafe(primaryHwnd);
        }
    }

    void DismissGroupCommon(bool clearUserDragged, bool recordDismissTime)
    {
        CancelDismissCheck();
        dragging = false;
        if (clearUserDragged) userDragged = false;
        deferredDismissWhileTransfer = false;
        showGraceUntil = 0;
        showRecoveryAttempts = 0;
        nullFgRetries = 0;
        if (recordDismissTime) lastDismissedTick = Environment.TickCount64;
        GroupDismissing?.Invoke();
        backRoute = null;
        currentRoute = CompanionRoute.None;
        try { companion?.AppWindow.Hide(); } catch { }
        RouteChanged?.Invoke(CompanionRoute.None);
    }

    internal void HideAll(bool recordDismissTime = true)
    {
        if (disposed) return;
        using var _ = BeginTransfer();
        DismissGroupCommon(clearUserDragged: true, recordDismissTime: recordDismissTime);
        try { primary.AppWindow.Hide(); } catch { }
        primaryActiveNotified = false;
        VisibilityChanged?.Invoke(false);
    }

    internal void MinimizePrimary()
    {
        if (disposed) return;
        using var _ = BeginTransfer();
        DismissGroupCommon(clearUserDragged: false, recordDismissTime: false);
        try
        {
            if (primary.AppWindow.Presenter is OverlappedPresenter op)
            {
                try { op.IsMinimizable = true; } catch { }
                try { op.Minimize(); }
                catch { if (primaryHwnd != 0) try { ShowWindow(primaryHwnd, SwMinimize); } catch { } }
            }
            else if (primaryHwnd != 0)
            {
                try { ShowWindow(primaryHwnd, SwMinimize); } catch { }
            }
        }
        catch
        {
            if (primaryHwnd != 0) try { ShowWindow(primaryHwnd, SwMinimize); } catch { }
        }
        // Clear any Activated(Deactivated) queued synchronously during Minimize so TransferLease.Dispose()
        // does not schedule a redundant post-minimize dismiss check.
        deferredDismissWhileTransfer = false;
        primaryActiveNotified = false;
        VisibilityChanged?.Invoke(false);
    }

    internal void SimulateExternalRestoreForTesting()
    {
        if (!App.Testing || disposed) return;
        RestorePrimaryFromMinimized();
    }

    internal void SyncCompanionPosition()
    {
        if (IsPrimaryVisible && IsCompanionVisible) PlaceCompanion();
    }

    void PlacePrimary(bool preservePosition)
    {
        if (App.Testing)
        {
            double testScale = Math.Max(1.0, GetDpiForWindow(primaryHwnd) / 96.0);
            primary.AppWindow.MoveAndResize(new RectInt32(-22000, -22000, (int)Math.Ceiling(primaryWidthDip * testScale), (int)Math.Ceiling(primaryHeightDip * testScale)));
            return;
        }

        RectInt32 work, outer;
        if (!preservePosition || !IsPrimaryVisible)
        {
            if (IsPrimaryVisible)
            {
                var curPos = primary.AppWindow.Position;
                var curSize = primary.AppWindow.Size;
                (work, outer) = SafeDisplayBounds(new PointInt32(curPos.X + curSize.Width / 2, curPos.Y + curSize.Height / 2));
            }
            else
            {
                GetCursorPos(out var cursor);
                (work, outer) = SafeDisplayBounds(cursor);
                primary.AppWindow.Move(new PointInt32(work.X + 8, work.Y + 8));
            }

            double scale = Math.Max(1.0, GetDpiForWindow(primaryHwnd) / 96.0);
            int margin = (int)Math.Round(EdgeMarginDip * scale);
            int pw = Math.Min(Math.Max(160, work.Width - margin * 2), (int)Math.Ceiling(primaryWidthDip * scale));
            int ph = Math.Min(Math.Max(160, work.Height - margin * 2), (int)Math.Ceiling(primaryHeightDip * scale));

            // Support all 4 taskbar edges (Windows 10 allows top/left/right taskbars).
            bool topTaskbar = work.Y > outer.Y;
            bool leftTaskbar = work.X > outer.X;
            int px = leftTaskbar ? work.X + margin : work.X + work.Width - pw - margin;
            int py = topTaskbar ? work.Y + margin : work.Y + work.Height - ph - margin;
            primary.AppWindow.MoveAndResize(new RectInt32(px, py, pw, ph));
            return;
        }

        {
            var curPos = primary.AppWindow.Position;
            var curSize = primary.AppWindow.Size;
            (work, outer) = SafeDisplayBounds(new PointInt32(curPos.X + curSize.Width / 2, curPos.Y + curSize.Height / 2));
            double sc = Math.Max(1.0, GetDpiForWindow(primaryHwnd) / 96.0);
            int marginPx = (int)Math.Round(EdgeMarginDip * sc);
            int maxW = Math.Max(160, work.Width - marginPx * 2);
            int maxH = Math.Max(160, work.Height - marginPx * 2);
            int w = Math.Min(maxW, (int)Math.Ceiling(primaryWidthDip * sc));
            int h = Math.Min(maxH, (int)Math.Ceiling(primaryHeightDip * sc));

            bool topTaskbar = work.Y > outer.Y;
            int bottom = curPos.Y + curSize.Height;
            int right = curPos.X + curSize.Width;
            bool rightHalf = curPos.X + curSize.Width / 2 >= work.X + work.Width / 2;
            int minX = work.X + marginPx;
            int maxX = Math.Max(minX, work.X + work.Width - w - marginPx);
            int minY = work.Y + marginPx;
            int maxY = Math.Max(minY, work.Y + work.Height - h - marginPx);
            int x = Math.Clamp(rightHalf ? right - w : curPos.X, minX, maxX);
            int y = Math.Clamp(topTaskbar ? curPos.Y : bottom - h, minY, maxY);
            primary.AppWindow.MoveAndResize(new RectInt32(x, y, w, h));
        }
    }

    void PlaceCompanion()
    {
        if (companion == null) return;
        if (App.Testing)
        {
            double testScale = Math.Max(1.0, GetDpiForWindow(companionHwnd) / 96.0);
            companion.AppWindow.MoveAndResize(new RectInt32(-22500, -22000, (int)Math.Ceiling(CompanionWidthDip * testScale), (int)Math.Ceiling(CompanionHeightDip * testScale)));
            return;
        }

        var pPos = primary.AppWindow.Position;
        var pSize = primary.AppWindow.Size;
        var (work, _) = SafeDisplayBounds(new PointInt32(pPos.X + pSize.Width / 2, pPos.Y + pSize.Height / 2));

        if (!IsCompanionVisible) companion.AppWindow.Move(new PointInt32(work.X + 8, work.Y + 8));
        double scale = Math.Max(1.0, GetDpiForWindow(companionHwnd) / 96.0);
        int margin = (int)Math.Round(EdgeMarginDip * scale);
        int gap = (int)Math.Round(PairGapDip * scale);
        int cw = Math.Min(work.Width - margin * 2, (int)Math.Ceiling(CompanionWidthDip * scale));
        int ch = Math.Min(work.Height - margin * 2, (int)Math.Ceiling(CompanionHeightDip * scale));

        // Prefer the side toward the monitor interior (left when primary is near right edge, else right).
        int leftX = pPos.X - gap - cw;
        int rightX = pPos.X + pSize.Width + gap;
        bool fitsLeft = leftX >= work.X + margin;
        bool fitsRight = rightX + cw <= work.X + work.Width - margin;

        int cx;
        int pCenterX = pPos.X + pSize.Width / 2;
        int workCenterX = work.X + work.Width / 2;
        if (pCenterX >= workCenterX)
            cx = fitsLeft ? leftX : fitsRight ? rightX : Math.Clamp(work.X + margin, work.X + margin, work.X + work.Width - cw - margin);
        else
            cx = fitsRight ? rightX : fitsLeft ? leftX : Math.Clamp(work.X + work.Width - cw - margin, work.X + margin, work.X + work.Width - cw - margin);

        // Bottom-align with primary, clamped neatly inside work area.
        int cy = Math.Clamp(pPos.Y + pSize.Height - ch, work.Y + margin, work.Y + work.Height - ch - margin);
        companion.AppWindow.MoveAndResize(new RectInt32(cx, cy, cw, ch));
    }

    void CancelDismissCheck()
    {
        dismissGen++;
        armedTimerGen = -1;
        nullFgRetries = 0;
        recheckTimer.Stop();
    }

    void ArmRecheckTimer(int gen)
    {
        if (disposed || !IsAnyVisible || gen != dismissGen) return;
        armedTimerGen = gen;
        recheckTimer.Stop();
        recheckTimer.Start();
    }

    void ScheduleDismissCheck()
    {
        if (App.Testing || disposed || dragging || !IsAnyVisible) return;
        if (transferDepth > 0)
        {
            deferredDismissWhileTransfer = true;
            return;
        }
        int gen = ++dismissGen;
        nullFgRetries = 0;
        if (queuedDismissGen == gen) return;
        queuedDismissGen = gen;
        if (!dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () => RunSafe(() =>
        {
            if (queuedDismissGen == gen) queuedDismissGen = -1;
            EvaluateDismiss(gen, allowRetry: true);
        }, "TrayDismissQueue")))
        {
            if (queuedDismissGen == gen) queuedDismissGen = -1;
        }
    }

    void EvaluateDismiss(int gen, bool allowRetry)
    {
        if (App.Testing || disposed || dragging || gen != dismissGen || transferDepth > 0 || !IsAnyVisible)
            return;
        if (IsModalBusy?.Invoke() == true)
            return;

        // Keep open while any non-tooltip Flyout / ComboBox / ContentDialog popup is open in either XamlRoot.
        if (HasOpenPopup(primary.Content?.XamlRoot) || HasOpenPopup(companion?.Content?.XamlRoot))
            return;

        nint fg = GetForegroundWindow();
        if (fg == 0)
        {
            // Transitional null foreground: give Windows bounded 50 ms grace checks (max 4 retries = 200 ms), never hide immediately.
            if (allowRetry || (nullFgRetries < 4 && (ShouldDeferDismissForGrace(Environment.TickCount64, showGraceUntil, pinned) || nullFgRetries < 2)))
            {
                nullFgRetries++;
                ArmRecheckTimer(gen);
            }
            return;
        }
        nullFgRetries = 0;

        if (BelongsToGroup(fg))
            return;

        // ONLY defer/recover focus during the brief post-show grace window when foreground belongs to a Windows Shell
        // transition window (tray ^ overflow, taskbar, Start Menu, or Store host). An intentional click/Alt+Tab into
        // another user application dismisses & cancels pending mode candidates immediately without stealing focus!
        if (ShouldDeferDismissForGrace(Environment.TickCount64, showGraceUntil, pinned) && IsShellFocusTransition(fg))
        {
            if (showRecoveryAttempts < 2 && !App.Testing)
            {
                showRecoveryAttempts++;
                using (BeginTransfer())
                {
                    try
                    {
                        if (IsCompanionVisible && companion != null && companionHwnd != 0)
                        {
                            companion.Activate();
                            Shell.BringToForegroundSafe(companionHwnd);
                        }
                        else if (IsPrimaryVisible)
                        {
                            primary.Activate();
                            Shell.BringToForegroundSafe(primaryHwnd);
                        }
                    }
                    catch { }
                }
                if (!IsAnyVisible || disposed) return;
                // Capture the post-transfer generation so the follow-up check validates whether recovery succeeded.
                ArmRecheckTimer(dismissGen);
                return;
            }
            ArmRecheckTimer(gen);
            return;
        }

        // Always notify genuine deactivation (even when Pinned or without a tray icon)
        // so any pending 2.5s mode countdown cancels cleanly.
        GroupDeactivated?.Invoke();
        if (ShouldAutoDismissOnDeactivate(pinned, CanAutoDismiss?.Invoke() ?? true))
            HideAll(recordDismissTime: true);
    }

    internal void SimulateExternalDeactivateForTesting()
    {
        if (!App.Testing || disposed || !IsAnyVisible) return;
        if (IsModalBusy?.Invoke() == true) return;
        GroupDeactivated?.Invoke();
        if (ShouldAutoDismissOnDeactivate(pinned, CanAutoDismiss?.Invoke() ?? true))
            HideAll(recordDismissTime: true);
    }

    internal static bool IsShellTransitionTarget(string? className, string? exePath)
    {
        if (!string.IsNullOrEmpty(className))
        {
            if (className.Equals("Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
                className.Equals("Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase) ||
                className.Equals("TopLevelWindowForOverflowXamlIsland", StringComparison.OrdinalIgnoreCase) ||
                className.Equals("NotifyIconOverflowWindow", StringComparison.OrdinalIgnoreCase) ||
                className.Equals("Progman", StringComparison.OrdinalIgnoreCase) ||
                className.Equals("WorkerW", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        if (!string.IsNullOrEmpty(exePath))
        {
            string exe = System.IO.Path.GetFileName(exePath);
            if (exe.Equals("StartMenuExperienceHost.exe", StringComparison.OrdinalIgnoreCase) ||
                exe.Equals("ShellExperienceHost.exe", StringComparison.OrdinalIgnoreCase) ||
                exe.Equals("SearchHost.exe", StringComparison.OrdinalIgnoreCase) ||
                exe.Equals("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    static bool IsShellFocusTransition(nint fgHwnd)
    {
        if (fgHwnd == 0) return true;
        string cls = Shell.GetWindowClassName(fgHwnd);
        string exe = Native.WindowImagePath(fgHwnd);
        return IsShellTransitionTarget(cls, exe);
    }

    internal static bool ShouldDeferDismissForGrace(long nowTick, long graceUntilTick, bool isPinned) =>
        !isPinned && graceUntilTick > 0 && nowTick < graceUntilTick;

    bool BelongsToGroup(nint hwnd)
    {
        nint root = GetAncestor(hwnd, GaRoot);
        if (root == 0) root = hwnd;
        for (int depth = 0; depth < 8 && root != 0; depth++)
        {
            if (root == primaryHwnd || (companionHwnd != 0 && root == companionHwnd)) return true;
            root = GetWindow(root, GwOwner);
        }
        return false;
    }

    static bool HasOpenPopup(XamlRoot? root)
    {
        if (root == null) return false;
        try
        {
            foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root))
            {
                if (!popup.IsOpen) continue;
                if (popup.Child is ToolTip) continue;
                return true;
            }
        }
        catch { }
        return false;
    }

    public void Dispose()
    {
        disposed = true;
        recheckTimer.Stop();
        try { primary.AppWindow.Changed -= OnPrimaryWindowChanged; } catch { }
    }
}

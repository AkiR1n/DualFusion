using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Windowing;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Media;

namespace DualFusion;

internal static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args is [GameBarMonitor.Switch]) return GameBarMonitor.Run();
        if (args is ["--test", "--gamebar-stall", var stage]) return Tests.GameBarStall(stage);
        if (args.Length > 0 && args[0] == "--filter-guard")
        {
            if (args.Length != 2 || !int.TryParse(args[1], out int pid) || pid <= 0) return 87;
            try { Takeover.Watch(pid); return 0; }
            catch (Exception e) { Log.Write("手柄恢复失败：" + e.Message); return 1; }
        }
        if (args.Length > 0 && args[0] is "--test" or "--device" or "--loopback" or "--gamebar-test" or "--overclock-test" or "--gip-test")
        {
            if (args[0] is "--overclock-test" or "--gip-test" && StoreEnv.IsStoreBuild) return 5;
            return Tests.Run(args[0]);
        }
        bool testing = args.Contains("--smoke");
        if (!testing)
        {
            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                if (!UiExceptionGuard.IsFatal(e.Exception))
                {
                    Log.Write("后台异步任务非致命异常已记录：" + e.Exception);
                    e.SetObserved();
                }
            };
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                if (e.ExceptionObject is Exception ex)
                    Log.Write($"未捕获域异常 (terminating={e.IsTerminating}): {ex}");
            };
        }
        var startupSw = Stopwatch.StartNew();
        if (HeadlessHost.TryRun(args, startupSw, out var handoff))
        {
            if (handoff == null || handoff.ShouldQuit)
                return Environment.ExitCode;
            if (!WindowsAppRuntimeGuard.EnsureInitialized(testing))
            {
                DisposeHandoff(handoff);
                return Environment.ExitCode;
            }
            StartUi(handoff);
            return Environment.ExitCode;
        }
        if (!WindowsAppRuntimeGuard.EnsureInitialized(testing))
            return Environment.ExitCode;
        StartUi(null);
        return Environment.ExitCode;
    }

    static void DisposeHandoff(HandoffState handoff)
    {
        try { handoff.Foreground.Dispose(); } catch { }
        try { handoff.Shell.Dispose(); } catch { }
        try { handoff.Engine.Dispose(); } catch { }
        try { handoff.UpdateRequest.Dispose(); } catch { }
        try { handoff.ElevatedMutex?.Dispose(); } catch { }
        try { handoff.Mutex.Dispose(); } catch { }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void StartUi(HandoffState? handoff)
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(_ =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            new App(handoff);
        });
    }
}

public partial class App : Application
{
    [DllImport("user32.dll")]
    static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool IsWindowVisible(nint hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool IsIconic(nint hwnd);

    internal static string FileInApp(string name) => Path.Combine(AppContext.BaseDirectory, name);
    internal static bool Testing { get; } = Environment.GetCommandLineArgs().Contains("--smoke");

    readonly HandoffState? initialHandoff;
    Mutex? mutex;
    Mutex? elevatedMutex;
    EventWaitHandle? updateRequest;
    ForegroundMonitor? foregroundMonitor;
    internal int ForegroundTrackedCount => foregroundMonitor?.TrackedCount ?? 0;
    GameBarMonitor? gameBarMonitor;
    bool gameBarRedirected;
    bool trayLaunch;
    internal Settings Config = new();
    internal Engine? engine;
    internal Profile Edited => Config.Profiles[index];
    internal readonly ModeCandidateController ModeCandidate = new();
    internal readonly ProfileDraftSession Draft = new();
    internal Profile? active;
    internal bool Paused, Manage;
    bool busy;
    bool pendingTrayAvailabilityReconcile;
    internal bool Busy
    {
        get => busy;
        set
        {
            if (busy == value) return;
            busy = value;
            if (!value && pendingTrayAvailabilityReconcile && !quitting)
            {
                if (quickWindow?.DispatcherQueue is { } dq && !dq.HasThreadAccess)
                    TryEnqueueUi(dq, OnTrayAvailabilityChanged, "TrayAvailabilityBusyCleared");
                else
                    OnTrayAvailabilityChanged();
            }
        }
    }
    internal bool PreviewingProfile { get; private set; }
    Profile? radialTarget;
    long radialEpoch;

    internal int index;
    internal QuickFlyout quickView = null!;
    internal Dashboard? companion;
    internal Window quickWindow = null!;
    internal Window? companionWindow;
    internal TrayCoordinator Coordinator = null!;
    internal OverlayHud? hud;
    internal RadialOverlay? radial;
    internal OnboardingWindow? onboarding;
    ContentDialog? activeStoreGuideDialog;
    bool onboardingAutoChecked;
    Shell? shell;
    DispatcherQueueTimer? timer;
    bool timerFast = true;
    static App? currentInstance;
    readonly IdleReclaimController idleReclaim = new();
    readonly UiHealthMonitor uiHealth = new();
    EventHandler<object>? subscribedRenderHandler;
    long subscribedRenderGen;
    long renderProbeGenSeq;
    long activeRenderProbeGen;
    bool uiProbePostException;
    long uiProbeAttachedAtMs;
    long lastUiDegradedNotifyMs;
    volatile bool reclaimInProgress;
    volatile bool restartConfirmPending;
    int trimWorkerActive;
    bool releasingCompanionWindow;
    volatile bool quitting;
    internal bool IsQuitting => quitting;
    bool dirty, dark;
    long nextInfo, saveAt, nextProcessSweep;
    string focused = "", conflict = "", saveError = "", startupWarning = "";
    internal string Audio = "";
    internal string Recent { get; private set; } = "";
    internal bool RecentIsForeground => Recent != "" && focused == Recent;
    bool lowBatteryNotified;
    string lowBatteryDevicePath = "";
    bool? lastTransportBt;
    long btDisconnectGraceUntilMs;
    Profile? lastHudActive;
    readonly TrayTipHostSync trayTipSync = new();

    Status? smokeStatusOverride;
    internal Status CurrentStatusSnapshot => engine?.Current ?? (Testing ? (smokeStatusOverride ?? Demo) : new Status());
    internal bool CurrentTransportIsBt
    {
        get
        {
            var s = CurrentStatusSnapshot;
            if (s.Connected) return s.Raw is Frame rf ? rf.BT : s.ProbedBluetooth;
            long now = Environment.TickCount64;
            if (lastTransportBt == true && btDisconnectGraceUntilMs == 0)
                btDisconnectGraceUntilMs = now + 3500;
            return now < btDisconnectGraceUntilMs;
        }
    }

    bool ReconcileTransportState(Status s, long now, bool syncViews = true)
    {
        bool? rawBt = s.Connected ? (s.Raw is Frame rf ? rf.BT : s.ProbedBluetooth) : null;
        if (rawBt.HasValue)
            btDisconnectGraceUntilMs = 0;
        else if (lastTransportBt == true && btDisconnectGraceUntilMs == 0)
            btDisconnectGraceUntilMs = now + 3500;
        bool? effBt = rawBt ?? (now < btDisconnectGraceUntilMs ? true : (bool?)null);
        if (effBt == lastTransportBt) return false;

        bool prevBt = lastTransportBt == true;
        bool curBt = effBt == true;
        lastTransportBt = effBt;
        if (prevBt == curBt) return false;

        CancelModeCandidate();
        if (syncViews)
        {
            quickView.Sync();
            companion?.Sync();
            if (Coordinator.IsCompanionVisible && companion?.Route is CompanionRoute.Mapping or CompanionRoute.Axes or CompanionRoute.Feel or CompanionRoute.KeyboardMapping or CompanionRoute.Profiles)
                companion.BuildEditor();
        }
        return true;
    }
    internal OutputMode ModeOf(Profile p) => p.ModeFor(CurrentTransportIsBt);
    internal string CurrentWarningText
    {
        get
        {
            var s = CurrentStatusSnapshot;
            return saveError != "" ? saveError
                : startupWarning != "" ? startupWarning
                : s.Warning != "" ? s.Warning
                : s.Released ? "" : conflict;
        }
    }

    internal void TogglePreviewProfile()
    {
        PreviewingProfile = !PreviewingProfile;
        Apply(true);
        RefreshViews();
        var previewMode = ModeOf(Edited);
        if (PreviewingProfile) NotifyHud(L.F("正在试玩「{0}」", "Previewing “{0}”", Edited.Title), L.F("{0} · 收起面板或切游戏自动恢复", "{0} · Restores when panel closes", ProtocolTheme.OutputFullName(previewMode)), modeOverride: previewMode);
    }

    internal void ApplyLanguage()
    {
        quickView?.ApplyLanguage();
        companion?.ApplyLanguage();
        radial?.ApplyLanguage();
        onboarding?.ApplyLanguage();
        if (shell != null) Tick();
    }

    internal void RequestStartupTakeoverRecovery()
    {
        if (Testing || quitting || string.IsNullOrEmpty(startupWarning)) return;
        engine?.RequestTakeoverRecovery();
    }

    internal void SetManage(bool value)
    {
        if (takeoverReserved || quitting) return;
        if (!Testing)
        {
            Takeover.SavePreference(value);
        }
        Manage = value;
        if (!value) RequestStartupTakeoverRecovery();
        Apply(true); RefreshViews(); companion?.BuildEditor();
    }

    void Observe(string path)
    {
        focused = path;
        if (Settings.IsOverlay(path)) return;
        if (CoreRuntime.IsShellOrSelfExe(path)) return;
        Recent = path;
    }

    string ThemeFile => Path.Combine(Settings.Folder, "appearance.txt");

    public App() : this(null) { }

    internal App(HandoffState? handoff)
    {
        currentInstance = this;
        initialHandoff = handoff;
        InitializeComponent();
        UnhandledException += OnAppUnhandledException;
    }

    internal static void NotifyUiException(Exception ex, string source, bool alreadyLogged = false) =>
        currentInstance?.ReportGuardedUiException(ex, source, alreadyLogged);

    readonly UiExceptionGuard uiGuard = new();

    string FormatUiDiagnosticContext(string? nativeMessage = null)
    {
        try
        {
            var s = CurrentStatusSnapshot;
            bool qVis = Coordinator?.IsPrimaryVisible == true;
            bool cVis = Coordinator?.IsCompanionVisible == true;
            bool rVis = radial?.IsOpen == true;
            bool hVis = hud?.IsVisible == true;
            bool oVis = onboarding?.IsVisible == true;
            bool qLoaded = quickView?.IsLoaded == true;
            string fgName = string.IsNullOrEmpty(focused) ? "" : Path.GetFileName(focused);
            string msgPart = !string.IsNullOrWhiteSpace(nativeMessage) ? $" msg=\"{nativeMessage.Trim()}\"" : "";
            return $"win=[q:{(qVis ? 1 : 0)}/{(qLoaded ? 1 : 0)} c:{(cVis ? 1 : 0)} r:{(rVis ? 1 : 0)} h:{(hVis ? 1 : 0)} o:{(oVis ? 1 : 0)}] glass={Look.Glass} dark={dark} busy={Busy} paused={Paused} fg={fgName} mode={s.Mode} rel={s.Released} elev={VirtualSense.Elevated}{msgPart}";
        }
        catch
        {
            return "";
        }
    }

    static bool IsHwndVisiblyShown(nint hwnd) =>
        hwnd != 0 && IsWindowVisible(hwnd) && !IsIconic(hwnd);

    bool HasVisibleNonIconicUiWindow()
    {
        if (quitting) return false;
        try
        {
            if (Coordinator?.IsPrimaryVisible == true && IsHwndVisiblyShown(Handle(quickWindow))) return true;
            if (Coordinator?.IsCompanionVisible == true && companionWindow != null && IsHwndVisiblyShown(Handle(companionWindow))) return true;
            if (radial?.IsOpen == true && IsHwndVisiblyShown(radial.Hwnd)) return true;
            if (onboarding?.IsVisible == true && IsHwndVisiblyShown(Handle(onboarding.HostWindow))) return true;
            if (hud?.IsVisible == true && IsHwndVisiblyShown(hud.Hwnd)) return true;
        }
        catch { }
        return false;
    }

    void InvalidateVisibleRootForProbe()
    {
        try
        {
            if (Coordinator?.IsPrimaryActiveVisible == true) quickView?.InvalidateArrange();
            if (Coordinator?.IsCompanionVisible == true) companion?.InvalidateArrange();
            if (radial?.IsOpen == true) radial.VisualRoot.InvalidateArrange();
            if (onboarding?.IsVisible == true) onboarding.CaptureRoot.InvalidateArrange();
            if (hud?.IsVisible == true) hud.VisualRoot.InvalidateArrange();
        }
        catch { }
    }

    void DetachRenderHeartbeat()
    {
        // Invalidate current probe generation immediately so any stale callback is rejected even if -= fails.
        activeRenderProbeGen = 0;
        var handler = subscribedRenderHandler;
        if (handler == null) return;
        try
        {
            CompositionTarget.Rendering -= handler;
            subscribedRenderHandler = null;
            subscribedRenderGen = 0;
        }
        catch
        {
            // Retain subscribedRenderHandler so we retry -= before ever installing a replacement handler.
        }
    }

    void OnCompositionTargetRendering(long handlerGen, object? sender, object e)
    {
        if (quitting || Testing || handlerGen != activeRenderProbeGen || handlerGen != subscribedRenderGen)
        {
            if (handlerGen == subscribedRenderGen && activeRenderProbeGen == 0)
                DetachRenderHeartbeat();
            return;
        }
        DetachRenderHeartbeat();

        long now = Environment.TickCount64;
        long elapsed = uiProbeAttachedAtMs > 0 ? Math.Max(0, now - uiProbeAttachedAtMs) : 0;
        bool wasPostEx = uiProbePostException;
        uiProbePostException = false;
        var act = uiHealth.OnRenderFrameObserved(now);
        if (!uiHealth.IsDegraded)
            shell?.SetUiDegraded(false);
        if (act == UiHealthAction.RecoveredHealthy)
        {
            Log.Write($"XAML 渲染管线已恢复响应（耗时={elapsed}ms），已解除托盘假死提示");
        }
        else if (act == UiHealthAction.PassedProbe && wasPostEx)
        {
            Log.Write($"XAML 渲染管线健康检查通过（异常后耗时={elapsed}ms）");
        }
    }

    void SyncRenderHeartbeatSubscription(bool anyVisibleWindow)
    {
        if (Testing || quitting)
        {
            DetachRenderHeartbeat();
            return;
        }
        bool shouldSubscribe = uiHealth.WantsRenderHeartbeat && anyVisibleWindow;
        if (!shouldSubscribe)
        {
            if (activeRenderProbeGen != 0 || subscribedRenderHandler != null)
                DetachRenderHeartbeat();
            return;
        }
        if (activeRenderProbeGen != 0)
            return;

        // If a previous unsubscribe failed, retry removing the old delegate before publishing a new subscription.
        if (subscribedRenderHandler != null)
        {
            DetachRenderHeartbeat();
            if (subscribedRenderHandler != null)
                return;
        }

        try
        {
            long gen = ++renderProbeGenSeq;
            EventHandler<object> handler = (s, e) => OnCompositionTargetRendering(gen, s, e);
            CompositionTarget.Rendering += handler;
            subscribedRenderHandler = handler;
            subscribedRenderGen = gen;
            activeRenderProbeGen = gen;
            uiProbeAttachedAtMs = Environment.TickCount64;
            InvalidateVisibleRootForProbe();
        }
        catch (Exception ex)
        {
            activeRenderProbeGen = 0;
            if (uiHealth.State == UiHealthState.ProbingPostException)
            {
                var act = uiHealth.MarkCorruptedImmediately(Environment.TickCount64, $"CompositionTarget.Rendering 订阅失败: {ex.GetType().Name} (0x{ex.HResult:X8})");
                if (act == UiHealthAction.ConfirmedCorrupted)
                    HandleUiHealthConfirmedCorrupted(Environment.TickCount64);
            }
        }
    }

    void ArmHealthProbeAfterException(long nowMs, string reason)
    {
        if (Testing || quitting) return;
        uiProbePostException = true;
        uiHealth.OnUnhandledUiException(nowMs, reason.Length > 240 ? reason[..240] : reason);
        EnsureFastTimer();
        var dq = quickWindow?.DispatcherQueue;
        if (dq != null)
            dq.TryEnqueue(() => { if (!quitting && !Testing) SyncRenderHeartbeatSubscription(HasVisibleNonIconicUiWindow()); });
    }

    internal void ReportGuardedUiException(Exception ex, string source, bool alreadyLogged = false)
    {
        if (Testing || quitting || UiExceptionGuard.IsFatal(ex)) return;
        long now = Environment.TickCount64;
        if (!alreadyLogged)
        {
            // Guarded OS/DWM/timer hooks intentionally never rethrow non-fatal exceptions; use uiGuard here
            // strictly for log rate-limiting/deduplication while always arming the XAML liveness probe.
            _ = uiGuard.TryAbsorb(ex, now, out bool shouldLog, out int recentCount);
            if (shouldLog)
                Log.Write($"UI 受保护回调异常已隔离 ({source}, recent={recentCount}, {FormatUiDiagnosticContext()})：{ex.GetType().FullName} (0x{ex.HResult:X8}): {ex.Message}");
        }
        ArmHealthProbeAfterException(now, $"{source}: {ex.GetType().Name} (0x{ex.HResult:X8}): {ex.Message}");
    }

    void NotifyUiWindowOpenedForHealthProbe()
    {
        if (Testing || quitting) return;
        uiHealth.OnWindowShown(Environment.TickCount64);
        SyncRenderHeartbeatSubscription(HasVisibleNonIconicUiWindow());
    }

    CoreRuntime.RecoverOpenTarget ResolveAutoRecoverOpenTarget()
    {
        if (Coordinator?.IsCompanionVisible == true)
            return companion?.Route is CompanionRoute.SettingsGeneral or CompanionRoute.SettingsAppearance
                or CompanionRoute.SettingsDrivers or CompanionRoute.SettingsDebug or CompanionRoute.SettingsAbout
                ? CoreRuntime.RecoverOpenTarget.Settings
                : CoreRuntime.RecoverOpenTarget.Quick;
        if (Coordinator?.IsPrimaryVisible == true)
            return CoreRuntime.RecoverOpenTarget.Quick;
        return CoreRuntime.RecoverOpenTarget.None;
    }

    void NotifyUiDegradedIfDue(long nowMs, bool inGameVirtual)
    {
        if (Testing || quitting || shell == null) return;
        if (lastUiDegradedNotifyMs != 0 && nowMs >= lastUiDegradedNotifyMs && nowMs - lastUiDegradedNotifyMs < 60_000)
            return;
        lastUiDegradedNotifyMs = nowMs;
        bool storeIsolated = StoreEnv.IsPackaged || StoreEnv.IsStoreBuild;
        string msg = storeIsolated
            ? L.T("界面渲染异常（后台手柄继续运行），请右键托盘退出后重新打开 DualFusion。",
                  "UI renderer stalled (controller engine is still active). Right-click tray to Exit and reopen DualFusion.")
            : inGameVirtual
                ? L.T("界面渲染异常（手柄控制不受影响），右键托盘点「重启界面」可立即恢复，或恢复空闲直连后自动恢复。",
                      "UI renderer stalled (controller output unaffected). Right-click tray -> Restart UI to recover, or it will self-heal once idle in Direct mode.")
                : L.T("界面渲染异常（后台手柄继续运行），右键托盘点「重启界面（恢复假死）」可一键恢复。",
                      "UI renderer stalled (controller engine is still active). Right-click tray -> Restart UI (Recover).");
        shell.Notify(L.T("DualFusion · 界面恢复", "DualFusion · UI Recovery"), msg);
    }

    void HandleUiHealthConfirmedCorrupted(long nowMs)
    {
        bool canRestart = !StoreEnv.IsPackaged && !StoreEnv.IsStoreBuild;
        shell?.SetUiDegraded(true, canRestartUi: canRestart);
        string diag = FormatUiDiagnosticContext();
        Log.Write($"检测到 WinUI 渲染管线假死（后台手柄引擎继续运行）：reason={uiHealth.LastReason} {diag}");

        var reclaimInput = CaptureIdleReclaimInput();
        bool zeroDisconnectSafe = canRestart && IdleReclaimPolicy.CanRestartZeroDisconnect(in reclaimInput);
        if (zeroDisconnectSafe && uiHealth.CanAutoRecoverNow(nowMs, canRestartZeroDisconnect: true))
        {
            var nextAction = uiHealth.Evaluate(nowMs, anyVisibleWindow: HasVisibleNonIconicUiWindow(), canRestartZeroDisconnect: true);
            if (nextAction == UiHealthAction.TriggerAutoRecover)
            {
                TryRecoverUiProcessAsync(UiRecoveryKind.AutomaticSeamless, ResolveAutoRecoverOpenTarget());
                return;
            }
        }
        NotifyUiDegradedIfDue(nowMs, inGameVirtual: reclaimInput.VirtualOutputActive || reclaimInput.HidHideActive || reclaimInput.HasGameBoundProfileActive);
    }

    void OnAppUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        if (Testing)
        {
            Report(e.Exception);
            return;
        }
        long now = Environment.TickCount64;
        bool absorb = uiGuard.TryAbsorb(e.Exception, now, out bool shouldLog, out int recentCount);
        string exInfo = e.Exception != null
            ? $"{e.Exception.GetType().FullName} (0x{e.Exception.HResult:X8}): {e.Exception}"
            : $"<null exception> ({e.Message})";
        if (shouldLog)
        {
            string ctx = FormatUiDiagnosticContext(e.Message);
            if (absorb)
                Log.Write($"UI 非致命异常已拦截（后台手柄引擎继续运行，recent={recentCount}，{ctx}）：{exInfo}");
            else
                Log.Write($"UI 致命或高频异常（recent={recentCount}，停止拦截，{ctx}）：{exInfo}");
        }
        if (absorb)
        {
            e.Handled = true;
            ArmHealthProbeAfterException(now, exInfo);
        }
    }

    internal void SafeUi(Action action, string source)
    {
        if (Testing) { action(); return; }
        try
        {
            action();
        }
        catch (Exception ex) when (!UiExceptionGuard.IsFatal(ex))
        {
            long now = Environment.TickCount64;
            bool absorb = uiGuard.TryAbsorb(ex, now, out bool shouldLog, out int recentCount);
            if (shouldLog)
                Log.Write($"UI 回调非致命异常已拦截 ({source}, recent={recentCount}, {FormatUiDiagnosticContext()})：{ex.GetType().FullName} (0x{ex.HResult:X8}): {ex}");
            if (!absorb) throw;
            ArmHealthProbeAfterException(now, $"{source}: {ex.GetType().Name} (0x{ex.HResult:X8}): {ex.Message}");
        }
    }

    internal void TryEnqueueUi(DispatcherQueue? queue, Action action, string source)
    {
        queue?.TryEnqueue(() => SafeUi(action, source));
    }

    static void Report(Exception ex)
    {
        if (Testing) File.WriteAllText(FileInApp("smoke-error.txt"), ex.ToString());
        else Log.Write(ex.ToString());
    }

    internal async Task ShowMessageAsync(XamlRoot? xamlRoot, ElementTheme theme, string title, string message)
    {
        if (Testing) return;
        if (xamlRoot == null) { Shell.MessageBox(Handle(quickWindow), message, title, 48); return; }
        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            RequestedTheme = theme,
            Title = title,
            Content = message,
            CloseButtonText = L.T("知道了", "OK"),
            DefaultButton = ContentDialogButton.Close
        };
        await dialog.ShowAsync();
    }

    internal async Task<bool> ConfirmAsync(XamlRoot? xamlRoot, ElementTheme theme, string heading, string message)
    {
        if (Testing) return true;
        if (xamlRoot == null) return Shell.MessageBox(Handle(quickWindow), message, heading, 0x134) == 6;
        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            RequestedTheme = theme,
            Title = heading,
            Content = message,
            PrimaryButtonText = L.T("确认", "Confirm"),
            CloseButtonText = L.T("取消", "Cancel"),
            DefaultButton = ContentDialogButton.Close
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    internal enum ThreeWayChoice { Cancel = 0, Save = 1, Discard = 2 }

    internal async Task<ThreeWayChoice> ConfirmThreeWayAsync(XamlRoot? xamlRoot, ElementTheme theme, string title, string message, string? saveLabel = null, string? discardLabel = null, string? stayLabel = null)
    {
        if (Testing || xamlRoot == null) return ThreeWayChoice.Discard;
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 380 },
            PrimaryButtonText = saveLabel ?? L.T("保存并继续", "Save & Continue"),
            SecondaryButtonText = discardLabel ?? L.T("放弃更改", "Discard"),
            CloseButtonText = stayLabel ?? L.T("留在这里", "Stay"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = xamlRoot,
            RequestedTheme = theme
        };
        var res = await dialog.ShowAsync();
        return res == ContentDialogResult.Primary ? ThreeWayChoice.Save
            : res == ContentDialogResult.Secondary ? ThreeWayChoice.Discard
            : ThreeWayChoice.Cancel;
    }

    internal async Task PickGameAsync(Window host, XamlRoot xamlRoot, ElementTheme theme)
    {
        var picker = new GamePicker(Config, Recent) { XamlRoot = xamlRoot, RequestedTheme = theme };
        var result = await picker.ShowAsync();
        string? path = picker.Accepted ? picker.SelectedPath : result switch
        {
            ContentDialogResult.Primary => picker.SelectedPath,
            ContentDialogResult.Secondary => (await new Microsoft.Windows.Storage.Pickers.FileOpenPicker(host.AppWindow.Id) { FileTypeFilter = { ".exe" } }.PickSingleFileAsync())?.Path,
            _ => null
        };
        if (string.IsNullOrEmpty(path)) return;
        Reload(Config.Bind(path));
        Change();
    }

    internal OverlayHud EnsureHud()
    {
        if (hud == null)
        {
            hud = new OverlayHud(dark, Look.Glass);
            hud.SetPosition(General.HudPosition);
            hud.SetTheme(dark, Look.Glass, Accent);
        }
        return hud;
    }

    internal RadialOverlay EnsureRadial()
    {
        if (radial == null)
        {
            radial = CreateRadialOverlay();
            radial.SetPosition(General.RadialPosition);
            radial.SetTheme(dark, Look.Glass, Accent);
        }
        return radial;
    }

    internal void NotifyHud(string title, string subtitle, int durationMs = 1800, OutputMode? modeOverride = null)
    {
        if (quitting || !General.HudEnabled) return;
        var s = CurrentStatusSnapshot;
        bool connected = s.Connected;
        bool waiting = !Paused && !connected;
        OutputMode mode = modeOverride ?? (s.Released ? OutputMode.Direct : s.Mode);
        bool direct = !Paused && connected && mode == OutputMode.Direct;
        EnsureHud().Show(title, subtitle, s.Model, mode, Paused, waiting, direct, durationMs);
        NotifyUiWindowOpenedForHealthProbe();
    }

    internal void NotifyBtIdleDisconnected(string model, int minutes)
    {
        NotifyHud(
            L.T("蓝牙手柄已自动关机", "BT Controller Powered Off"),
            L.F("空闲 {0} 分钟 · 已断开蓝牙", "Idle {0} min · Bluetooth disconnected", minutes),
            2400,
            OutputMode.Direct);
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var startupSw = Stopwatch.StartNew();
        var command = Environment.GetCommandLineArgs();
        string mode = command.Skip(1).FirstOrDefault() ?? "";
        if (string.IsNullOrEmpty(mode) && StoreEnv.IsPackaged && CoreRuntime.IsPackagedStartupActivation())
            mode = "--login";
        bool restart = mode == "--restart-admin";
        var setupPlan = restart ? ElevationSetupPlan.Parse(command) : default;
        bool explicitBackground = mode is "--tray" or "--login" || (restart && command.Contains("--tray"));
        trayLaunch = mode == "--tray" || (restart && command.Contains("--tray"));
        HeadlessHost.RecoveryLaunchState? recoveryLaunch = null;
        try
        {
            bool shouldSyncElevatedStartup = false;
            if (initialHandoff != null)
            {
                // Phase 3 seamless handoff from zero-WinUI HeadlessHost: adopt all live resources without disconnecting controller!
                var h = initialHandoff;
                mutex = h.Mutex;
                elevatedMutex = h.ElevatedMutex;
                updateRequest = h.UpdateRequest;
                engine = h.Engine;
                shell = h.Shell;
                foregroundMonitor = h.Foreground;
                Config = h.Config;
                General = h.General;
                Triggers = h.Triggers;
                AlwaysAdmin = h.AlwaysAdmin;
                permissionPending = h.PermissionPending;
                Manage = h.Manage;
                Paused = h.Paused;
                active = h.Active;
                focused = h.Focused;
                Recent = h.Recent;
                startupWarning = h.StartupWarning;
                lowBatteryNotified = h.LowBatteryNotified;
                lowBatteryDevicePath = h.LowBatteryDevicePath;
                lastTransportBt = h.LastTransportBt;
                btDisconnectGraceUntilMs = h.BtDisconnectGraceUntilMs;
                trayLaunch = true;
                if (h.UiRecentlyRecovered)
                    uiHealth.NotifyRecentlyRecovered(Environment.TickCount64);
                LoadLoginState();
                StartUpdates();
            }
            else
            {
                if (mode == "--install-sony")
                {
                    if (StoreEnv.IsStoreBuild) { Exit(); return; }
                    if (!VirtualSense.Elevated) { Shell.MessageBox(0, L.T("安装驱动需要管理员权限。", "Administrator privileges are required to install the driver."), "DualFusion", 48); Exit(); return; }
                    if (Shell.MessageBox(0, L.T("安装 HIDMaestro 2.4.2 的虚拟手柄驱动和本机受信任签名证书？此操作会更改 Windows 驱动和证书存储，仅虚拟 DS5 需要。", "Install the HIDMaestro 2.4.2 virtual controller driver and local signing certificate? Only needed for Virtual DS5."), L.T("确认安装驱动", "Install Driver"), 0x134) == 6)
                    {
                        using var ctx = new HIDMaestro.HMContext();
                        ctx.InstallDriver();
                        Shell.MessageBox(0, L.T("驱动已安装。使用虚拟 DS5 时，请在软件设置 → 通用中申请管理员权限。", "Driver installed. Enable Run as Admin in Settings → General to use Virtual DS5."), "DualFusion", 64);
                    }
                    Exit(); return;
                }
                if (mode == "--install-usbip")
                {
                    if (StoreEnv.IsStoreBuild) { Exit(); return; }
                    if (!VirtualSense.Elevated) { Shell.MessageBox(0, L.T("安装无线触觉驱动（USB/IP）需要管理员权限。", "Administrator privileges are required to install the USB/IP wireless haptics driver."), "DualFusion", 48); Exit(); return; }
                    if (Shell.MessageBox(0, L.T("安装微软签名的 USB/IP 复合设备驱动（用于蓝牙完整声学触觉、自适应扳机与手柄音频）？", "Install the Microsoft-signed USB/IP composite driver for Bluetooth HD haptics, adaptive triggers, and audio?"), L.T("确认安装无线触觉驱动", "Install Wireless Haptics Driver"), 0x134) == 6)
                    {
                        VirtualSense.InstallUsbip();
                        Shell.MessageBox(0, L.T("无线触觉驱动（USB/IP）已安装。", "Wireless haptics driver (USB/IP) installed."), "DualFusion", 64);
                    }
                    Exit(); return;
                }
                if (mode is "--test" or "--device" or "--loopback" or "--gamebar-test" or "--overclock-test" or "--gip-test")
                {
                    Environment.ExitCode = mode is "--overclock-test" or "--gip-test" && StoreEnv.IsStoreBuild ? 5 : Tests.Run(mode);
                    Exit(); return;
                }
                if (!Testing)
                {
                    if (restart) AwaitPrevious(command);
                    LoadGeneral();
                    recoveryLaunch = HeadlessHost.TakePreAcquiredRecovery();
                    var lease = HeadlessHost.TakePreAcquiredLease()
                        ?? Shell.TryAcquireSingleInstance(allowTakeover: !restart && !explicitBackground);
                    if (!lease.Acquired || lease.DesktopMutex == null)
                    {
                        lease.Dispose();
                        if (!explicitBackground)
                        {
                            Shell.WakeExisting();
                            Environment.ExitCode = 0;
                        }
                        else
                        {
                            Environment.ExitCode = 32;
                        }
                        Exit(); return;
                    }
                    mutex = lease.DesktopMutex;
                    elevatedMutex = lease.ElevatedMutex;
                    if (recoveryLaunch != null)
                    {
                        trayLaunch = false;
                        Paused = recoveryLaunch.Paused;
                        lowBatteryNotified = recoveryLaunch.Transfer.LowBatteryNotified;
                        lowBatteryDevicePath = recoveryLaunch.Transfer.LowBatteryNotified ? recoveryLaunch.Transfer.LowBatteryDevicePath : "";
                        uiHealth.NotifyRecentlyRecovered(Environment.TickCount64);
                    }
                    else
                    {
                        trayLaunch = !lease.TookOverFromStandard && StartInTray(mode, General.Silent, trayLaunch);
                        Paused = lease.InheritedPaused || ((trayLaunch || restart) && command.Contains("--paused"));
                    }
                    AlwaysAdmin = CoreRuntime.LoadPermission();
                    bool setup = recoveryLaunch == null && trayLaunch && command.Contains("--setup-start");
                    bool elevated = VirtualSense.Elevated;
                    bool storeIsolated = StoreEnv.IsPackaged || StoreEnv.IsStoreBuild;
                    permissionPending = setup && AlwaysAdmin == true && !elevated && !storeIsolated;
                    if (recoveryLaunch == null && AutoRequest(AlwaysAdmin, elevated, setup, storeIsolated) && await RequestAdminAsync(trayLaunch)) return;
                    shouldSyncElevatedStartup = recoveryLaunch == null && !setup && elevated && AlwaysAdmin == true && !storeIsolated && CoreRuntime.IsInstalled;
                    bool recovered = await Task.Run(() => Takeover.Recover());
                    if (!recovered)
                    {
                        startupWarning = L.T("无法恢复 HidHide 规则，请关闭 HidHide 配置器后重试。", "Failed to restore HidHide rules. Close HidHide Client and retry.");
                        Log.Write("启动警告：" + startupWarning);
                    }
                    Manage = Takeover.LoadPreference();
                    Config = Settings.Load(Settings.FileName);
                    if (setupPlan.HasAny)
                        startupSetupOutcome = await ExecuteElevationSetupPlanOnStartupAsync(setupPlan);
                    LoadTriggers();
                    StartUpdates();
                    engine = new(autoStart: false) { RadialMode = General.RadialTrigger, BtIdleDisconnectMinutes = General.BtIdleDisconnectMinutes, BtAntiSniffEnabled = General.BtAntiSniff, IsPaused = Paused };
                    if (recoveryLaunch != null && recoveryLaunch.Transfer.BtIdleElapsedMs > 0 && !string.IsNullOrEmpty(recoveryLaunch.Transfer.BtIdleDevicePath))
                        engine.SeedBtIdleTransfer(recoveryLaunch.Transfer.BtIdleDevicePath, recoveryLaunch.Transfer.BtIdleElapsedMs);
                }
            }

            dark = RequestedTheme == ApplicationTheme.Dark;
            if (!Testing && File.Exists(ThemeFile)) dark = File.ReadAllText(ThemeFile) == "dark";
            LoadAppearance();

            // Phase 2: Create ONLY primary quickWindow eagerly; companionWindow (Dashboard) is created lazily on first open!
            quickWindow = CreateQuickWindow();
            if (shouldSyncElevatedStartup && Environment.ProcessPath is { Length: > 0 } selfExeForStartup)
            {
                int epoch = System.Threading.Volatile.Read(ref loginMutationEpoch);
                long startupGen = ElevatedStartupTask.CurrentMutationGeneration;
                var dq = quickWindow.DispatcherQueue;
                _ = Task.Run(() =>
                {
                    if (ElevatedStartupTask.SyncStartupOnElevatedLaunch(
                            selfExeForStartup,
                            startupGen,
                            () => !quitting && AlwaysAdmin == true && System.Threading.Volatile.Read(ref loginMutationEpoch) == epoch))
                    {
                        TryEnqueueUi(dq, () =>
                        {
                            if (!quitting && !StartAtLogin && System.Threading.Volatile.Read(ref loginMutationEpoch) == epoch)
                            {
                                StartAtLogin = true;
                                companion?.SyncLoginToggle();
                            }
                        }, "SyncLoginTask");
                    }
                });
            }
            Coordinator = new TrayCoordinator(quickWindow, EnsureCompanionWindow, SafeUi)
            {
                IsModalBusy = () => Busy,
                CanAutoDismiss = () => shell?.HasTray == true,
                GroupDeactivated = () =>
                {
                    if (ModeCandidate.Active && !ModeCandidate.FromTray)
                        CancelModeCandidate();
                },
                GroupDismissing = () =>
                {
                    CancelXboxImpulseDebugTest();
                    if (ModeCandidate.Active && !ModeCandidate.FromTray)
                        CancelModeCandidate();
                    quickView.OnPrimaryHidden();
                    if (PreviewingProfile)
                    {
                        PreviewingProfile = false;
                        Apply(true);
                    }
                },
                RouteChanged = route =>
                {
                    if (route != CompanionRoute.Feel)
                        CancelXboxImpulseDebugTest();
                    companion?.ShowRoute(route);
                    quickView.HighlightActiveRoute(route);
                    if (engine != null)
                    {
                        bool diag = !Paused && Coordinator.IsCompanionVisible && companion?.Route == CompanionRoute.Telemetry;
                        engine.DiagnosticsRequested = diag;
                        engine.TelemetryRequested = !Paused && (Coordinator.IsPrimaryActiveVisible || diag);
                        if (!diag) System.Threading.Interlocked.Exchange(ref engine.TriggerLoadTestUntil, 0);
                    }
                    if (route is CompanionRoute.Log or CompanionRoute.SettingsDebug or CompanionRoute.Telemetry) Tick();
                },
                VisibilityChanged = visible =>
                {
                    if (engine != null)
                    {
                        bool diag = visible && !Paused && Coordinator.IsCompanionVisible && companion?.Route == CompanionRoute.Telemetry;
                        engine.DiagnosticsRequested = diag;
                        engine.TelemetryRequested = visible && !Paused;
                    }
                    if (visible)
                    {
                        EnsureFastTimer();
                        idleReclaim.ResetOnActivity();
                        quickView.OnPrimaryOpened();
                        if (General.LaunchAnimation)
                            quickView.Orb.PlayFusionIntro();
                        NotifyUiWindowOpenedForHealthProbe();
                    }
                    else
                    {
                        quickView.Orb.CancelFusionIntro();
                    }
                }
            };
            // OverlayHud and RadialOverlay are created lazily on first use (EnsureHud / EnsureRadial)
            // to keep cold startup fast and avoid spawning unused WinUI windows.
            if (engine != null)
            {
                engine.BtIdleDisconnectMinutes = General.BtIdleDisconnectMinutes;
                engine.BtAntiSniffEnabled = General.BtAntiSniff;
                engine.RadialOpenRequested = epoch => TryEnqueueUi(quickWindow.DispatcherQueue, () => OpenRadialFromGamepad(epoch), "RadialOpen");
                engine.RadialCloseRequested = epoch => TryEnqueueUi(quickWindow.DispatcherQueue, () => radial?.Close(epoch), "RadialClose");
                engine.RadialWakeUi = () => TryEnqueueUi(quickWindow.DispatcherQueue, () => radial?.WakeFromReducer(), "RadialWake");
                engine.PhysicalMicTapRequested = () => TryEnqueueUi(quickWindow.DispatcherQueue, () => OnPhysicalMicButtonTappedAsync(), "MicTap");
                engine.PhysicalHeadphonePluggedRequested = () => TryEnqueueUi(quickWindow.DispatcherQueue, () => OnPhysicalHeadphonePluggedAsync(), "HeadphonePlug");
                if (engine.ConsumePendingHeadphonePlug())
                    TryEnqueueUi(quickWindow.DispatcherQueue, () => OnPhysicalHeadphonePluggedAsync(), "HeadphonePlugHandoff");
                engine.BtIdleDisconnected = (model, minutes) => TryEnqueueUi(quickWindow.DispatcherQueue, () => NotifyBtIdleDisconnected(model, minutes), "BtIdleDisconnect");
                if (initialHandoff == null || !initialHandoff.EngineStarted)
                {
                    engine.Start();
                    if (!Testing)
                    {
                        _ = Task.Run(() =>
                        {
                            var h = AudioGuard.Inspect();
                            if (h.CaptureState == EndpointState.Unique && h.MicMuteValid)
                                engine?.SetMicLed(h.MicMuted);
                        });
                    }
                }
            }

            SetTheme(dark, false);
            int initialIdx = active != null
                ? Math.Max(0, Config.Profiles.IndexOf(active))
                : Math.Clamp(index, 0, Math.Max(0, Config.Profiles.Count - 1));
            Reload(initialIdx);
            if (Testing)
            {
                EnsureHud();
                EnsureRadial();
                shell = new(_ => { }, testing: true);
                shell.TrayAvailabilityChanged += _ => OnTrayAvailabilityChanged();
                SyncQuickWindowTrayChrome(shell.HasTray);
                RegisterShortcuts();
                await Smoke(); Quit(); return;
            }

            if (shell != null)
            {
                shell.RebindDispatch(id => TryEnqueueUi(quickWindow.DispatcherQueue, () => TrayAction(id), "TrayAction"));
                shell.BindAdminTakeoverHandler(EvaluateAdminTakeoverAsync);
                bool coldNoTrayHandoff = initialHandoff is { EngineStarted: false };
                shell.DeviceChanged += () =>
                {
                    if (coldNoTrayHandoff) engine?.NotifyDeviceChange();
                    TryEnqueueUi(quickWindow.DispatcherQueue, () => onboarding?.OnDeviceChanged(), "OobeDeviceChanged");
                };
                shell.TrayScrolled += delta => TryEnqueueUi(quickWindow.DispatcherQueue, () => OnTrayIconScrolled(delta), "TrayScroll");
                shell.TrayAvailabilityChanged += _ => TryEnqueueUi(quickWindow.DispatcherQueue, OnTrayAvailabilityChanged, "TrayAvailabilityChanged");
                shell.SetTrayScrollEnabled(General.TrayScroll);
                shell.ResumeTrayScrollAfterHandoff();
                if (coldNoTrayHandoff) RegisterShortcuts();
            }
            else
            {
                Log.Write($"DualFusion {DebugReport.Version} 启动，管理员={VirtualSense.Elevated}，OSBuild={Environment.OSVersion.Version.Build}，准备耗时={startupSw.ElapsedMilliseconds}ms");
                shell = new(id => TryEnqueueUi(quickWindow.DispatcherQueue, () => TrayAction(id), "TrayAction"), testing: false);
                shell.BindAdminTakeoverHandler(EvaluateAdminTakeoverAsync);
                shell.DeviceChanged += () =>
                {
                    engine?.NotifyDeviceChange();
                    TryEnqueueUi(quickWindow.DispatcherQueue, () => onboarding?.OnDeviceChanged(), "OobeDeviceChanged");
                };
                shell.TrayScrolled += delta => TryEnqueueUi(quickWindow.DispatcherQueue, () => OnTrayIconScrolled(delta), "TrayScroll");
                shell.TrayAvailabilityChanged += _ => TryEnqueueUi(quickWindow.DispatcherQueue, OnTrayAvailabilityChanged, "TrayAvailabilityChanged");
                shell.SetTrayScrollEnabled(General.TrayScroll);
                RegisterShortcuts();
            }

            SyncQuickWindowTrayChrome(shell.HasTray);

            // Phase 1: Win32 SetWinEventHook foreground monitor replaces 240 ms / 700 ms polling.
            foregroundMonitor ??= new ForegroundMonitor(Config);
            foregroundMonitor.SyncWatchPaths(Config);
            foregroundMonitor.ForegroundChanged += path => TryEnqueueUi(quickWindow.DispatcherQueue, () => OnForegroundChanged(path), "ForegroundChanged");

            timer = quickWindow.DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(40);
            timerFast = true;
            timer.Tick += (_, _) => SafeUi(Tick, "UiTimerTick");
            timer.Start();

            if (initialHandoff == null || !initialHandoff.EngineStarted)
            {
                Observe(foregroundMonitor.CurrentPath);
                foregroundMonitor.SweepMissingWatchPaths(Config, Environment.TickCount64, force: true);
                Apply(true);
            }
            if (engine != null) engine.GameBarFocused = Settings.IsOverlay(foregroundMonitor.CurrentPath);
            var queue = quickWindow.DispatcherQueue;
            gameBarMonitor = new GameBarMonitor(
                redirected => TryEnqueueUi(queue, () => BarChanged(redirected), "GameBarChanged"), Log.Write);

            if (initialHandoff != null)
            {
                ExecuteHandoffAction(initialHandoff);
                Tick();
                ScheduleBackgroundWarmup();
                Log.Write($"DualFusion WinUI 按需接管完成，动作={initialHandoff.Action}，WinUI 唤醒耗时={startupSw.ElapsedMilliseconds}ms");
            }
            else if (recoveryLaunch != null)
            {
                onboardingAutoChecked = true;
                ShowQuick();
                if (recoveryLaunch.OpenTarget == CoreRuntime.RecoverOpenTarget.Settings)
                    OpenCompanion(CompanionRoute.SettingsGeneral, toggleIfSame: false);
                Tick();
                updateRequest = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\DualFusion.Update." + Environment.ProcessId);
                ScheduleBackgroundWarmup();
                Log.Write($"DualFusion 界面恢复重启完成，目标={recoveryLaunch.OpenTarget}，暂停={Paused}，耗时={startupSw.ElapsedMilliseconds}ms");
            }
            else
            {
                bool firstLaunch = !File.Exists(Settings.FileName) && !File.Exists(GeneralFile);
                bool needsOnboarding = General.OnboardingVersion < GeneralOptions.CurrentOnboardingVersion;
                if (firstLaunch || (needsOnboarding && mode != "--login")) trayLaunch = false;
                if (restart && command.Contains("--permissions"))
                {
                    onboardingAutoChecked = true;
                    ShowQuick();
                    OpenCompanion(CompanionRoute.SettingsGeneral, toggleIfSame: false);
                }
                else if (restart && setupPlan.HasAny)
                {
                    var outcome = startupSetupOutcome ?? new SetupPlanOutcome(true, true, null);
                    onboardingAutoChecked = true;
                    if (!outcome.AllOk)
                    {
                        string msg = outcome.ErrorMessage ?? L.T("请打开设置 → 驱动检查状态或重试", "Check Settings → Drivers and retry");
                        if (setupPlan.MarkOobeDone)
                        {
                            bool expectBtDs5 = setupPlan.EnableBtDs5 && !(setupPlan.InitialMode.HasValue && setupPlan.InitialModeBluetooth && setupPlan.InitialMode != OutputMode.DS5);
                            bool retryBt = setupPlan.EnableBtDs5 && (!outcome.UsbipOk || (expectBtDs5 && (dirty || Edited.ModeFor(true) != OutputMode.DS5)));
                            bool retryOc = setupPlan.EnableOverclock && !outcome.OverclockOk;
                            OpenOnboarding(manual: true);
                            onboarding?.ShowStep2WithError(msg, retryBtDs5: retryBt, retryOc: retryOc);
                        }
                        else
                        {
                            ShowQuick();
                        }
                        NotifyHud(L.T("部分配置未完成", "Setup Incomplete"), msg, 3600);
                    }
                    else
                    {
                        ShowQuick();
                        if (setupPlan.ShowBtReadyHud)
                        {
                            NotifyHud(L.T("蓝牙全功能已启用", "Wireless Full Mode Enabled"),
                                L.T("已配置无线高清触觉、自适应扳机与音频", "Configured wireless HD haptics, adaptive triggers & audio"),
                                2600, OutputMode.DS5);
                        }
                    }
                }
                else if (!trayLaunch || !shell.HasTray)
                {
                    ShowQuick();
                }
                Tick();
                updateRequest = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\DualFusion.Update." + Environment.ProcessId);
                ScheduleBackgroundWarmup();
                Log.Write($"DualFusion 启动完成，总耗时={startupSw.ElapsedMilliseconds}ms，托盘={shell.HasTray}，静默={trayLaunch}");
            }
        }
        catch (Exception ex)
        {
            Report(ex);
            if (!Testing && !trayLaunch) Shell.MessageBox(0, ex.Message, "DualFusion", 16);
            Quit(); Environment.ExitCode = 1;
        }
    }

    void ExecuteHandoffAction(HandoffState h)
    {
        switch (h.Action)
        {
            case HandoffActionKind.ShowQuick:
                ShowQuick();
                break;
            case HandoffActionKind.OpenCompanion:
                ShowQuick();
                OpenCompanion(h.ActionRoute, toggleIfSame: false);
                break;
            case HandoffActionKind.OpenRadialFromGamepad:
                OpenRadialFromGamepad(h.RadialEpoch);
                break;
            case HandoffActionKind.ToggleRadial:
                ToggleRadialOverlay(fromGamepad: false);
                break;
            case HandoffActionKind.NotifyHud:
                NotifyHud(h.HudTitle, h.HudSubtitle, h.HudDurationMs, h.HudModeOverride);
                break;
            case HandoffActionKind.StepTrayScroll:
                OnTrayIconScrolled(h.TrayScrollSteps);
                break;
        }
    }

    void EnsureFastTimer()
    {
        if (!timerFast)
        {
            timerFast = true;
            if (timer != null) timer.Interval = TimeSpan.FromMilliseconds(40);
        }
    }

    void OnForegroundChanged(string path)
    {
        if (quitting || Testing) return;
        bool opening = engine != null && Interlocked.Read(ref engine.GuideUntil) > Environment.TickCount64;
        bool bar = Settings.IsOverlay(path);
        if (engine != null) engine.GameBarFocused = bar || gameBarRedirected;
        string before = focused;
        Observe(bar || (opening && (path == "" || Path.GetFileName(path).Equals("ShellExperienceHost.exe", StringComparison.OrdinalIgnoreCase))) ? "GameBar.exe" : path);
        if (active == null || before != focused || foregroundMonitor?.HasAnyRunning == true) Apply();
    }

    void ScheduleBackgroundWarmup()
    {
        if (Testing || quitting) return;
        // Pre-warm registry fonts, driver/library health, and bound game exe icons off the UI thread.
        // Avoid showing an off-screen (-32000,-32000) companion window at startup, which can interfere
        // with focus/activation and Win10 DWM composition.
        var boundPaths = Config.Profiles.Skip(1).Select(p => p.Exe).Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
        _ = Task.Run(() =>
        {
            try { Dashboard.PrewarmFonts(); } catch { }
            try { Components.Prewarm(); } catch { }
            try { ExeIcon.PrewarmPixels(boundPaths, large: true); } catch { }
        });
    }

    internal static nint Handle(Window w) => WinRT.Interop.WindowNative.GetWindowHandle(w);

    Window CreateQuickWindow()
    {
        var window = new Window { Title = "DualFusion" };
        quickView = new QuickFlyout(this, window);
        window.Content = quickView;
        var appWin = window.AppWindow;
        appWin.SetIcon(Shell.Icon);
        try { appWin.IsShownInSwitchers = false; } catch (NotImplementedException) { }
        var presenter = (OverlappedPresenter)appWin.Presenter;
        presenter.IsResizable = presenter.IsMaximizable = presenter.IsMinimizable = false;
        presenter.SetBorderAndTitleBar(false, false);
        string chrome = GlassBackdrop.ApplyChrome(Handle(window), dark, GlassBackdrop.IsHighContrast());
        if (!Testing) Log.Write("主窗口边框样式 " + chrome);
        appWin.Closing += (_, e) =>
        {
            if (quitting) return;
            if (shell is { HasTray: false } && !shell.TryRestoreTrayIcon()) { window.DispatcherQueue.TryEnqueue(Quit); return; }
            e.Cancel = true;
            if (!Busy) HideQuick();
        };
        return window;
    }

    Window EnsureCompanionWindow()
    {
        if (companionWindow != null) return companionWindow;
        companionWindow = CreateCompanionWindow();
        if (companion != null)
        {
            companion.RequestedTheme = dark ? ElementTheme.Dark : ElementTheme.Light;
            var family = Look.Font == "" ? FontFamily.XamlAutoFontFamily : new FontFamily(Look.Font);
            var brush = ThemeSurface.Panel(Look, dark, BackgroundPhoto != null);
            companion.ApplyLook(Look, dark, BackgroundPhoto, family, brush);
            companion.Sync();
        }
        EnsureWallpaperPrewarmed();
        return companionWindow;
    }

    Window CreateCompanionWindow()
    {
        var window = new Window { Title = L.T("DualFusion · 配置", "DualFusion · Settings") };
        companion = new Dashboard(this, window);
        window.Content = companion;
        var appWin = window.AppWindow;
        appWin.SetIcon(Shell.Icon);
        try { appWin.IsShownInSwitchers = false; } catch (NotImplementedException) { }
        var presenter = (OverlappedPresenter)appWin.Presenter;
        presenter.IsResizable = presenter.IsMaximizable = presenter.IsMinimizable = false;
        presenter.SetBorderAndTitleBar(false, false);
        GlassBackdrop.ApplyChrome(Handle(window), dark, GlassBackdrop.IsHighContrast());
        appWin.Closing += (_, e) =>
        {
            if (quitting || releasingCompanionWindow) return;
            e.Cancel = true;
            if (!Busy) Coordinator.CloseCompanion();
        };
        return window;
    }

    bool physicalMicBusy;
    async void OnPhysicalMicButtonTappedAsync()
    {
        if (physicalMicBusy || quitting || Testing || Paused) return;
        physicalMicBusy = true;
        try
        {
            var snap = CurrentStatusSnapshot;
            bool directUsb = snap.Released && !snap.ProbedBluetooth && snap.DevicePath.Length > 0;
            string devPath = snap.DevicePath;
            var (res, ledWritten) = await Task.Run(() =>
            {
                var r = AudioGuard.ToggleMicMuteFast();
                bool wrote = r.Ok && directUsb && Reports.TryWriteMicLed(devPath, r.Muted, isBluetooth: false);
                return (r, wrote);
            });
            if (quitting) return;
            if (res.Ok)
            {
                engine?.NotifyManualMicToggle();
                engine?.SetMicLed(res.Muted, alreadyWritten: ledWritten, force: !ledWritten, directWrite: !ledWritten);
                quickView?.NotifyMicStateChanged(res.Muted);
                NotifyHud(res.Muted ? L.T("手柄麦克风已静音", "Controller Mic Muted") : L.T("手柄麦克风已开启", "Controller Mic Unmuted"), (active ?? Edited).Title, 1400);
            }
            else if (res.State == EndpointState.Ambiguous)
            {
                NotifyHud(L.T("检测到多个手柄麦克风", "Multiple Controller Mics"), L.T("请只连接一只 DualSense 手柄", "Connect only one DualSense controller"), 1800);
            }
            else if (res.State == EndpointState.Missing)
            {
                NotifyHud(L.T("未找到 USB 手柄麦克风", "USB Controller Mic Not Found"), L.T("通过 USB 连接即可使用静音键开关麦克风", "Connect via USB to toggle mic with Mute button"), 1800);
            }
            else
            {
                NotifyHud(L.T("麦克风状态修改失败", "Mic Toggle Failed"), res.Message, 1800);
            }
        }
        finally
        {
            physicalMicBusy = false;
        }
    }

    bool headphoneCapBusy;
    async void OnPhysicalHeadphonePluggedAsync()
    {
        if (headphoneCapBusy || quitting || Testing || Paused) return;
        headphoneCapBusy = true;
        try
        {
            engine?.ConsumePendingHeadphonePlug();
            if (!General.EffectiveHeadphoneSafeCap)
            {
                var h = await Task.Run(() => AudioGuard.Inspect(preferVirtual: false, strictScope: true));
                if (quitting) return;
                quickView?.RefreshAudioNow();
                if (h.RenderState == EndpointState.Unique && h.VolumeValid && h.VolumePercent > AudioGuard.SafeHeadphoneMaxPercent)
                {
                    NotifyHud(
                        L.T("检测到 3.5mm 耳机插入", "3.5mm Headset Connected"),
                        L.F("当前手柄音量 {0}%，可在直连声音菜单开启自动限幅", "Controller volume is {0}%; enable auto-cap in Direct audio menu", h.VolumePercent),
                        2600);
                }
                return;
            }
            var curProf = active ?? Edited;
            bool wiredDirect = !CurrentTransportIsBt && curProf.ModeFor(false) == OutputMode.Direct;
            bool clampedProfile = false;
            if (wiredDirect && curProf.Speaker > AudioGuard.SafeHeadphoneMaxPercent)
            {
                curProf.Speaker = AudioGuard.SafeHeadphoneMaxPercent;
                clampedProfile = true;
                Draft.SyncLiveFieldsFrom(Edited);
                QueueSave();
                Apply(true);
                RefreshViews();
            }
            var cap = await Task.Run(() => AudioGuard.CapPhysicalRenderVolumeIfAbove(AudioGuard.SafeHeadphoneMaxPercent));
            engine?.NotifyPersistentRenderBaseline(AudioGuard.SafeHeadphoneMaxPercent, clampOnly: true);
            if (quitting) return;
            quickView?.RefreshAudioNow();
            if (cap.Ok && (cap.Capped || clampedProfile))
            {
                NotifyHud(
                    L.T("检测到 3.5mm 耳机插入", "3.5mm Headset Connected"),
                    L.F("手柄音量已自动限幅至 {0}% 保护听力", "Controller volume capped at {0}% for hearing safety", cap.FinalPercent),
                    2400);
            }
            else if (!cap.Ok)
            {
                Log.Write("3.5mm 耳机插入音量限幅未完成：" + cap.Message);
            }
        }
        finally
        {
            headphoneCapBusy = false;
        }
    }

    string ResolveForegroundGameExe(nint anchorHwnd)
    {
        static bool IsUsableGameExe(string path)
        {
            if (string.IsNullOrEmpty(path) || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return false;
            if (Settings.IsOverlay(path)) return false;
            string name = Path.GetFileName(path);
            return !name.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase) &&
                   !name.Equals("ShellExperienceHost.exe", StringComparison.OrdinalIgnoreCase) &&
                   !name.Equals("StartMenuExperienceHost.exe", StringComparison.OrdinalIgnoreCase) &&
                   !name.Equals("DualFusion.exe", StringComparison.OrdinalIgnoreCase);
        }

        if (anchorHwnd != 0)
        {
            string fromAnchor = Native.WindowImagePath(anchorHwnd);
            if (IsUsableGameExe(fromAnchor)) return fromAnchor;
        }
        if (IsUsableGameExe(focused)) return focused;
        if (IsUsableGameExe(Recent)) return Recent;
        return "";
    }

    RadialOverlay CreateRadialOverlay()
    {
        var r = new RadialOverlay(dark, Look.Glass);
        r.ModeChosen += (epoch, mode) =>
        {
            if (epoch != 0 && radialEpoch != 0 && epoch != radialEpoch) return;
            CancelModeCandidate();
            var target = radialTarget != null && Config.Profiles.Contains(radialTarget) ? radialTarget : active ?? Edited;
            if (Paused) Paused = false;
            target.SetModeFor(CurrentTransportIsBt, mode);
            Change();
            if (companion?.Route is CompanionRoute.Mapping or CompanionRoute.Axes or CompanionRoute.Feel or CompanionRoute.KeyboardMapping or CompanionRoute.Profiles)
                companion.BuildEditor();
            NotifyHud($"{target.Title} · {ProtocolTheme.OutputFullName(mode)}",
                mode == OutputMode.Direct ? L.T("已切换至原生直连", "Switched to Direct mode") : (Manage ? L.T("已生效 · 实体手柄已隐藏", "Active · Physical hidden") : L.T("切换已生效", "Mode active")),
                modeOverride: mode);
        };
        r.IntensityChanged += (epoch, val) =>
        {
            if (epoch != 0 && radialEpoch != 0 && epoch != radialEpoch) return;
            var target = radialTarget != null && Config.Profiles.Contains(radialTarget) ? radialTarget : active ?? Edited;
            var effMode = ModeOf(target);
            if (effMode == OutputMode.Direct) target.Speaker = val;
            else if (effMode != OutputMode.Keyboard) target.Rumble = val;
            ChangeLive();
        };
        r.PauseToggled += _ => TogglePause();
        r.HidHideToggled += _ =>
        {
            if (Manage)
            {
                SetManage(false);
                NotifyHud(L.T("HidHide 防双输入已关闭", "HidHide Cloaking Disabled"), L.T("已撤销实体手柄隐藏规则", "Physical controller is visible again"));
                return;
            }
            var probe = Takeover.Inspect();
            if (probe.Usable)
            {
                SetManage(true);
                NotifyHud(L.T("HidHide 防双输入已开启", "HidHide Cloaking Enabled"), L.T("虚拟模式下自动隐藏实体手柄", "Physical controller hidden in virtual modes"));
                return;
            }
            r.Close();
            if (probe.Installed)
            {
                NotifyHud(L.T("HidHide 暂不可用", "HidHide Temporarily Unavailable"),
                    probe.State == HidHideState.InverseMode
                        ? L.T("请在 HidHide Client 中关闭反向名单模式", "Disable Inverse mode in HidHide Client")
                        : probe.State == HidHideState.Busy
                            ? L.T("请先关闭 HidHide Client 配置器后重试", "Close HidHide Client and retry")
                            : L.T("请在「设置 → 驱动」检查 HidHide 状态", "Check HidHide status in Settings → Drivers"),
                    2600);
                return;
            }
            OpenOnboarding(manual: true);
        };
        r.SaveGameProfileRequested += (epoch, previewMode) =>
        {
            if (epoch != 0 && radialEpoch != 0 && epoch != radialEpoch) return;
            string gameExe = ResolveForegroundGameExe(r.AnchorForegroundHwnd);
            if (string.IsNullOrEmpty(gameExe))
            {
                NotifyHud(L.T("未检测到前台游戏", "No Foreground Game Detected"), L.T("请先切回游戏窗口后再保存方案", "Switch back to your game window before saving"), 1800);
                return;
            }
            var source = radialTarget != null && Config.Profiles.Contains(radialTarget) ? radialTarget : active ?? Edited;
            var snapshot = source.Copy();
            snapshot.SetModeFor(CurrentTransportIsBt, previewMode);

            int existingIdx = Config.Profiles.FindIndex(p => p.Exe.Equals(gameExe, StringComparison.OrdinalIgnoreCase));
            int targetIdx;
            bool created = false;
            if (existingIdx > 0)
            {
                Config.Profiles[existingIdx] = Config.Profiles[existingIdx].WithParametersFrom(snapshot);
                targetIdx = existingIdx;
            }
            else
            {
                var bound = snapshot with { RuntimeKey = Guid.NewGuid(), Exe = gameExe, Name = "", WhileRunning = true, Guide = snapshot.Guide };
                Config.Profiles.Add(bound);
                targetIdx = Config.Profiles.Count - 1;
                created = true;
            }
            Config.Auto = true;
            var savedProfile = Config.Profiles[targetIdx];
            radialTarget = savedProfile;
            Reload(targetIdx);
            Change();
            var savedMode = ModeOf(savedProfile);
            NotifyHud(
                created ? L.F("已为「{0}」保存方案", "Saved Profile for “{0}”", savedProfile.Title) : L.F("已更新「{0}」方案", "Updated Profile for “{0}”", savedProfile.Title),
                ProtocolTheme.OutputFullName(savedMode),
                durationMs: 2000,
                modeOverride: savedMode);
        };
        r.OpenMappingRequested += epoch =>
        {
            if (epoch != 0 && radialEpoch != 0 && epoch != radialEpoch) return;
            var target = radialTarget != null && Config.Profiles.Contains(radialTarget) ? radialTarget : active ?? Edited;
            int idx = Config.Profiles.IndexOf(target);
            if (idx >= 0 && idx != index) Select(idx);
            var effMode = ModeOf(Edited);
            if (effMode == OutputMode.Direct) return;
            ShowQuick();
            OpenCompanion(effMode == OutputMode.Keyboard ? CompanionRoute.KeyboardMapping : CompanionRoute.Mapping, toggleIfSame: false);
        };
        r.Closed += epoch =>
        {
            radialTarget = null;
            radialEpoch = 0;
            engine?.EndRadial(epoch);
            Apply();
        };
        return r;
    }

    void OpenRadialFromGamepad(long epoch)
    {
        if (Busy || quitting)
        {
            engine?.RejectRadialOpen(epoch);
            return;
        }
        EnsureFastTimer();
        var r = EnsureRadial();
        CancelModeCandidate();
        if (r.IsOpen)
        {
            r.Close();
            engine?.RejectRadialOpen(epoch);
            return;
        }

        nint fgHwnd = GetForegroundWindow();
        var s = CurrentStatusSnapshot;
        var target = radialTarget = active ?? Edited;
        radialEpoch = epoch;
        bool isBt = s.Connected && (s.Raw is Frame rf ? rf.BT : s.ProbedBluetooth);
        var effMode = target.ModeFor(isBt);
        var modes = ProtocolTheme.ModesFor(s.Model, effMode, isBt);
        bool waiting = !Paused && !s.Connected;
        int intensity = effMode == OutputMode.Direct ? target.Speaker : target.Rumble;

        if (engine != null && !engine.ConfirmRadialOpen(epoch, modes, effMode,
            intensity < 0 ? 100 : intensity, effMode != OutputMode.Keyboard))
        {
            radialTarget = null;
            radialEpoch = 0;
            return;
        }

        r.Open(s.Model, effMode, target.Title, Paused, waiting, Manage, intensity,
            fromGamepad: true, epoch: epoch, reducer: engine?.Radial, foregroundHwnd: fgHwnd, bluetooth: isBt,
            battery: s.EffectiveBattery, charging: s.EffectiveCharging);
        NotifyUiWindowOpenedForHealthProbe();
    }

    internal void ToggleRadialOverlay(bool fromGamepad)
    {
        if (Busy || quitting) return;
        EnsureFastTimer();
        var r = EnsureRadial();
        if (r.IsOpen)
        {
            r.Close();
            return;
        }
        CancelModeCandidate();
        var s = CurrentStatusSnapshot;
        var target = radialTarget = active ?? Edited;
        bool isBt = s.Connected && (s.Raw is Frame rf ? rf.BT : s.ProbedBluetooth);
        var effMode = target.ModeFor(isBt);
        var modes = ProtocolTheme.ModesFor(s.Model, effMode, isBt);
        bool waiting = !Paused && !s.Connected;
        int intensity = effMode == OutputMode.Direct ? target.Speaker : target.Rumble;
        long epoch = engine?.BeginUiRadial(modes, effMode,
            intensity < 0 ? 100 : intensity, effMode != OutputMode.Keyboard) ?? 1;
        radialEpoch = epoch;
        r.Open(s.Model, effMode, target.Title, Paused, waiting, Manage, intensity,
            fromGamepad: fromGamepad, epoch: epoch, reducer: engine?.Radial, foregroundHwnd: fromGamepad ? GetForegroundWindow() : 0, bluetooth: isBt,
            battery: s.EffectiveBattery, charging: s.EffectiveCharging);
        NotifyUiWindowOpenedForHealthProbe();
    }

    void TrayAction(int id)
    {
        if (takeoverReserved && id != 4) return;
        if (Busy && id is not (3 or 4 or 7)) return;
        if (id is (0 or 1 or 2) && uiHealth.IsCorrupted && !reclaimInProgress && !StoreEnv.IsPackaged && !StoreEnv.IsStoreBuild)
        {
            var reclaimInput = CaptureIdleReclaimInput();
            if (IdleReclaimPolicy.CanRestartZeroDisconnect(in reclaimInput))
            {
                TryRecoverUiProcessAsync(UiRecoveryKind.UserSeamless, id == 2 ? CoreRuntime.RecoverOpenTarget.Settings : CoreRuntime.RecoverOpenTarget.Quick);
                return;
            }
            NotifyUiDegradedIfDue(Environment.TickCount64, inGameVirtual: reclaimInput.VirtualOutputActive || reclaimInput.HidHideActive || reclaimInput.HasGameBoundProfileActive);
        }
        switch (id)
        {
            case 0:
                if (Coordinator.IsPrimaryActiveVisible) HideQuick();
                else if (Environment.TickCount64 - Coordinator.LastDismissedTick > 260) ShowQuick();
                break;
            case 1: ShowQuick(); break;
            case 2:
                ShowQuick();
                OpenCompanion(CompanionRoute.SettingsGeneral, toggleIfSame: false);
                break;
            case 3: TogglePause(); break;
            case 4: Quit(); break;
            case 5:
                ShowQuick();
                OpenCompanion(CompanionRoute.Log, toggleIfSame: false);
                break;
            case 6: ToggleRadialOverlay(fromGamepad: false); break;
            case 7:
                HandleManualRestartUiRequestAsync();
                break;
        }
    }

    internal void ShowQuick()
    {
        if (Busy || quitting) return;
        if (onboarding is { IsVisible: true })
        {
            try { onboarding.HostWindow.Activate(); } catch { }
            return;
        }
        if (!Testing && !onboardingAutoChecked && General.OnboardingVersion < GeneralOptions.CurrentOnboardingVersion)
        {
            onboardingAutoChecked = true;
            OpenOnboarding(manual: false);
            return;
        }
        EnsureFastTimer();
        nextInfo = 0;
        EnsureWallpaperPrewarmed();
        if (!Testing && engine != null && CurrentWarningText != "")
            engine.RecheckCompositeAudio();
        Coordinator.ShowPrimary(activate: true);
        SyncTrayTooltip(CurrentStatusSnapshot, Environment.TickCount64, forceRetry: true);
        Dashboard.Rise(quickView);
        OfferPermission(quickView, quickWindow);
    }

    internal void OpenOnboarding(bool manual = false)
    {
        if (Busy || quitting) return;
        if (onboarding is { IsVisible: true })
        {
            try { onboarding.HostWindow.Activate(); } catch { }
            return;
        }
        CancelModeCandidate();
        if (!Testing) Coordinator?.HideAll(recordDismissTime: false);
        EnsureFastTimer();
        onboarding = new OnboardingWindow(this, dark, Look.Glass);
        onboarding.ShowCentered();
        NotifyUiWindowOpenedForHealthProbe();
    }

    internal void CloseOnboarding(bool markDone, bool openQuickAfter)
    {
        if (markDone && General.OnboardingVersion < GeneralOptions.CurrentOnboardingVersion)
            SaveGeneral(General with { OnboardingVersion = GeneralOptions.CurrentOnboardingVersion });
        onboardingAutoChecked = true;
        var win = onboarding;
        onboarding = null;
        win?.HideAndClose();
        if (openQuickAfter && !Testing && !quitting)
            ShowQuick();
    }

    internal void OnOnboardingWindowClosedUnexpectedly()
    {
        if (onboarding == null) return;
        if (General.OnboardingVersion < GeneralOptions.CurrentOnboardingVersion)
            SaveGeneral(General with { OnboardingVersion = GeneralOptions.CurrentOnboardingVersion });
        onboardingAutoChecked = true;
        onboarding.Dispose();
        onboarding = null;
    }

    internal readonly record struct SetupPlanOutcome(bool UsbipOk, bool OverclockOk, string? ErrorMessage)
    {
        internal bool AllOk => UsbipOk && OverclockOk && string.IsNullOrEmpty(ErrorMessage);
    }

    SetupPlanOutcome? startupSetupOutcome;

    async Task<SetupPlanOutcome> ExecuteElevationSetupPlanOnStartupAsync(ElevationSetupPlan plan)
    {
        bool usbipOk = true;
        bool ocOk = true;
        var errors = new List<string>();

        if (plan.ProfileIndex >= 0 && plan.ProfileIndex < Config.Profiles.Count)
            index = plan.ProfileIndex;
        if (plan.SetHidHide is bool hid)
        {
            try
            {
                Takeover.SavePreference(hid);
                Manage = hid;
            }
            catch (Exception ex)
            {
                Log.Write("保存 HidHide 偏好失败：" + ex.Message);
                errors.Add(L.F("HidHide 偏好保存失败：{0}", "Failed to save HidHide setting: {0}", ex.Message));
            }
        }
        if (plan.SetAlwaysAdmin && !StoreEnv.IsPackaged && !StoreEnv.IsStoreBuild)
        {
            try
            {
                SetPermission(true);
            }
            catch (Exception ex)
            {
                Log.Write("保存管理员权限设置失败：" + ex.Message);
                errors.Add(L.F("管理员权限设置保存失败：{0}", "Failed to save Always Admin setting: {0}", ex.Message));
            }
        }

        bool canRunPrivileged = !StoreEnv.IsStoreBuild && VirtualSense.Elevated;

        if (plan.InstallUsbip)
        {
            if (!canRunPrivileged)
            {
                usbipOk = false;
                errors.Add(L.T("安装 USB/IP 驱动需要管理员权限", "Administrator privileges required for USB/IP"));
            }
            else
            {
                try
                {
                    usbipOk = await Task.Run(() =>
                    {
                        if (!VirtualSense.IsUsbipAvailable())
                            VirtualSense.InstallUsbip();
                        return VirtualSense.IsUsbipAvailable();
                    });
                    if (usbipOk) Log.Write("单次提权已自动安装 USB/IP 复合驱动");
                    else errors.Add(L.T("USB/IP 驱动安装后未就绪，请重启或检查设备管理器", "USB/IP driver did not become ready after install"));
                }
                catch (Exception ex)
                {
                    usbipOk = false;
                    Log.Write("自动安装 USB/IP 失败：" + ex.Message);
                    errors.Add(L.F("USB/IP 安装失败：{0}", "USB/IP install failed: {0}", ex.Message));
                }
            }
        }

        if (plan.EnableOverclock)
        {
            if (!canRunPrivileged)
            {
                ocOk = false;
                errors.Add(L.T("开启 USB 1000Hz 需要管理员权限", "Administrator privileges required for USB 1000Hz"));
            }
            else
            {
                try
                {
                    string msg = await Task.Run(() => Overclock.Enable1000Hz());
                    Log.Write("单次提权已开启 USB 1000Hz：" + msg);
                }
                catch (Exception ex)
                {
                    ocOk = false;
                    Log.Write("自动开启 1000Hz 失败：" + ex.Message);
                    errors.Add(L.F("USB 1000Hz 开启失败：{0}", "USB 1000Hz failed: {0}", ex.Message));
                }
            }
        }

        bool applyBtDs5 = plan.EnableBtDs5 && (!plan.InstallUsbip || usbipOk) && !(plan.InitialMode.HasValue && plan.InitialModeBluetooth);
        bool applyInitialMode = plan.InitialMode is OutputMode im0 &&
            !(im0 is OutputMode.DS5 or OutputMode.DSE && plan.InstallUsbip && !usbipOk);
        if ((applyBtDs5 || applyInitialMode) && Config.Profiles.Count > 0)
        {
            int targetIdx = plan.ProfileIndex >= 0 && plan.ProfileIndex < Config.Profiles.Count
                ? plan.ProfileIndex
                : Math.Clamp(index, 0, Config.Profiles.Count - 1);
            var target = active ?? Config.Profiles[targetIdx];
            if (applyBtDs5) target.SetModeFor(bluetooth: true, OutputMode.DS5);
            if (applyInitialMode && plan.InitialMode is OutputMode chosen)
                target.SetModeFor(bluetooth: plan.InitialModeBluetooth, chosen);
            try { Config.Save(Settings.FileName); }
            catch (Exception ex)
            {
                dirty = true;
                saveError = L.T("保存失败 · ", "Save failed · ") + ex.Message;
                Log.Write("保存初始模式失败：" + ex.Message);
                errors.Add(saveError);
            }
        }

        if (plan.MarkOobeDone && usbipOk && ocOk && errors.Count == 0 && General.OnboardingVersion < GeneralOptions.CurrentOnboardingVersion)
        {
            try { SaveGeneral(General with { OnboardingVersion = GeneralOptions.CurrentOnboardingVersion }); }
            catch (Exception ex)
            {
                Log.Write("保存引导状态失败：" + ex.Message);
                errors.Add(L.F("引导状态保存失败：{0}", "Failed to save onboarding state: {0}", ex.Message));
            }
        }

        return new SetupPlanOutcome(usbipOk, ocOk, errors.Count > 0 ? string.Join("；", errors) : null);
    }

    internal async Task<SetupPlanOutcome> ApplySetupPlanInPlaceAsync(ElevationSetupPlan plan)
    {
        bool usbipOk = true;
        bool ocOk = true;
        var errors = new List<string>();

        if (plan.ProfileIndex >= 0 && plan.ProfileIndex < Config.Profiles.Count && plan.ProfileIndex != index)
            Select(plan.ProfileIndex);
        if (plan.SetHidHide is bool hid && hid != Manage)
        {
            try { SetManage(hid); }
            catch (Exception ex)
            {
                Log.Write("保存 HidHide 偏好失败：" + ex.Message);
                errors.Add(L.F("HidHide 偏好保存失败：{0}", "Failed to save HidHide setting: {0}", ex.Message));
            }
        }
        if (plan.SetAlwaysAdmin && !StoreEnv.IsPackaged && !StoreEnv.IsStoreBuild)
        {
            try { SetPermission(true); }
            catch (Exception ex)
            {
                Log.Write("保存管理员权限设置失败：" + ex.Message);
                errors.Add(L.F("管理员权限设置保存失败：{0}", "Failed to save Always Admin setting: {0}", ex.Message));
            }
        }

        bool needRestartEngine = false;
        bool canRunPrivileged = !StoreEnv.IsStoreBuild && VirtualSense.Elevated;

        if (plan.InstallUsbip)
        {
            if (!canRunPrivileged)
            {
                usbipOk = false;
                errors.Add(L.T("安装 USB/IP 驱动需要管理员权限", "Administrator privileges required for USB/IP"));
            }
            else
            {
                try
                {
                    usbipOk = await Task.Run(() =>
                    {
                        if (!VirtualSense.IsUsbipAvailable())
                            VirtualSense.InstallUsbip();
                        return VirtualSense.IsUsbipAvailable();
                    });
                    if (usbipOk) needRestartEngine = true;
                    else errors.Add(L.T("USB/IP 驱动安装后未就绪，请检查设备管理器", "USB/IP driver did not become ready after install"));
                }
                catch (Exception ex)
                {
                    usbipOk = false;
                    Log.Write("安装 USB/IP 失败：" + ex.Message);
                    errors.Add(L.F("USB/IP 安装失败：{0}", "USB/IP install failed: {0}", ex.Message));
                }
            }
        }

        if (plan.EnableOverclock)
        {
            if (!canRunPrivileged)
            {
                ocOk = false;
                errors.Add(L.T("开启 USB 1000Hz 需要管理员权限", "Administrator privileges required for USB 1000Hz"));
            }
            else
            {
                try
                {
                    await Task.Run(() => Overclock.Enable1000Hz(() => engine?.SuspendForRestart(2400)));
                }
                catch (Exception ex)
                {
                    ocOk = false;
                    Log.Write("开启 1000Hz 失败：" + ex.Message);
                    errors.Add(L.F("USB 1000Hz 开启失败：{0}", "USB 1000Hz failed: {0}", ex.Message));
                }
            }
        }

        bool applyBtDs5 = plan.EnableBtDs5 && (!plan.InstallUsbip || usbipOk) && !(plan.InitialMode.HasValue && plan.InitialModeBluetooth);
        bool applyInitialMode = plan.InitialMode is OutputMode im1 &&
            !(im1 is OutputMode.DS5 or OutputMode.DSE && plan.InstallUsbip && !usbipOk);
        if (applyBtDs5 || applyInitialMode)
        {
            if (applyBtDs5 || (applyInitialMode && plan.InitialModeBluetooth && plan.InitialMode is OutputMode.DS5 or OutputMode.DSE))
                btDisconnectGraceUntilMs = Environment.TickCount64 + 4000;
            if (applyBtDs5) Mode(OutputMode.DS5, bluetoothOverride: true);
            if (applyInitialMode && plan.InitialMode is OutputMode chosen)
                Mode(chosen, bluetoothOverride: plan.InitialModeBluetooth);
            Save();
            if (dirty) errors.Add(saveError != "" ? saveError : L.T("保存输出模式失败", "Failed to save output mode"));
            needRestartEngine = true;
        }
        if (plan.MarkOobeDone && usbipOk && ocOk && errors.Count == 0 && General.OnboardingVersion < GeneralOptions.CurrentOnboardingVersion)
        {
            try { SaveGeneral(General with { OnboardingVersion = GeneralOptions.CurrentOnboardingVersion }); }
            catch (Exception ex)
            {
                Log.Write("保存引导状态失败：" + ex.Message);
                errors.Add(L.F("引导状态保存失败：{0}", "Failed to save onboarding state: {0}", ex.Message));
            }
        }

        if (needRestartEngine && engine != null) engine.Restart = true;
        string? errMsg = errors.Count > 0 ? string.Join("；", errors) : null;
        bool allOk = usbipOk && ocOk && errors.Count == 0;
        if (!allOk)
        {
            NotifyHud(L.T("部分配置未完成", "Setup Incomplete"),
                errMsg ?? L.T("请打开设置 → 驱动检查状态或重试", "Check Settings → Drivers and retry"),
                3600);
        }
        else if (plan.ShowBtReadyHud)
        {
            NotifyHud(L.T("蓝牙全功能已启用", "Wireless Full Mode Enabled"),
                L.T("已配置无线高清触觉、自适应扳机与音频", "Configured wireless HD haptics, adaptive triggers & audio"),
                2600, OutputMode.DS5);
        }
        return new SetupPlanOutcome(usbipOk, ocOk, errMsg);
    }

    volatile bool takeoverReserved;
    bool takeoverOwnsBusy;
    long takeoverReservationId;
    long pendingTakeoverCancelId;

    void CancelAdminTakeoverReservation(long resId)
    {
        if (quitting) return;
        if (takeoverReserved && Interlocked.Read(ref takeoverReservationId) == resId)
        {
            takeoverReserved = false;
            if (takeoverOwnsBusy)
            {
                takeoverOwnsBusy = false;
                Busy = false;
            }
            if (quickView != null) quickView.IsEnabled = true;
            if (companion != null) companion.IsEnabled = true;
        }
    }

    void ReleaseModalBusyWithTakeoverHandoff()
    {
        // If an admin takeover reservation is active while this modal finishes, transfer Busy ownership
        // to the reservation so CancelAdminTakeoverReservation will cleanly release Busy if takeover aborts.
        if (takeoverReserved) takeoverOwnsBusy = true;
        else Busy = false;
    }

    // One-click implicit Bluetooth Full Mode entry:
    // - Ready (USB/IP + Admin) -> instant switch to BT DS5 (0 popups)
    // - GitHub edition missing prereqs -> single implicit UAC handoff (0 custom confirm dialogs)
    // - Microsoft Store edition -> Store-compliant live 2-step checklist dialog
    Task<TakeoverDecision> EvaluateAdminTakeoverAsync()
    {
        if (quitting) return Task.FromResult(new TakeoverDecision(true, Paused));
        var tcs = new TaskCompletionSource<TakeoverDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool enqueued = quickWindow.DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                if (quitting)
                {
                    tcs.TrySetResult(new TakeoverDecision(true, Paused));
                    return;
                }
                if (takeoverReserved || reclaimInProgress)
                {
                    tcs.TrySetResult(new TakeoverDecision(false, Paused));
                    return;
                }
                // Never interrupt unrelated modal work (overclocking, updater, driver setup, dialogs other than our Store admin guide).
                if (Busy && activeStoreGuideDialog == null)
                {
                    tcs.TrySetResult(new TakeoverDecision(false, Paused));
                    return;
                }
                // Persist pending draft & config BEFORE acknowledging takeover; refuse takeover on validation/save failure so work is never lost.
                if (Draft.IsDirty && !SaveDraft())
                {
                    tcs.TrySetResult(new TakeoverDecision(false, Paused));
                    return;
                }
                if (dirty) Save();
                if (dirty)
                {
                    tcs.TrySetResult(new TakeoverDecision(false, Paused));
                    return;
                }
                if (activeStoreGuideDialog != null)
                {
                    try { activeStoreGuideDialog.Hide(); } catch { }
                    activeStoreGuideDialog = null;
                }
                // Freeze UI controls & candidate commits across the ACK -> Quit window;
                // if the client disconnects or times out before ACK, OnAborted (plus Tick fallback) unfreezes cleanly.
                CancelModeCandidate();
                long resId = Interlocked.Increment(ref takeoverReservationId);
                takeoverReserved = true;
                takeoverOwnsBusy = !Busy;
                if (takeoverOwnsBusy) Busy = true;
                if (quickView != null) quickView.IsEnabled = false;
                if (companion != null) companion.IsEnabled = false;
                tcs.TrySetResult(new TakeoverDecision(true, Paused, OnAborted: () =>
                {
                    Interlocked.Exchange(ref pendingTakeoverCancelId, resId);
                    TryEnqueueUi(quickWindow.DispatcherQueue, () =>
                    {
                        long cid = Interlocked.Exchange(ref pendingTakeoverCancelId, 0);
                        if (cid != 0) CancelAdminTakeoverReservation(cid);
                    }, "CancelTakeover");
                }));
            }
            catch
            {
                tcs.TrySetResult(new TakeoverDecision(false, Paused));
            }
        });
        if (!enqueued) tcs.TrySetResult(new TakeoverDecision(false, Paused));
        return tcs.Task;
    }

    internal async Task OpenStoreDs5PrereqDialogAsync(OutputMode targetMode, bool bluetooth, XamlRoot? xamlRoot = null, ElementTheme theme = ElementTheme.Default)
    {
        if (Busy || quitting || Testing) return;
        CancelModeCandidate();
        var root = xamlRoot ?? quickView?.XamlRoot;
        if (root == null)
        {
            OpenCompanion(CompanionRoute.SettingsDrivers, toggleIfSame: false);
            return;
        }
        Busy = true;
        try
        {
            string title = bluetooth
                ? L.F("{0} · 蓝牙全功能模式", "{0} · Wireless Full Mode", ProtocolTheme.OutputFullName(targetMode))
                : L.F("{0} · 虚拟复合模式", "{0} · Virtual Composite Mode", ProtocolTheme.OutputFullName(targetMode));
            await ShowStoreUsbipDialogAsync(root, theme, title, switchMode: targetMode, bluetoothOverride: bluetooth);
        }
        finally
        {
            ReleaseModalBusyWithTakeoverHandoff();
        }
    }

    internal async Task EnableBluetoothFullModeAsync(XamlRoot? xamlRoot = null, ElementTheme theme = ElementTheme.Default)
    {
        if (Busy || quitting) return;
        CancelModeCandidate();
        if (Testing)
        {
            var prevTest = ModeOf(Edited);
            Mode(OutputMode.DS5, bluetoothOverride: true);
            quickView?.AnimateExternalModeChange(prevTest, OutputMode.DS5, 1);
            return;
        }

        Busy = true;
        try
        {
            bool usbip = await Task.Run(VirtualSense.IsUsbipAvailable);
            bool elevated = VirtualSense.Elevated;
            if (usbip && elevated)
            {
                var prevMode = ModeOf(Edited);
                btDisconnectGraceUntilMs = Environment.TickCount64 + 4000;
                Mode(OutputMode.DS5, bluetoothOverride: true);
                quickView?.AnimateExternalModeChange(prevMode, OutputMode.DS5, 1);
                NotifyHud(L.T("蓝牙全功能已启用", "Wireless Full Mode Enabled"),
                    L.T("已配置无线高清触觉、自适应扳机与音频", "Configured wireless HD haptics, adaptive triggers & audio"),
                    2200, OutputMode.DS5);
                return;
            }

            if (StoreEnv.IsStoreBuild)
            {
                var root = xamlRoot ?? quickView?.XamlRoot;
                if (root == null)
                {
                    Busy = false;
                    OpenCompanion(CompanionRoute.SettingsDrivers, toggleIfSame: false);
                    return;
                }
                await ShowStoreUsbipDialogAsync(root, theme, L.T("蓝牙全功能模式", "Wireless Full Mode"), switchMode: OutputMode.DS5, bluetoothOverride: true);
                return;
            }

            var plan = new ElevationSetupPlan(
                InstallUsbip: !usbip,
                EnableBtDs5: true,
                SetAlwaysAdmin: AlwaysAdmin != false,
                ShowBtReadyHud: true,
                ProfileIndex: index);

            if (!elevated)
            {
                await RequestAdminAsync(tray: false, settings: false, setupPlan: plan);
                return;
            }

            var prev = ModeOf(Edited);
            var outcome = await ApplySetupPlanInPlaceAsync(plan);
            if (outcome.UsbipOk)
                quickView?.AnimateExternalModeChange(prev, OutputMode.DS5, 1);
        }
        finally
        {
            ReleaseModalBusyWithTakeoverHandoff();
        }
    }

    internal async Task EnableWiredFullModeAsync(XamlRoot? xamlRoot = null, ElementTheme theme = ElementTheme.Default)
    {
        if (Busy || quitting) return;
        CancelModeCandidate();
        if (Testing)
        {
            var prevTest = ModeOf(Edited);
            Mode(OutputMode.DS5, bluetoothOverride: false);
            quickView?.AnimateExternalModeChange(prevTest, OutputMode.DS5, 1);
            return;
        }

        Busy = true;
        try
        {
            bool usbip = await Task.Run(VirtualSense.IsUsbipAvailable);
            bool elevated = VirtualSense.Elevated;
            if (usbip && elevated)
            {
                var prevMode = ModeOf(Edited);
                Mode(OutputMode.DS5, bluetoothOverride: false);
                quickView?.AnimateExternalModeChange(prevMode, OutputMode.DS5, 1);
                NotifyHud(L.T("全功能模式已启用", "Full Mode Enabled"),
                    L.T("已切至虚拟 DS5：完整映射、体感与 4ch 声学触觉", "Switched to Virtual DS5: full remaps, gyro & 4ch haptics"),
                    2200, OutputMode.DS5);
                return;
            }

            if (StoreEnv.IsStoreBuild)
            {
                var root = xamlRoot ?? quickView?.XamlRoot;
                if (root == null)
                {
                    Busy = false;
                    OpenCompanion(CompanionRoute.SettingsDrivers, toggleIfSame: false);
                    return;
                }
                await ShowStoreUsbipDialogAsync(root, theme, L.T("全功能模式（虚拟 DS5）", "Full Mode (Virtual DS5)"), switchMode: OutputMode.DS5, bluetoothOverride: false);
                return;
            }

            var plan = new ElevationSetupPlan(
                InstallUsbip: !usbip,
                EnableBtDs5: false,
                SetAlwaysAdmin: AlwaysAdmin != false,
                ShowBtReadyHud: false,
                ProfileIndex: index,
                InitialMode: OutputMode.DS5,
                InitialModeBluetooth: false);

            if (!elevated)
            {
                await RequestAdminAsync(tray: false, settings: false, setupPlan: plan);
                return;
            }

            var prev = ModeOf(Edited);
            var outcome = await ApplySetupPlanInPlaceAsync(plan);
            if (outcome.UsbipOk)
                quickView?.AnimateExternalModeChange(prev, OutputMode.DS5, 1);
            if (outcome.AllOk)
            {
                NotifyHud(L.T("全功能模式已启用", "Full Mode Enabled"),
                    L.T("已切至虚拟 DS5：完整映射、体感与 4ch 声学触觉", "Switched to Virtual DS5: full remaps, gyro & 4ch haptics"),
                    2200, OutputMode.DS5);
            }
        }
        finally
        {
            ReleaseModalBusyWithTakeoverHandoff();
        }
    }

    readonly SemaphoreSlim gipTestGate = new(1, 1);
    readonly object wgiInitGate = new();
    CancellationTokenSource? gipTestCts;
    Task? activeWgiWorkerTask;
    static bool wgiGamepadWatcherInit;

    internal void CancelXboxImpulseDebugTest()
    {
        var old = Volatile.Read(ref gipTestCts);
        if (old != null)
        {
            try { old.Cancel(); } catch { }
        }
        engine?.TestImpulseTriggers(0, 0, 0);
    }

    internal async Task RunXboxImpulseDebugTestAsync(bool left, bool right, int draftStrengthPct, bool draftCustomTriggersMasking, Guid editedProfileKey, string editedProfileTitle, Action<string> onStatus)
    {
        if (quitting || Testing) return;
        string sideLabel = (left, right) switch
        {
            (true, false) => L.T("左扳机 L2", "Left Trigger (L2)"),
            (false, true) => L.T("右扳机 R2", "Right Trigger (R2)"),
            _ => L.T("左右双扳机", "Both Triggers (L2 + R2)")
        };

        var snap = CurrentStatusSnapshot;
        if (!snap.Connected)
        {
            onStatus(L.T("⚠ 请先连接 DualSense / Edge 手柄后再测试", "⚠ Connect a DualSense / Edge controller first"));
            return;
        }
        if (Paused)
        {
            onStatus(L.T("⚠ 引擎当前已暂停，请先在主面板恢复连接", "⚠ Engine is paused; resume on the main flyout first"));
            return;
        }
        if (!snap.Xbox)
        {
            onStatus(L.F("⚠ 当前实际输出为「{0}」模式而非 Xbox，请先切到 Xbox 模式再测试", "⚠ Live output is “{0}”, not Xbox; switch to Xbox mode first", ProtocolTheme.OutputFullName(snap.Mode)));
            return;
        }
        if (snap.ActiveProfileKey != Guid.Empty && snap.ActiveProfileKey != editedProfileKey)
        {
            onStatus(L.F("⚠ 当前生效方案为「{0}」（正在编辑「{1}」），请切到生效方案测试", "⚠ Active profile is “{0}” (editing “{1}”); switch to active profile to test", snap.Name, editedProfileTitle));
            return;
        }
        if (draftStrengthPct <= 0)
        {
            onStatus(L.T("⚠ 扳机震动强度为 0%，请先调高上方滑条", "⚠ Impulse strength is 0%; raise the slider above"));
            return;
        }
        if (XboxOneGip.BuildImpulseTriggerPair(left ? 85 : 0, right ? 85 : 0, draftStrengthPct) == null)
        {
            onStatus(L.F("⚠ 当前强度（{0}%）低于脉冲起振阈值（需 ≥ 4%），请调高上方滑条", "⚠ Strength ({0}%) is below pulse threshold (needs ≥ 4%); raise the slider", draftStrengthPct));
            return;
        }

        using var myCts = new CancellationTokenSource();
        var prevCts = Interlocked.Exchange(ref gipTestCts, myCts);
        if (prevCts != null)
        {
            try { prevCts.Cancel(); } catch { }
        }
        var ct = myCts.Token;

        await gipTestGate.WaitAsync();
        try
        {
            if (ct.IsCancellationRequested || quitting) return;
            var eng = engine;
            if (eng == null) return;

            // Always clear any lingering engine-only local preview from a prior test before starting a replacement test.
            eng.TestImpulseTriggers(0, 0, 0);

            long capturedXboxGen = eng.ActiveXboxSessionGeneration;
            bool StillValidOwner() => !ct.IsCancellationRequested && !quitting && !Paused
                && companion?.Route == CompanionRoute.Feel
                && Coordinator.IsCompanionVisible
                && CurrentStatusSnapshot.Xbox
                && Edited.RuntimeKey == editedProfileKey
                && (CurrentStatusSnapshot.ActiveProfileKey == Guid.Empty || CurrentStatusSnapshot.ActiveProfileKey == editedProfileKey)
                && capturedXboxGen != 0
                && eng.ActiveXboxSessionGeneration == capturedXboxGen;

            if (!StillValidOwner()) return;

            var liveSnap = CurrentStatusSnapshot;
            bool liveCustomMasking = liveSnap.ActiveHasCustomResistance;
            bool anyMasking = draftCustomTriggersMasking || liveCustomMasking;
            string maskSuffix = anyMasking
                ? L.T("（注意：下方自定义阻尼生效时会覆盖游戏内 GIP 震动）", " (Note: custom trigger resistance below overrides in-game GIP)")
                : "";
            bool liveStrengthAboveThreshold = XboxOneGip.BuildImpulseTriggerPair(left ? 85 : 0, right ? 85 : 0, liveSnap.ActiveImpulseStrength) != null;

            // Path A: Live XboxOneGip is mounted and active effective profile allows impulse output —
            // positively verify virtual Xbox One S identity (no pre-existing XInput pad, GIP handshake observed,
            // sole XInput + WGI pad with zero enumeration errors & matching VID/PID) before writing WGI Vibration.
            if (liveSnap.XboxOneGipActive && liveStrengthAboveThreshold && !liveCustomMasking)
            {
                var telInitial = eng.GetXboxOneGipTelemetry();
                if (telInitial.Generation != 0 && telInitial.VendorId != 0)
                {
                    onStatus(L.F("正在向虚拟 Xbox One 发送真实 GIP 0x09（{0}）…", "Sending real Windows GIP 0x09 ({0})…", sideLabel));

                    var worker = Task.Run(async () =>
                    {
                        Windows.Gaming.Input.Gamepad? startedPad = null;
                        var telAtSend = telInitial;
                        try
                        {
                            // Positive identity guard #1: if any other Xbox pad existed before mount, refuse WGI to avoid vibrating physical pads.
                            if (telInitial.PreExistingXInputCount > 0)
                                return ("ambiguous", telAtSend, telAtSend, "");

                            lock (wgiInitGate)
                            {
                                if (!wgiGamepadWatcherInit)
                                {
                                    Windows.Gaming.Input.Gamepad.GamepadAdded += (_, _) => { };
                                    wgiGamepadWatcherInit = true;
                                }
                            }

                            Windows.Gaming.Input.Gamepad? uniquePad = null;
                            string failReason = "none";
                            for (int waitMs = 0; waitMs <= 420 && !ct.IsCancellationRequested; waitMs += 35)
                            {
                                var curTel = eng.GetXboxOneGipTelemetry();
                                if (curTel.Generation != telInitial.Generation)
                                    return ("replaced", curTel, curTel, "");

                                int xinputCount = Native.Count();
                                if (xinputCount > 1)
                                    return ("ambiguous", curTel, curTel, "");

                                var live = Windows.Gaming.Input.Gamepad.Gamepads;
                                if (live.Count > 1)
                                    return ("ambiguous", curTel, curTel, "");

                                if (curTel.HandshakeObserved && xinputCount == 1 && live.Count == 1)
                                {
                                    var gp = live[0];
                                    try
                                    {
                                        var raw = Windows.Gaming.Input.RawGameController.FromGameController(gp);
                                        if (raw != null && raw.HardwareVendorId == curTel.VendorId && raw.HardwareProductId == curTel.ProductId)
                                        {
                                            uniquePad = gp;
                                            break;
                                        }
                                        failReason = "mismatch";
                                    }
                                    catch (Exception ex)
                                    {
                                        Log.Write("Xbox One WGI 识别手柄异常：" + ex.Message);
                                        return ("enum_error", curTel, curTel, ex.Message);
                                    }
                                }
                                await Task.Delay(35, ct);
                            }

                            if (ct.IsCancellationRequested)
                                return ("cancelled", telAtSend, eng.GetXboxOneGipTelemetry(), "");
                            if (uniquePad == null)
                                return (failReason, telAtSend, eng.GetXboxOneGipTelemetry(), "");

                            // Re-verify single-device invariants & refresh telemetry baseline IMMEDIATELY BEFORE Vibration write (P2-5).
                            telAtSend = eng.GetXboxOneGipTelemetry();
                            if (telAtSend.Generation != telInitial.Generation)
                                return ("replaced", telAtSend, telAtSend, "");
                            if (!telAtSend.HandshakeObserved || telAtSend.PreExistingXInputCount > 0 || Native.Count() != 1 || Windows.Gaming.Input.Gamepad.Gamepads.Count != 1)
                                return ("ambiguous", telAtSend, telAtSend, "");

                            var vib = new Windows.Gaming.Input.GamepadVibration
                            {
                                LeftTrigger = left ? 0.85 : 0.0,
                                RightTrigger = right ? 0.85 : 0.0,
                                LeftMotor = 0.0,
                                RightMotor = 0.0
                            };
                            if (ct.IsCancellationRequested)
                                return ("cancelled", telAtSend, eng.GetXboxOneGipTelemetry(), "");

                            uniquePad.Vibration = vib;
                            startedPad = uniquePad;

                            await Task.Delay(250, ct);
                            var telMid = eng.GetXboxOneGipTelemetry();
                            if (telMid.Generation != telAtSend.Generation)
                                return ("replaced", telAtSend, telMid, "");
                            bool midMatched = (!left || telMid.LeftPackets > telAtSend.LeftPackets)
                                && (!right || telMid.RightPackets > telAtSend.RightPackets);
                            if (midMatched)
                            {
                                long midL = telMid.LeftPackets - telAtSend.LeftPackets;
                                long midR = telMid.RightPackets - telAtSend.RightPackets;
                                TryEnqueueUi(quickWindow?.DispatcherQueue, () =>
                                {
                                    if (!ct.IsCancellationRequested && StillValidOwner())
                                        onStatus(L.F("✓ 已观察到真实 GIP 0x09 脉冲包（L:{0} / R:{1} · {2}）", "✓ Observed real GIP 0x09 trigger packets (L:{0} / R:{1} · {2})", midL, midR, sideLabel));
                                }, "XboxImpulseDebug");
                                await Task.Delay(650, ct);
                            }
                            return ("ok", telAtSend, eng.GetXboxOneGipTelemetry(), "");
                        }
                        catch (OperationCanceledException)
                        {
                            return ("cancelled", telAtSend, eng.GetXboxOneGipTelemetry(), "");
                        }
                        catch (Exception ex)
                        {
                            Log.Write("Xbox One GIP WGI 调试发送异常：" + ex.Message);
                            return ("error", telAtSend, eng.GetXboxOneGipTelemetry(), ex.Message);
                        }
                        finally
                        {
                            if (startedPad != null)
                            {
                                try { startedPad.Vibration = new Windows.Gaming.Input.GamepadVibration(); }
                                catch (Exception ex) { Log.Write("Xbox One GIP WGI 停止震动失败：" + ex.Message); }
                            }
                        }
                    });
                    Volatile.Write(ref activeWgiWorkerTask, worker);
                    var (outcome, telBaseline, telAfter, errMsg) = await worker;
                    _ = Interlocked.CompareExchange(ref activeWgiWorkerTask, null, worker);

                    if (!StillValidOwner() || outcome == "cancelled") return;
                    if (outcome == "replaced" || telAfter.Generation != telBaseline.Generation)
                    {
                        onStatus(L.T("⚠ 测试期间虚拟手柄已切换或重建，已自动中止本次测试", "⚠ Virtual controller was replaced during test; aborted safely"));
                        return;
                    }

                    if (outcome == "ok")
                    {
                        long dL = telAfter.LeftPackets - telBaseline.LeftPackets;
                        long dR = telAfter.RightPackets - telBaseline.RightPackets;
                        bool sideVerified = (!left || dL > 0) && (!right || dR > 0);
                        if (sideVerified)
                        {
                            string strengthNote = draftStrengthPct != liveSnap.ActiveImpulseStrength
                                ? L.F(" · 实链按当前生效强度 {0}% 输出", " · live chain uses active {0}%", liveSnap.ActiveImpulseStrength)
                                : "";
                            onStatus(L.F("✓ 真实 GIP 0x09 脉冲包已收到（L:{0} / R:{1} · {2}{3}）", "✓ Real GIP 0x09 packets observed (L:{0} / R:{1} · {2}{3})", dL, dR, sideLabel, strengthNote));
                            return;
                        }
                    }

                    // Fallback to direct DualSense trigger pulse while transparently explaining why real WGI was skipped/unverified.
                    if (!StillValidOwner()) return;
                    bool previewOk = eng.TestImpulseTriggers(left ? 85 : 0, right ? 85 : 0, 750, draftStrengthPct, expectedOwnerGen: capturedXboxGen);
                    if (!previewOk)
                    {
                        onStatus(L.T("⚠ 当前未处于活动 Xbox 会话，无法触发扳机预览", "⚠ No active Xbox session for trigger preview"));
                        return;
                    }
                    if (outcome is "error" or "enum_error")
                        onStatus(L.F("⚠ WGI 访问异常（{0}），已回退本地 {1} 预览", "⚠ WGI access error ({0}); fell back to local {1} preview", errMsg, sideLabel));
                    else if (outcome == "ambiguous")
                        onStatus(L.F("⚠ 检测到其他 Xbox 手柄或身份不唯一，为避免误震已改用本地 {0} 预览", "⚠ Multiple Xbox pads or ambiguous WGI identity; using local {0} preview safely", sideLabel));
                    else if (outcome is "none" or "mismatch")
                        onStatus(L.F("⚠ 尚未在 WGI 中确认唯一虚拟 Xbox One（已回退本地 {0} 预览；请稍候或检查设备管理器）", "⚠ Virtual Xbox One not uniquely confirmed in WGI yet (local {0} preview; wait or check Device Manager)", sideLabel));
                    else
                        onStatus(L.F("⚠ 未收到对应侧 GIP 0x09 回包（已回退本地 {0} 预览；请确认窗口在前台）", "⚠ No matching GIP 0x09 packet observed (local {0} preview; keep window focused)", sideLabel));
                    return;
                }
            }

            // Path B: GIP not yet active/saved (or live custom resistance / sub-threshold active strength masks it) — run local hardware pulse preview
            if (!StillValidOwner()) return;
            if (!eng.TestImpulseTriggers(left ? 85 : 0, right ? 85 : 0, 750, draftStrengthPct, expectedOwnerGen: capturedXboxGen))
            {
                onStatus(L.T("⚠ 当前未处于活动 Xbox 会话，无法触发扳机预览", "⚠ No active Xbox session for trigger preview"));
                return;
            }
            if (liveSnap.XboxOneGipActive && liveCustomMasking)
            {
                onStatus(L.F("本地 {0} 预览中（请关闭下方自定义阻尼并保存，再测真实 GIP 0x09 链路）", "Local {0} preview (disable custom trigger resistance & Save to test real GIP 0x09)", sideLabel));
            }
            else if (liveSnap.XboxOneGipActive && !liveStrengthAboveThreshold)
            {
                onStatus(L.F("本地 {0} 预览中（点击下方「保存」应用强度后可测真实 GIP 0x09 链路）", "Local {0} preview (click Save to apply strength for real GIP 0x09 test)", sideLabel));
            }
            else if (VirtualSense.Elevated && VirtualSense.IsUsbipAvailable())
            {
                onStatus(L.F("本地 {0} 手感预览中（点击下方「保存」启用 GIP 后可测真实 0x09 链路）{1}", "Local {0} feel preview (click Save below to test real GIP 0x09 chain){1}", sideLabel, maskSuffix));
            }
            else
            {
                onStatus(L.F("本地 {0} 手感预览中（需先完成「配置环境」并保存后才可测真实 GIP 链路）{1}", "Local {0} feel preview (complete Setup Env & Save to test real GIP chain){1}", sideLabel, maskSuffix));
            }
        }
        finally
        {
            Interlocked.CompareExchange(ref gipTestCts, null, myCts);
            gipTestGate.Release();
        }
    }

    internal async Task EnableXboxImpulseModeAsync(XamlRoot? xamlRoot = null, ElementTheme theme = ElementTheme.Default)
    {
        if (Busy || quitting || Testing) return;
        Busy = true;
        try
        {
            bool usbip = await Task.Run(VirtualSense.IsUsbipAvailable);
            bool elevated = VirtualSense.Elevated;
            if (usbip && elevated)
            {
                if (Edited.XboxImpulseTriggers)
                {
                    if (engine != null) engine.Restart = true;
                    NotifyHud(L.T("Xbox One 扳机震动已就绪", "Xbox One Impulse Triggers Ready"),
                        L.T("已启用原生 Xbox One GIP 协议", "Native Xbox One GIP protocol active"), 2000, OutputMode.XInput);
                }
                else
                {
                    NotifyHud(L.T("Xbox One GIP 环境已就绪", "Xbox One GIP Environment Ready"),
                        L.T("请打开开关并点击「保存」以启用扳机震动", "Turn on the toggle and click Save to enable impulse triggers"), 2400, OutputMode.XInput);
                }
                return;
            }

            if (StoreEnv.IsStoreBuild)
            {
                var root = xamlRoot ?? quickView?.XamlRoot;
                if (root == null)
                {
                    ReleaseModalBusyWithTakeoverHandoff();
                    OpenCompanion(CompanionRoute.SettingsDrivers, toggleIfSame: false);
                    return;
                }
                await ShowStoreUsbipDialogAsync(root, theme, L.T("Xbox One 扳机震动（实验性 GIP）", "Xbox One Impulse Triggers (Experimental GIP)"), switchMode: null, bluetoothOverride: null);
                return;
            }

            var plan = new ElevationSetupPlan(
                InstallUsbip: !usbip,
                SetAlwaysAdmin: AlwaysAdmin != false,
                ProfileIndex: index);

            if (!elevated)
            {
                await RequestAdminAsync(tray: false, settings: false, setupPlan: plan);
                return;
            }

            await ApplySetupPlanInPlaceAsync(plan);
        }
        finally
        {
            ReleaseModalBusyWithTakeoverHandoff();
        }
    }

    async Task ShowStoreUsbipDialogAsync(XamlRoot xamlRoot, ElementTheme theme, string dialogTitle, OutputMode? switchMode, bool? bluetoothOverride)
    {
        var usbipState = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        var usbipBtn = new Button
        {
            Content = "USB/IP ↗",
            Height = 26,
            Padding = new Thickness(9, 0, 9, 0),
            CornerRadius = new CornerRadius(4),
            FontSize = 11.5
        };
        usbipBtn.Click += (_, _) => StoreEnv.OpenUrl(StoreEnv.UsbipDriverUrl);

        var row1 = new Grid { ColumnSpacing = 8 };
        row1.ColumnDefinitions.Add(new ColumnDefinition());
        row1.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row1.Children.Add(new StackPanel
        {
            Spacing = 2,
            Children =
            {
                new TextBlock { Text = L.T("1. 安装微软签名 USB/IP 驱动", "1. Install signed USB/IP driver"), FontSize = 12.5, FontWeight = FontWeights.SemiBold },
                usbipState
            }
        });
        Grid.SetColumn(usbipBtn, 1);
        row1.Children.Add(usbipBtn);

        bool elevated = VirtualSense.Elevated;
        var row2 = new StackPanel
        {
            Spacing = 2,
            Children =
            {
                new TextBlock { Text = L.T("2. 以管理员身份启动 DualFusion", "2. Launch DualFusion as Administrator"), FontSize = 12.5, FontWeight = FontWeights.SemiBold },
                new TextBlock
                {
                    Text = elevated
                        ? L.T("✓ 当前已是管理员权限", "✓ Running as Administrator")
                        : L.T("在开始菜单右键 DualFusion →「以管理员身份运行」可尝试自动接管当前实例；若仍保持标准权限，请先点下方「退出 DualFusion」再重新启动。", "Right-click DualFusion in Start → Run as administrator to take over automatically; if standard mode stays open, click Exit DualFusion below first."),
                    FontSize = 12,
                    Opacity = 0.78,
                    TextWrapping = TextWrapping.Wrap
                }
            }
        };

        var row3Btn = new Button
        {
            Content = L.T("GitHub 独立版 ↗", "GitHub Edition ↗"),
            Height = 26,
            Padding = new Thickness(9, 0, 9, 0),
            CornerRadius = new CornerRadius(4),
            FontSize = 11.5
        };
        row3Btn.Click += (_, _) => StoreEnv.OpenUrl(StoreEnv.GitHubReleasesUrl);
        var row3 = new Grid { ColumnSpacing = 8 };
        row3.ColumnDefinitions.Add(new ColumnDefinition());
        row3.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row3.Children.Add(new TextBlock
        {
            Text = L.T("需要内置驱动一键部署与免弹窗自启？可前往开源发布页获取独立版。", "Prefer 1-click driver setup & UAC-free autostart? Get the open-source standalone edition on GitHub."),
            FontSize = 11.5,
            Opacity = 0.72,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetColumn(row3Btn, 1);
        row3.Children.Add(row3Btn);

        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            RequestedTheme = theme,
            Title = dialogTitle,
            Content = new StackPanel { Spacing = 12, Children = { row1, row2, row3 } },
            PrimaryButtonText = L.T("立即启用", "Enable Now"),
            SecondaryButtonText = elevated ? "" : L.T("退出 DualFusion", "Exit DualFusion"),
            CloseButtonText = L.T("稍后", "Later"),
            DefaultButton = elevated ? ContentDialogButton.Primary : ContentDialogButton.Close,
            IsPrimaryButtonEnabled = false
        };

        bool dialogClosed = false;
        bool probeInFlight = false;
        void ApplyLive(bool usbipOk)
        {
            if (dialogClosed) return;
            usbipState.Text = usbipOk
                ? L.T("✓ 已检测到 USB/IP 驱动", "✓ USB/IP driver detected")
                : L.T("下载发布页中的 usbip-win2 .msi 安装包运行（装完自动变绿）", "Download & run usbip-win2 .msi installer (auto-detects)");
            usbipBtn.Visibility = usbipOk ? Visibility.Collapsed : Visibility.Visible;
            dialog.IsPrimaryButtonEnabled = usbipOk && elevated;
        }

        ApplyLive(await Task.Run(VirtualSense.IsUsbipAvailable));

        var liveTimer = quickWindow.DispatcherQueue.CreateTimer();
        liveTimer.Interval = TimeSpan.FromMilliseconds(1000);
        liveTimer.Tick += (_, _) =>
        {
            if (dialogClosed || probeInFlight) return;
            probeInFlight = true;
            _ = Task.Run(VirtualSense.IsUsbipAvailable).ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully && !dialogClosed)
                    TryEnqueueUi(quickWindow.DispatcherQueue, () => { probeInFlight = false; ApplyLive(t.Result); }, "StoreBtChecklist");
                else
                    TryEnqueueUi(quickWindow.DispatcherQueue, () => { probeInFlight = false; }, "StoreBtChecklistDone");
            });
        };
        liveTimer.Start();
        ContentDialogResult res;
        activeStoreGuideDialog = dialog;
        try
        {
            res = await dialog.ShowAsync();
        }
        finally
        {
            if (ReferenceEquals(activeStoreGuideDialog, dialog)) activeStoreGuideDialog = null;
            dialogClosed = true;
            liveTimer.Stop();
        }
        if (res == ContentDialogResult.Primary)
        {
            if (switchMode is OutputMode target) Mode(target, bluetoothOverride: bluetoothOverride);
            else if (engine != null) engine.Restart = true;
        }
        else if (res == ContentDialogResult.Secondary && !elevated)
        {
            if (Draft.IsDirty && !SaveDraft())
            {
                await ShowMessageAsync(xamlRoot, theme, "DualFusion", saveError != "" ? saveError : L.T("请先修正并保存当前方案后再退出。", "Fix and save current profile edits before exiting."));
                return;
            }
            if (dirty) Save();
            if (dirty)
            {
                await ShowMessageAsync(xamlRoot, theme, "DualFusion", saveError != "" ? saveError : L.T("配置保存失败，已取消退出。", "Failed to save settings; exit canceled."));
                return;
            }
            Quit();
        }
    }

    internal void OpenTelemetryLinkTab()
    {
        OpenCompanion(CompanionRoute.Telemetry, toggleIfSame: false);
        companion?.SelectTelemetryTab(1);
    }

    internal void OpenCompanion(CompanionRoute route, bool toggleIfSame = true, CompanionRoute? returnTo = null)
    {
        if (Busy) return;
        EnsureFastTimer();
        nextInfo = 0;
        Coordinator.OpenRoute(route, toggleIfSame, returnTo);
        if (Coordinator.IsCompanionVisible && companion != null && companionWindow != null)
        {
            companion.PrepareEditor();
            OfferPermission(companion, companionWindow);
            NotifyUiWindowOpenedForHealthProbe();
        }
    }

    internal enum HideQuickOutcome
    {
        HideToTray,
        MinimizeToTaskbar
    }

    internal static HideQuickOutcome ResolveHideQuickOutcome(bool hasTray, Func<bool> tryRestoreTray) =>
        hasTray || tryRestoreTray() ? HideQuickOutcome.HideToTray : HideQuickOutcome.MinimizeToTaskbar;

    internal enum TrayAvailabilityAction
    {
        SyncChromeOnly,
        HideMinimizedAndSyncChrome,
        DeferWhileMinimizedBusy
    }

    internal static TrayAvailabilityAction ResolveTrayAvailabilityAction(bool liveHasTray, bool isPrimaryMinimized, bool isBusy)
    {
        if (!liveHasTray || !isPrimaryMinimized) return TrayAvailabilityAction.SyncChromeOnly;
        return isBusy
            ? TrayAvailabilityAction.DeferWhileMinimizedBusy
            : TrayAvailabilityAction.HideMinimizedAndSyncChrome;
    }

    internal static bool ShouldHideMinimizedOnTrayRecovered(bool liveHasTray, bool isPrimaryMinimized, bool isBusy) =>
        ResolveTrayAvailabilityAction(liveHasTray, isPrimaryMinimized, isBusy) == TrayAvailabilityAction.HideMinimizedAndSyncChrome;

    void SyncQuickWindowTrayChrome(bool hasTray)
    {
        if (quitting || quickWindow == null) return;
        try { quickWindow.AppWindow.IsShownInSwitchers = !hasTray; } catch { }
        try
        {
            if (quickWindow.AppWindow.Presenter is OverlappedPresenter op)
                op.IsMinimizable = !hasTray;
        }
        catch { }
    }

    void OnTrayAvailabilityChanged()
    {
        if (quitting || shell == null || shell.IsDisposed) return;
        // Always reconcile against live shell.HasTray rather than a queued event payload so
        // an older async notification can never override a newer synchronous restore/loss transition.
        bool hasTray = shell.HasTray;
        var action = ResolveTrayAvailabilityAction(hasTray, Coordinator?.IsPrimaryMinimized == true, Busy);
        if (action == TrayAvailabilityAction.DeferWhileMinimizedBusy)
        {
            // Keep taskbar entry (IsShownInSwitchers=true) while Busy blocks tray-click open,
            // and reconcile once Busy clears (or if tray is lost again before Busy clears).
            pendingTrayAvailabilityReconcile = true;
        }
        else
        {
            pendingTrayAvailabilityReconcile = false;
            if (action == TrayAvailabilityAction.HideMinimizedAndSyncChrome)
                Coordinator?.HideAll(recordDismissTime: false);
            SyncQuickWindowTrayChrome(hasTray);
        }
        if (hasTray)
        {
            var s = CurrentStatusSnapshot;
            shell.SetTrayIcon(CoreRuntime.TrayIconName(s, Paused));
            SyncTrayTooltip(s, Environment.TickCount64, forceRetry: true);
        }
    }

    internal void HideQuick()
    {
        if (quitting) return;
        if (shell != null)
        {
            var outcome = ResolveHideQuickOutcome(shell.HasTray, shell.TryRestoreTrayIcon);
            if (outcome == HideQuickOutcome.MinimizeToTaskbar)
            {
                SyncQuickWindowTrayChrome(hasTray: false);
                Coordinator.MinimizePrimary();
                return;
            }
            SyncQuickWindowTrayChrome(hasTray: true);
        }
        Coordinator.HideAll(recordDismissTime: false);
    }

    internal void Quit() => Quit(forceExitWatchdog: false);

    internal void Quit(bool forceExitWatchdog)
    {
        if (quitting) return;
        quitting = true;
        currentInstance = null;
        takeoverReserved = false;

        // Phase 1: Essential non-XAML hardware, persistence, tray, log, and mutex cleanup.
        // Preserves Engine.Dispose() stop-before-barrier-release ordering and finishes BEFORE any
        // potentially blocking XAML teardown or exit watchdog runs.
        try { shell?.TryConsumeCommittedTakeover(); } catch { }
        try { CancelXboxImpulseDebugTest(); } catch { }
        var wgiCleanup = Volatile.Read(ref activeWgiWorkerTask);
        if (wgiCleanup != null && !wgiCleanup.IsCompleted)
        {
            try { wgiCleanup.Wait(300); } catch { }
        }
        try { updateJob?.Cancel(); } catch { }
        try { updateRequest?.Dispose(); } catch { }
        updateRequest = null;
        try { SaveAppearance(); } catch { }
        if (dirty) try { SaveConfigSilent(); } catch { }
        try { gameBarMonitor?.Dispose(); } catch { }
        try { foregroundMonitor?.Dispose(); } catch { }
        try { shell?.Dispose(); } catch { }
        try { engine?.Dispose(); } catch { }
        if (!Testing && mutex != null) try { Log.Write("DualFusion 退出"); } catch { }
        try { Log.Flush(); } catch { }
        try { elevatedMutex?.Dispose(); } catch { }
        elevatedMutex = null;
        try { mutex?.Dispose(); } catch { }
        mutex = null;

        // Phase 2: Arm bounded daemon exit watchdog BEFORE potentially hanging WinUI/XAML teardown
        // so a corrupted XAML tree or RoUninitialize hang can never starve a verified --recover-ui child.
        if (forceExitWatchdog && !Testing)
        {
            var watchdog = new Thread(() =>
            {
                Thread.Sleep(2_000);
                Environment.Exit(0);
            })
            {
                IsBackground = true,
                Name = "UiRecoveryExitWatchdog"
            };
            watchdog.Start();
        }

        // Phase 3: Best-effort XAML/WinUI teardown (all individually isolated; never rethrows).
        try { DetachRenderHeartbeat(); } catch { }
        try { timer?.Stop(); } catch { }
        try { ModeCandidate.Cancel(); } catch { }
        try { hud?.Dispose(); } catch { }
        try { radial?.Dispose(); } catch { }
        try { onboarding?.HideAndClose(); } catch { }
        onboarding = null;
        try { Coordinator?.ReleaseCompanion(); } catch { }
        try { Coordinator?.Dispose(); } catch { }
        try { quickView?.Dispose(); } catch { }
        try { companion?.Dispose(); } catch { }
        try { companionWindow?.Close(); } catch { }
        try { quickWindow?.Close(); } catch { }
        try { Exit(); }
        catch
        {
            if (forceExitWatchdog && !Testing) Environment.Exit(0);
        }
    }

    internal void SetTheme(bool value, bool save = true)
    {
        dark = value;
        quickView.RequestedTheme = value ? ElementTheme.Dark : ElementTheme.Light;
        if (companion != null) companion.RequestedTheme = value ? ElementTheme.Dark : ElementTheme.Light;
        onboarding?.ApplyLook(value, Look.Glass);
        ApplyAppearance(save);
        if (save && companion?.Tab == 6) companion.BuildEditor();
        if (save && !Testing) try
        {
            Directory.CreateDirectory(Settings.Folder);
            File.WriteAllText(ThemeFile + ".tmp", value ? "dark" : "light");
            File.Move(ThemeFile + ".tmp", ThemeFile, true);
        }
        catch (Exception e) { Log.Write(e.Message); }
    }

    internal void Reload(int i)
    {
        foregroundMonitor?.SyncWatchPaths(Config);
        nextProcessSweep = 0;
        index = i;
        Select(i);
    }

    internal void RenameProfile(string name)
    {
        name = name.Trim();
        if (Edited.Name == name) return;
        if (name.Length > Profile.MaxNameLength || name.Any(char.IsControl)) throw new ArgumentException(L.T("方案名称无效", "Invalid profile name"));
        Edited.Name = name;
        RefreshViews();
        QueueSave();
    }

    internal void Select(int i)
    {
        CancelXboxImpulseDebugTest();
        if (i < 0 || i >= Config.Profiles.Count) return;
        CancelModeCandidate();
        index = i;
        Draft.Bind(Edited);
        if (PreviewingProfile) Apply(true);
        quickView?.Sync();
        companion?.Sync();
        if (companion != null && Coordinator?.IsCompanionVisible == true && companion.Route != CompanionRoute.Profiles)
            companion.BuildEditor();
    }

    internal void TogglePause(bool silent = false)
    {
        if (takeoverReserved || quitting) return;
        CancelModeCandidate();
        Paused = !Paused;
        if (engine != null) engine.IsPaused = Paused;
        Apply(true);
        RefreshViews();
        if (!silent)
        {
            var cur = active ?? Edited;
            var curMode = ModeOf(cur);
            NotifyHud(Paused ? L.T("已暂停所有方案", "Output Paused") : L.F("已恢复 · {0}", "Resumed · {0}", ProtocolTheme.OutputFullName(curMode)),
                Paused ? L.T("实体手柄已暂时释放", "Physical controller released") : cur.Title,
                modeOverride: curMode);
        }
    }

    // ---- A-Tier Smart Hover (1.0s) / Leave (0.2s) Delayed Mode Switch Coordinator ----

    internal void StepModeCandidate(OutputMode nextMode, int dir, bool fromTray) =>
        StepModeCandidateCore(nextMode, dir, fromTray, reconciledBt: null, reconciledNow: null, snapshotOverride: null);

    void StepModeCandidateCore(OutputMode nextMode, int dir, bool fromTray, bool? reconciledBt, long? reconciledNow, Status? snapshotOverride)
    {
        if (Paused) return;
        EnsureFastTimer();
        long now = reconciledNow ?? Environment.TickCount64;
        bool isBt;
        if (reconciledBt.HasValue)
        {
            isBt = reconciledBt.Value;
        }
        else
        {
            ReconcileTransportState(CurrentStatusSnapshot, now);
            isBt = lastTransportBt == true;
        }
        var targetProfile = fromTray ? (active ?? Edited) : Edited;
        var currentMode = targetProfile.ModeFor(isBt);
        string key = ModeCandidateController.KeyFor(targetProfile);
        var kind = ModeCandidate.StartOrStep(key, currentMode, nextMode, now, ModeCandidateController.HoverDelayMs, fromTray, dir);

        if (kind == CandidateStepKind.RevertedToOrigin)
        {
            if (fromTray)
                NotifyHud(L.F("已取消 · 保持 {0}", "Canceled · Keeping {0}", ProtocolTheme.OutputFullName(currentMode)), targetProfile.Title, 1200, modeOverride: currentMode);
            quickView.OnCandidateCanceled();
            return;
        }

        if (kind is CandidateStepKind.Started or CandidateStepKind.Updated)
        {
            if (fromTray)
            {
                var s = snapshotOverride ?? CurrentStatusSnapshot;
                if (General.HudEnabled)
                {
                    EnsureHud().Show(
                        $"{targetProfile.Title} → {ProtocolTheme.OutputFullName(nextMode)}",
                        L.T("1 秒后生效 · 滚回原模式可取消", "Applies in 1s · Scroll back to cancel"),
                        s.Model,
                        nextMode,
                        paused: false,
                        waiting: !s.Connected,
                        direct: s.Connected && nextMode == OutputMode.Direct,
                        durationMs: 1300);
                }
            }
            else
            {
                if (!quickView.IsOutputOrRailHovered)
                    ModeCandidate.OnPointerLeft(now);
                quickView.PreviewOrbTransition(nextMode, dir);
            }
            quickView.RefreshCandidateVisuals();
        }
    }

    internal void OnModeOrbPointerLeft()
    {
        if (ModeCandidate.Active && !ModeCandidate.FromTray)
            ModeCandidate.OnPointerLeft(Environment.TickCount64);
    }

    internal void OnModeOrbPointerEntered()
    {
        if (ModeCandidate.Active && !ModeCandidate.FromTray)
            ModeCandidate.OnPointerEntered(Environment.TickCount64);
    }

    internal void ConfirmModeCandidateNow()
    {
        ReconcileTransportState(CurrentStatusSnapshot, Environment.TickCount64);
        bool isBt = lastTransportBt == true;
        if (!ModeCandidate.TryConsumeConfirm(ModeCandidate.Generation, out var targetMode, out var profileKey))
            return;
        CommitModeCandidate(targetMode, profileKey, isBt);
    }

    internal bool TryCommitDueModeCandidateFromUi()
    {
        long now = Environment.TickCount64;
        ReconcileTransportState(CurrentStatusSnapshot, now);
        bool isBt = lastTransportBt == true;
        if (!ModeCandidate.Active || ModeCandidate.FromTray || Paused)
            return false;
        if (!ModeCandidate.TryConsumeDue(now, out var targetMode, out var profileKey, out _))
            return false;
        CommitModeCandidate(targetMode, profileKey, isBt);
        return true;
    }

    internal void CancelModeCandidate()
    {
        if (!ModeCandidate.Cancel()) return;
        quickView?.OnCandidateCanceled();
    }

    void OnTrayIconScrolled(int steps)
    {
        if (steps == 0 || Busy || Paused || !General.TrayScroll) return;
        var s = CurrentStatusSnapshot;
        long now = Environment.TickCount64;
        ReconcileTransportState(s, now);
        var targetProfile = active ?? Edited;
        bool isBt = lastTransportBt == true;
        var baseMode = ModeCandidate.Active ? ModeCandidate.TargetMode : targetProfile.ModeFor(isBt);
        var modes = ProtocolTheme.ModesFor(s.Model, baseMode, isBt);
        if (modes.Length == 0) return;
        int cur = Array.IndexOf(modes, baseMode);
        int nextIdx = cur < 0
            ? (steps > 0 ? 0 : modes.Length - 1)
            : ((cur + steps) % modes.Length + modes.Length) % modes.Length;
        StepModeCandidateCore(modes[nextIdx], steps > 0 ? 1 : -1, fromTray: true, reconciledBt: isBt, reconciledNow: now, snapshotOverride: s);
    }

    void CommitModeCandidate(OutputMode chosen, string profileKey, bool? bluetoothOverride = null)
    {
        if (takeoverReserved || quitting) return;
        var target = Config.Profiles.FirstOrDefault(p => ModeCandidateController.KeyFor(p).Equals(profileKey, StringComparison.OrdinalIgnoreCase));
        if (target == null)
        {
            quickView?.OnCandidateCanceled();
            return;
        }
        if (target == Edited)
        {
            Mode(chosen, bluetoothOverride);
        }
        else
        {
            target.SetModeFor(bluetoothOverride ?? CurrentTransportIsBt, chosen);
            Change();
        }
        quickView?.RefreshCandidateVisuals();
        string sub = chosen == OutputMode.Direct
            ? L.T("原生直连已生效", "Native Direct active")
            : chosen == OutputMode.Keyboard
                ? L.T("键鼠映射已生效", "Keyboard & Mouse active")
                : Manage ? L.T("已生效 · 实体手柄已隐藏", "Active · Physical hidden") : L.T("切换已生效", "Mode active");
        NotifyHud($"{target.Title} · {ProtocolTheme.OutputFullName(chosen)}", sub, modeOverride: chosen);
    }

    internal void Mode(OutputMode mode, bool? bluetoothOverride = null)
    {
        if (takeoverReserved || quitting) return;
        bool bt = bluetoothOverride ?? CurrentTransportIsBt;
        Edited.SetModeFor(bt, mode);
        Draft.SyncLiveFieldsFrom(Edited);
        Change();
        if (Coordinator.IsCompanionVisible && companion != null)
        {
            if (mode == OutputMode.Direct && companion.Route is CompanionRoute.Mapping or CompanionRoute.Axes or CompanionRoute.Feel or CompanionRoute.KeyboardMapping)
                Coordinator.CloseCompanion();
            else if (mode == OutputMode.Keyboard && companion.Route is CompanionRoute.Mapping or CompanionRoute.Feel)
                Coordinator.OpenRoute(CompanionRoute.KeyboardMapping, toggleIfSame: false);
            else if (mode != OutputMode.Keyboard && companion.Route == CompanionRoute.KeyboardMapping)
                Coordinator.OpenRoute(CompanionRoute.Mapping, toggleIfSame: false);
            else if (companion.Route != CompanionRoute.Log)
                companion.BuildEditor();
        }
    }

    // ---- B-Tier Draft Save / Discard ----

    internal bool HasPendingSave => dirty;

    internal bool SaveDraft()
    {
        if (takeoverReserved || quitting) return false;
        if (!Draft.Matches(Edited))
        {
            Draft.Bind(Edited);
            companion?.BuildEditor();
            companion?.RefreshDraftFooter();
            return true;
        }
        if (!Draft.IsDirty) return true;

        try { Draft.Working.Validate(); }
        catch (Exception e)
        {
            saveError = L.T("保存失败 · ", "Save failed · ") + e.Message;
            companion?.RefreshDraftFooter();
            return false;
        }

        // Field-level merge into Edited preserves concurrent C-tier live values (Rumble, Speaker, Light, MuteMic).
        bool swipeTurnedOff = Edited.TouchSwipe && !Draft.Working.TouchSwipe;
        Draft.MergeInto(Edited);
        if (swipeTurnedOff && !Edited.TouchSwipe)
            quickView?.ClearTouchSwipePreference(Edited);
        Save();
        Apply(true);
        RefreshViews();
        companion?.RefreshDraftFooter();
        return !dirty;
    }

    internal void DiscardDraft()
    {
        if (!Draft.Matches(Edited)) Draft.Bind(Edited);
        else Draft.Discard();
        companion?.BuildEditor();
        companion?.RefreshDraftFooter();
    }

    internal void RefreshViews() { quickView.Sync(); companion?.Sync(); }

    void QueueSave()
    {
        dirty = true;
        saveAt = Environment.TickCount64 + 350;
        quickView.ShowSaveFeedback(saving: true);
        companion?.RefreshDraftFooter();
    }

    internal void ChangeLive()
    {
        Draft.SyncLiveFieldsFrom(Edited);
        QueueSave();
        Apply(true);
        quickView.Sync();
        companion?.Sync();
    }

    readonly TelemetryCollector fallbackTelemetry = new();
    internal TelemetryCollector ActiveTelemetry => engine?.Telemetry ?? fallbackTelemetry;

    internal void Change()
    {
        Draft.SyncLiveFieldsFrom(Edited);
        QueueSave(); Apply(true); RefreshViews();
    }

    internal void ApplyRecommendedDeadzones(int left, int right)
    {
        int l = Math.Clamp(left, 0, 50);
        int r = Math.Clamp(right, 0, 50);
        Edited.Left = l;
        Edited.Right = r;
        if (Draft.Matches(Edited))
        {
            Draft.SyncDeadzonesFrom(Edited);
        }
        QueueSave();
        Apply(true);
        RefreshViews();
        quickView.ShowSaveFeedback(saving: false, error: false, customText: L.F("已应用死区 {0}%/{1}%", "Applied DZ {0}%/{1}%", l, r));
    }

    void SaveConfigSilent()
    {
        if (!Testing) Config.Save(Settings.FileName);
        dirty = false;
        saveError = "";
    }

    void Save()
    {
        try
        {
            if (!Testing) Config.Save(Settings.FileName);
            dirty = false; saveError = "";
            quickView.ShowSaveFeedback(saving: false);
            companion?.RefreshDraftFooter();
        }
        catch (Exception e)
        {
            dirty = true;
            quickView.ShowSaveFeedback(saving: false, error: true, customText: L.T("未保存", "Unsaved"));
            saveError = L.T("保存失败 · ", "Save failed · ") + e.Message;
            saveAt = Environment.TickCount64 + 3000;
            companion?.RefreshDraftFooter();
        }
    }

    void BarChanged(bool redirected)
    {
        if (quitting || Testing || foregroundMonitor == null) return;
        gameBarRedirected = redirected;
        string path = redirected ? "GameBar.exe" : foregroundMonitor.RefreshForegroundNow();
        if (engine != null) engine.GameBarFocused = redirected || Settings.IsOverlay(path);
        Observe(path);
        Apply();
    }

    void Apply(bool force = false)
    {
        foregroundMonitor?.SyncWatchPaths(Config);
        if (radial?.IsOpen == true && radialTarget != null && Config.Profiles.Contains(radialTarget))
        {
            if (force && engine != null) engine.Desired = radialTarget.Effective(Manage, Paused, Triggers);
            active = radialTarget;
            return;
        }
        if (PreviewingProfile && !string.IsNullOrEmpty(focused))
        {
            var fgMatch = Config.Match(focused);
            if (fgMatch != Config.Profiles[0] && fgMatch != Edited)
                PreviewingProfile = false;
        }
        var p = PreviewingProfile && Coordinator.IsAnyActiveVisible
            ? Edited
            : Config.Resolve(focused, active, IsPathRunningCached);
        if (!force && p == active) return;
        bool switchedAuto = !force && active != null && p != active && !PreviewingProfile;
        if (p != active || Paused) CancelXboxImpulseDebugTest();
        if (engine != null) engine.Desired = p.Effective(Manage, Paused, Triggers);
        active = p;
        if (switchedAuto && lastHudActive != p)
        {
            lastHudActive = p;
            var pMode = ModeOf(p);
            NotifyHud($"{p.Title} · {ProtocolTheme.OutputFullName(pMode)}",
                pMode == OutputMode.Direct ? L.T("自动切换 · 原生直连", "Auto-switched · Direct") : L.T("自动切换方案已生效", "Auto-switched profile"),
                modeOverride: pMode);
        }
    }

    bool IsPathRunningCached(string path) =>
        foregroundMonitor?.IsRunning(path) == true;

    static bool Running(string name)
    {
        var procs = Process.GetProcessesByName(name);
        foreach (var proc in procs) proc.Dispose();
        return procs.Length > 0;
    }

    bool infoQuerying;
    async void RefreshDiagnosticsAsync(bool xbox, bool needAudio)
    {
        if (infoQuerying) return;
        infoQuerying = true;
        try
        {
            var (nextConflict, nextAudio) = await Task.Run(() =>
            {
                int count = Native.Count();
                string c = count > (xbox ? 1 : 0) ? L.T("有其他 XInput 手柄，请留意玩家顺序。", "Another XInput controller is connected; check player order.") :
                    Running("DSX") || Running("DS4Windows") ? L.T("其他映射软件正在运行，可能出现重复输入。", "Another controller remapper is running; double input may occur.") : "";
                string? a = null;
                if (needAudio)
                {
                    try { a = L.F("XInput 在线设备    {0} / 4\n手柄音频    {1}", "XInput active    {0} / 4\nController audio    {1}", count, AudioGuard.Describe()); }
                    catch { a = L.T("无法读取音频设备", "Unable to read audio devices"); }
                }
                return (c, a);
            });
            if (quitting) return;
            conflict = nextConflict;
            if (nextAudio != null) Audio = nextAudio;
        }
        catch (Exception e) { if (!Testing) Log.Write(e.Message); }
        finally { infoQuerying = false; }
    }

    internal void RefreshInfo() => nextInfo = 0;
    (string Model, bool? Bluetooth, bool Released, OutputMode Mode, bool Managed, bool Paused, OutputMode? Requested, bool Warn)? lastReport;

    internal readonly InputEvents Events = new();
    bool logging;
    void UpdateLog(bool visible)
    {
        if (logging != visible)
        {
            logging = visible;
            if (engine != null) engine.ObserveInput = visible ? Events.Push : null;
            if (!visible) Events.Clear(true);
        }
        if (visible) Events.Drain();
    }

    void SyncTrayTooltip(Status s, long now, bool forceRetry = false)
    {
        if (shell == null) return;
        var tipProf = active ?? Edited;
        var tipKey = CoreRuntime.TrayTipKey.From(s, tipProf, Paused);
        trayTipSync.Sync(
            tipKey,
            now,
            forceRetry,
            shellNeedsApply: shell.NeedsTipApply,
            () => CoreRuntime.FormatTrayTooltip(s, tipProf, Paused),
            shell.Tip);
    }

    internal void Tick()
    {
        if (quitting) return;
        if (shell?.TryConsumeCommittedTakeover() == true)
        {
            Quit();
            return;
        }
        long pendingCancel = Interlocked.Exchange(ref pendingTakeoverCancelId, 0);
        if (pendingCancel != 0)
            CancelAdminTakeoverReservation(pendingCancel);
        if (!Busy && !reclaimInProgress && updateRequest?.WaitOne(0) == true)
        {
            updateRequest.Reset();
            if (autoHandoff)
            {
                Observe(Native.Foreground()); Apply();
                if (!Automatic || !Idle()) { Log.Write("操作已恢复，取消自动更新"); return; }
            }
            if (dirty) Save();
            if (dirty) { Log.Write("未能保存配置，取消更新"); return; }
            if (Paused && EventWaitHandle.TryOpenExisting(@"Local\DualFusion.Paused." + Environment.ProcessId, out var ack))
                using (ack) ack.Set();
            Quit();
            return;
        }
        long now = Environment.TickCount64;
        Coordinator.SyncPrimaryActiveVisibilityAfterExternalChange();
        if (engine != null)
        {
            engine.IsPaused = Paused;
            bool diag = !Paused && Coordinator.IsCompanionVisible && companion?.Route == CompanionRoute.Telemetry;
            engine.DiagnosticsRequested = diag;
            engine.TelemetryRequested = !Paused && (Coordinator.IsPrimaryActiveVisible || diag);
        }

        // Reconcile effective USB/BT transport BEFORE candidate timer commits so a transient
        // BT disconnect (e.g. HidHide hot-reload) activates grace before any due mode commit runs.
        var s = CurrentStatusSnapshot;
        ReconcileTransportState(s, now);
        bool? effBt = lastTransportBt;

        if (ModeCandidate.Active)
        {
            if (Paused || (!ModeCandidate.FromTray && !Coordinator.IsPrimaryActiveVisible))
            {
                CancelModeCandidate();
            }
            else if (ModeCandidate.TryConsumeDue(now, out var targetMode, out var profileKey, out _))
            {
                CommitModeCandidate(targetMode, profileKey, effBt == true);
            }
            else if (!ModeCandidate.FromTray && Coordinator.IsPrimaryActiveVisible)
            {
                quickView.RefreshCandidateVisuals();
            }
        }
        if (themeDue > 0 && now >= themeDue) SaveAppearance();
        if (dirty && now >= saveAt) Save();
        bool opening = engine != null && Interlocked.Read(ref engine.GuideUntil) > now;
        if (!Testing && foregroundMonitor != null)
        {
            // Lightweight O(tracked) SYNCHRONIZE handle exit check (0.001 ms) + slow 5 s missing-game sweep only if needed.
            if (now >= nextProcessSweep)
            {
                nextProcessSweep = now + 1000;
                if (foregroundMonitor.SweepMissingWatchPaths(Config, now))
                    Apply();
            }
            else if (foregroundMonitor.PruneExitedTracked())
            {
                // Run immediate replacement check (bypasses 5s throttle via urgentSweepNeeded) before Apply()
                // so a surviving sibling multi-instance process prevents false profile fallback.
                foregroundMonitor.SweepMissingWatchPaths(Config, now);
                Apply();
            }
            if (opening || !foregroundMonitor.HookInstalled)
            {
                string fg = foregroundMonitor.RefreshForegroundNow();
                if (fg != focused) OnForegroundChanged(fg);
            }
        }

        bool quick = Coordinator.IsPrimaryActiveVisible;
        bool comp = Coordinator.IsCompanionVisible;
        bool wheelOpen = radial?.IsOpen == true;
        bool oobeOpen = onboarding?.IsVisible == true;
        bool hudOpen = hud?.IsVisible == true;
        bool visible = quick || comp || wheelOpen || oobeOpen;
        bool anyVisibleWindow = HasVisibleNonIconicUiWindow();

        // Phase 1: Adaptive UI timer cadence — 40 ms (25 Hz) when visible/active, 250 ms (4 Hz) when hidden in tray or minimized.
        bool needFast = visible || hudOpen || ModeCandidate.Active || logging || opening;
        if (needFast != timerFast)
        {
            timerFast = needFast;
            if (timer != null) timer.Interval = TimeSpan.FromMilliseconds(needFast ? 40 : 250);
        }

        // WinUI XAML render-pipeline liveness watchdog + two-tier idle memory reclaim:
        // - If XAML stops delivering CompositionTarget.Rendering frames while a window is visible,
        //   surface 1-click "Restart UI (Recover)" in the Win32 tray menu and self-heal automatically
        //   whenever zero-disconnect safety holds (never dropping a live virtual controller mid-game).
        // - Tier 2 (15 s hidden): release idle secondary WinUI windows/caches & trim working set even while gaming or on Store MSIX.
        // - Tier 1 (45 s continuously eligible & zero virtual output / HidHide): seamlessly hand off back to zero-WinUI HeadlessHost.
        if (!Testing)
        {
            SyncRenderHeartbeatSubscription(anyVisibleWindow);
            var reclaimInput = CaptureIdleReclaimInput();
            bool canAutoRecover = !StoreEnv.IsPackaged && !StoreEnv.IsStoreBuild && IdleReclaimPolicy.CanRestartZeroDisconnect(in reclaimInput);
            var healthAction = uiHealth.Evaluate(now, anyVisibleWindow, canAutoRecover);
            if (healthAction == UiHealthAction.ConfirmedCorrupted)
            {
                HandleUiHealthConfirmedCorrupted(now);
            }
            else if (healthAction == UiHealthAction.EnteredSuspectedStall)
            {
                bool canRestart = !StoreEnv.IsPackaged && !StoreEnv.IsStoreBuild;
                shell?.SetUiDegraded(true, canRestartUi: canRestart);
                Log.Write(canRestart
                    ? $"检测到 WinUI 窗口持续无渲染帧（疑似假死，已在托盘菜单提供「重启界面」）：{FormatUiDiagnosticContext()}"
                    : $"检测到 WinUI 窗口持续无渲染帧（疑似假死，商店版请右键托盘退出重开）：{FormatUiDiagnosticContext()}");
            }
            else if (healthAction == UiHealthAction.TriggerAutoRecover)
            {
                TryRecoverUiProcessAsync(UiRecoveryKind.AutomaticSeamless, ResolveAutoRecoverOpenTarget());
            }

            if (!uiHealth.IsCorrupted)
            {
                var action = idleReclaim.Evaluate(now, in reclaimInput);
                if (action == IdleReclaimAction.ReclaimToHeadless)
                {
                    TryReclaimToHeadlessAsync();
                }
                else if (action == IdleReclaimAction.TrimInProcess)
                {
                    bool allowBlockingCompact = !reclaimInput.VirtualOutputActive
                        && !reclaimInput.KeyboardSessionActive
                        && !reclaimInput.UsbAudioBridgeActive
                        && !reclaimInput.BtAudioActive;
                    TrimInProcessMemoryForIdle(allowBlockingCompact);
                }
            }
        }

        if (now >= nextInfo)
        {
            if (!Testing && visible) _ = RefreshPalette();
            nextInfo = now + (visible ? 3000 : 15_000);
            if (!Testing)
            {
                if (visible)
                {
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            bool sysDisabled = GuideSwitch.SystemEnabled() == false;
                            if (engine != null) engine.UseGameBarShortcut = sysDisabled;
                        }
                        catch { }
                    });
                    bool diagTab = comp && companion?.Route is CompanionRoute.SettingsDrivers or CompanionRoute.SettingsDebug;
                    if (comp && companion?.Route == CompanionRoute.SettingsDrivers) companion.RefreshComponents();
                    RefreshDiagnosticsAsync(s.Xbox, diagTab);
                }
            }
        }

        if (!Testing)
        {
            var reqMode = active?.ModeFor(effBt == true);
            var current = (s.Model, effBt, s.Released, s.Mode, s.Managed, Paused, reqMode, s.Warning.Length > 0);
            if (current != lastReport)
            {
                lastReport = current;
                string link = effBt == null ? "无" : effBt.Value ? "蓝牙" : "USB";
                Log.Write($"设备={s.Model} 连接={link} 方案={reqMode} 输出={(s.Released ? "直连" : s.Mode == OutputMode.Direct ? "未就绪" : s.Mode.ToString())} 接管={s.Managed} 暂停={Paused} {s.Warning}");
            }
            if (CoreRuntime.ReconcileLowBatteryNotification(s, effBt, ref lowBatteryNotified, ref lowBatteryDevicePath))
            {
                NotifyHud(L.F("{0} 电量低 (约 {1}%)", "{0} Low Battery (~{1}%)", s.Model, s.EffectiveBattery), L.T("请连接 USB 充电", "Connect USB to charge"));
            }
        }

        if (pendingTrayAvailabilityReconcile && !Busy) OnTrayAvailabilityChanged();
        if (shell is { HasTray: false }) shell.EnsureTrayIcon();
        string trayState = CoreRuntime.TrayIconName(s, Paused);
        shell?.SetTrayIcon(trayState);

        // Dirty-gated tray tooltip with retry-on-failure: never latches stale state if Explorer misses NIF_TIP.
        SyncTrayTooltip(s, now);

        UpdateLog(comp && companion?.Route is CompanionRoute.Log or CompanionRoute.SettingsDebug);
        if (!Testing) ScheduleUpdates(now);
        bool outputActiveNow = !Paused && s.Connected && !s.Released && s.Raw != null && s.Mode != OutputMode.Direct && !s.WaitingForeground;
        if (FooterNoticeEvaluator.ShouldClearStartupWarning(
                startupWarning,
                recoveredByTakeover: engine?.TakeoverRecoveredByEngine == true,
                managedActive: s.Managed,
                outputActive: outputActiveNow,
                filterWarningEmpty: string.IsNullOrEmpty(s.FilterWarning)))
            startupWarning = "";
        if (!visible) return;
        string alert = CurrentWarningText;
        if (quick) quickView.Render(s, alert);
        if (comp) companion?.Render(s, alert);
        if (oobeOpen) onboarding?.Render(s);
        if (wheelOpen && radial != null)
        {
            var target = radialTarget ?? active ?? Edited;
            bool waiting = !Paused && !s.Connected;
            bool isBt = effBt == true;
            var targetMode = target.ModeFor(isBt);
            int intensity = targetMode == OutputMode.Direct ? target.Speaker : target.Rumble;
            radial.SyncState(s.Model, targetMode, target.Title, Paused, waiting, s.Managed, intensity,
                s.EffectiveBattery, s.EffectiveCharging, isBt);
        }
    }

    bool IsRecoveryHardwareBusy() =>
        headphoneCapBusy
        || physicalMicBusy
        || quickView?.IsHardwareOperationBusy == true
        || engine?.IsBtIdleDisconnecting == true
        || engine?.IsMemoryTrimActive == true;

    IdleReclaimInput CaptureIdleReclaimInput()
    {
        var s = CurrentStatusSnapshot;
        var eng = engine;
        bool anyVisible = Coordinator.IsPrimaryVisible
            || Coordinator.IsCompanionVisible
            || Coordinator.HasOpenPopupAny
            || radial?.IsOpen == true
            || hud?.IsVisible == true
            || onboarding?.IsVisible == true
            || activeStoreGuideDialog != null;
        bool needsOnboarding = General.OnboardingVersion < GeneralOptions.CurrentOnboardingVersion
            || (!File.Exists(Settings.FileName) && !File.Exists(CoreRuntime.GeneralFile));
        bool hasGameBoundActive = active != null && !string.IsNullOrEmpty(active.Exe);
        return new IdleReclaimInput(
            Testing: Testing,
            Quitting: quitting,
            ReclaimInProgress: reclaimInProgress,
            TakeoverReserved: takeoverReserved,
            AnyWindowVisible: anyVisible,
            WindowPinned: Coordinator.IsPinned,
            Busy: Busy || restartConfirmPending,
            HardwareOpBusy: IsRecoveryHardwareBusy(),
            ConfigDirty: dirty,
            DraftDirty: Draft.IsDirty,
            AppearanceSavePending: themeDue != 0,
            ModeCandidateActive: ModeCandidate.Active,
            PermissionPending: permissionPending,
            Updating: Updating,
            UpdateInstalling: UpdateInstalling,
            PendingAutoUpdate: pendingAuto,
            LoggingActive: logging,
            HasTray: shell?.HasTray == true,
            NeedsOnboarding: needsOnboarding,
            IsPackagedOrStore: StoreEnv.IsPackaged || StoreEnv.IsStoreBuild,
            Connected: s.Connected,
            Paused: Paused,
            Released: s.Released,
            LiveMode: s.Mode,
            VirtualOutputActive: s.Virtual || s.Xbox || s.XboxOneGipActive || eng?.IsVirtualSessionActive == true,
            HidHideActive: s.Managed || eng?.IsHidHideActive == true,
            UsbAudioBridgeActive: eng?.IsUsbAudioBridgeActive == true,
            BtAudioActive: eng?.IsBtPacerActive == true,
            KeyboardSessionActive: eng?.IsKeyboardSessionActive == true,
            RadialActiveOrOpening: radial?.IsOpen == true || eng?.RadialOpen == true || eng?.RadialOpening == true,
            HasDanglingInputs: eng?.HasDanglingInputs == true,
            GyroCalibrating: eng?.GyroCalibrating == true,
            ImpulseOrLoadTestActive: eng?.HasActiveImpulseOrLoadTest == true,
            GuideOpening: eng?.IsGuideOpening == true,
            HasGameBoundProfileActive: hasGameBoundActive,
            PreviewingProfile: PreviewingProfile);
    }

    static bool ShouldAllowBlockingIdleCompact(bool initialAllow, Engine? eng)
    {
        if (!initialAllow) return false;
        if (eng == null) return true;
        var s = eng.Current;
        return !s.Virtual
            && !s.Xbox
            && !s.XboxOneGipActive
            && !eng.IsVirtualSessionActive
            && !eng.IsKeyboardSessionActive
            && !eng.IsUsbAudioBridgeActive
            && !eng.IsBtPacerActive;
    }

    internal void TrimInProcessMemoryForIdle(bool allowBlockingCompact)
    {
        if (quitting) return;
        bool shedAnyWindow = false;

        if (hud != null && !hud.IsVisible)
        {
            try { hud.Dispose(); } catch { }
            hud = null;
            shedAnyWindow = true;
        }

        if (radial != null && !radial.IsOpen && engine?.RadialOpen != true && engine?.RadialOpening != true)
        {
            try { radial.Dispose(); } catch { }
            radial = null;
            shedAnyWindow = true;
        }

        if (companionWindow != null && !Coordinator.IsCompanionVisible && !Coordinator.IsPrimaryVisible
            && !Draft.IsDirty && !dirty && !Busy && !logging)
        {
            var oldComp = companion;
            var oldWin = companionWindow;
            companion = null;
            companionWindow = null;
            Coordinator.ReleaseCompanion();
            try { oldComp?.Dispose(); } catch { }
            releasingCompanionWindow = true;
            try { oldWin.Close(); } catch { }
            finally { releasingCompanionWindow = false; }
            shedAnyWindow = true;
        }

        if (!Coordinator.IsCompanionVisible && !Coordinator.IsPrimaryVisible && themeDue == 0 && HasWallpaperCache)
        {
            ReleaseWallpaperCache();
            shedAnyWindow = true;
        }

        ExeIcon.ClearCache();

        if (!Testing)
        {
            if (Interlocked.CompareExchange(ref trimWorkerActive, 1, 0) != 0)
            {
                idleReclaim.DeferTrim();
            }
            else
            {
                var eng = engine;
                _ = Task.Run(() =>
                {
                    bool gateHeld = false;
                    bool deferred = false;
                    try
                    {
                        if (quitting) return;
                        if (headphoneCapBusy || physicalMicBusy)
                        {
                            deferred = true;
                            return;
                        }
                        if (eng != null)
                        {
                            if (!eng.TryBeginMemoryTrimOp())
                            {
                                deferred = true;
                                return;
                            }
                            gateHeld = true;
                        }
                        if (quitting || headphoneCapBusy || physicalMicBusy)
                        {
                            deferred = !quitting;
                            return;
                        }
                        bool effectiveCompact = ShouldAllowBlockingIdleCompact(allowBlockingCompact, eng);
                        if (effectiveCompact)
                        {
                            System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                        }
                        else
                        {
                            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
                        }
                        // Re-check live session activity right before evicting OS working-set pages so a newly activated
                        // virtual controller, keyboard, or audio bridge never suffers forced page-fault stalls.
                        if (!quitting && ShouldAllowBlockingIdleCompact(effectiveCompact, eng))
                            CoreRuntime.TryTrimWorkingSet();
                    }
                    catch { }
                    finally
                    {
                        if (gateHeld) eng?.EndMemoryTrimOp();
                        Volatile.Write(ref trimWorkerActive, 0);
                        if (deferred && !quitting)
                            TryEnqueueUi(quickWindow.DispatcherQueue, () => idleReclaim.DeferTrim(), "DeferIdleTrim");
                    }
                });
            }
        }

        if (!Testing && shedAnyWindow)
            Log.Write($"空闲内存预回收已完成（释放次级窗口与缓存，compacting={allowBlockingCompact}）");
    }

    async void TryReclaimToHeadlessAsync()
    {
        if (reclaimInProgress || quitting || Testing) return;
        var initial = CaptureIdleReclaimInput();
        if (!IdleReclaimPolicy.CanReclaimToHeadless(in initial)) return;

        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
        {
            idleReclaim.RecordReclaimFailure(Environment.TickCount64);
            return;
        }

        bool capturedPaused = Paused;
        bool capturedLowBat = lowBatteryNotified;
        string capturedLowBatPath = lowBatteryDevicePath;
        bool capturedBtIdleHas = false;
        string capturedBtIdlePath = "";
        long capturedBtIdleElapsedMs = 0;
        long capturedBtIdleEpoch = 0;
        if (engine != null)
        {
            engine.CaptureBtIdleReclaimSnapshot(
                Environment.TickCount64,
                out capturedBtIdleHas,
                out capturedBtIdlePath,
                out capturedBtIdleElapsedMs,
                out capturedBtIdleEpoch);
        }
        reclaimInProgress = true;
        EventWaitHandle? ready = null;
        EventWaitHandle? commit = null;
        EventWaitHandle? abort = null;
        EventWaitHandle? commitAck = null;
        Semaphore? decisionSlot = null;
        Process? child = null;
        bool engineReserved = false;
        bool committed = false;
        try
        {
            var ticket = Guid.NewGuid();
            ready = new EventWaitHandle(false, EventResetMode.ManualReset, CoreRuntime.ReclaimReadyName(ticket));
            commit = new EventWaitHandle(false, EventResetMode.ManualReset, CoreRuntime.ReclaimCommitName(ticket));
            abort = new EventWaitHandle(false, EventResetMode.ManualReset, CoreRuntime.ReclaimAbortName(ticket));
            commitAck = new EventWaitHandle(false, EventResetMode.ManualReset, CoreRuntime.ReclaimCommitAckName(ticket));
            decisionSlot = new Semaphore(1, 1, CoreRuntime.ReclaimDecisionSlotName(ticket));

            string userSid;
            using (var user = System.Security.Principal.WindowsIdentity.GetCurrent())
                userSid = user.User?.Value ?? "";
            if (string.IsNullOrEmpty(userSid))
                throw new InvalidOperationException("Missing current Windows user SID.");

            string launchArgs = CoreRuntime.FormatReclaimArgs(
                ticket,
                Environment.ProcessId,
                userSid,
                capturedPaused,
                capturedLowBat,
                capturedLowBatPath,
                capturedBtIdlePath,
                capturedBtIdleElapsedMs);
            var readyHandle = ready;

            var (spawned, childReady, childReadyAtMs) = await Task.Run(() =>
            {
                var psi = new ProcessStartInfo(exePath, launchArgs)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = AppContext.BaseDirectory
                };
                var proc = Process.Start(psi);
                if (proc == null) return ((Process?)null, false, 0L);
                long deadline = Environment.TickCount64 + 8_000;
                while (Environment.TickCount64 < deadline)
                {
                    if (readyHandle.WaitOne(50))
                        return (proc, !proc.HasExited, Environment.TickCount64);
                    if (proc.HasExited)
                        return (proc, false, 0L);
                }
                bool rdy = readyHandle.WaitOne(0) && !proc.HasExited;
                return (proc, rdy, rdy ? Environment.TickCount64 : 0L);
            });
            child = spawned;

            if (!childReady || child == null || child.HasExited)
            {
                CoreRuntime.SignalAbortHandoff(abort, decisionSlot);
                long backoffMs = idleReclaim.RecordReclaimFailure(Environment.TickCount64);
                Log.Write($"空闲内存回收未能启动静默宿主，已退避 {backoffMs / 1000}s 后再试");
                return;
            }

            // Quiesce the engine thread under an exclusive reclaim reservation BEFORE final eligibility
            // & activityEpoch validation so no controller input, BT disconnect, or async trim can mutate
            // btIdle state between final validation and positively acknowledged commit.
            var engForQuiesce = engine;
            engineReserved = engForQuiesce == null || await Task.Run(() => engForQuiesce.TryQuiesceForReclaim(400));
            var finalCheck = CaptureIdleReclaimInput() with { ReclaimInProgress = false };
            bool btIdleStillMatches = true;
            if (engine != null)
            {
                engine.CaptureBtIdleReclaimSnapshot(
                    Environment.TickCount64,
                    out bool nowBtIdleHas,
                    out string nowBtIdlePath,
                    out _,
                    out long nowBtIdleEpoch);
                btIdleStillMatches =
                    nowBtIdleHas == capturedBtIdleHas &&
                    nowBtIdleEpoch == capturedBtIdleEpoch &&
                    string.Equals(nowBtIdlePath, capturedBtIdlePath, StringComparison.OrdinalIgnoreCase);
            }
            bool transferStillMatches =
                Paused == capturedPaused &&
                lowBatteryNotified == capturedLowBat &&
                string.Equals(lowBatteryDevicePath, capturedLowBatPath, StringComparison.OrdinalIgnoreCase) &&
                btIdleStillMatches;
            if (!engineReserved || !transferStillMatches || !IdleReclaimPolicy.CanReclaimToHeadless(in finalCheck))
            {
                CoreRuntime.SignalAbortHandoff(abort, decisionSlot);
                idleReclaim.RecordReclaimAborted();
                Log.Write("空闲内存回收交接前状态已变化或硬件操作进行中，已无感取消并保持当前实例");
                return;
            }

            // Execute positively acknowledged commit synchronously right after final validation (zero async
            // dispatcher gap where pause/edits could mutate or a stalled WinUI dispatcher could delay Quit).
            bool acked = CoreRuntime.TryCommitHandoff(
                commit,
                abort,
                commitAck,
                decisionSlot,
                childReadyAtMs,
                Environment.TickCount64,
                () => !child.HasExited,
                ackWaitMs: 1_500);
            if (!acked)
            {
                long backoffMs = idleReclaim.RecordReclaimFailure(Environment.TickCount64);
                Log.Write($"空闲内存回收子进程未确认接管，已安全保持当前实例并退避 {backoffMs / 1000}s");
                return;
            }

            committed = true;
            try { Log.Write("全部窗口空闲且无活跃虚拟输出，正在无感交接回零 WinUI 静默宿主以释放 WinUI/GPU 内存"); } catch { }
        }
        catch (Exception ex)
        {
            if (!committed) CoreRuntime.SignalAbortHandoff(abort, decisionSlot);
            long backoffMs = idleReclaim.RecordReclaimFailure(Environment.TickCount64);
            Log.Write($"空闲内存回收异常（退避 {backoffMs / 1000}s）：{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            try { child?.Dispose(); } catch { }
            try { ready?.Dispose(); } catch { }
            try { commit?.Dispose(); } catch { }
            try { abort?.Dispose(); } catch { }
            try { commitAck?.Dispose(); } catch { }
            try { decisionSlot?.Dispose(); } catch { }
            if (!committed)
            {
                if (engineReserved) engine?.ReleaseReclaimReservation();
                reclaimInProgress = false;
            }
        }
        if (committed)
            Quit(forceExitWatchdog: true);
    }

    enum UiRecoveryKind
    {
        AutomaticSeamless = 0,
        UserSeamless = 1,
        ExplicitDisruptive = 2
    }

    async void HandleManualRestartUiRequestAsync()
    {
        if (reclaimInProgress || restartConfirmPending || quitting || Testing) return;
        if (StoreEnv.IsPackaged || StoreEnv.IsStoreBuild)
        {
            NotifyUiDegradedIfDue(Environment.TickCount64, inGameVirtual: false);
            return;
        }
        if (Busy || takeoverReserved || UpdateInstalling || Updating || IsRecoveryHardwareBusy())
        {
            shell?.Notify(L.T("DualFusion · 界面恢复", "DualFusion · UI Recovery"),
                L.T("当前有驱动安装、系统更新或硬件操作正在进行，请稍候完成后再重启界面。",
                    "A driver install, update, or hardware operation is currently in progress; retry Restart UI shortly."));
            return;
        }

        // Persist pending edits strictly BEFORE restarting; refuse on validation or write failure.
        if (Draft.IsDirty)
        {
            bool savedDraft = false;
            try { savedDraft = SaveDraft(); } catch { savedDraft = false; }
            if (!savedDraft || Draft.IsDirty)
            {
                shell?.Notify(L.T("DualFusion · 界面恢复", "DualFusion · UI Recovery"),
                    L.T("当前有未保存或校验未通过的方案编辑，已取消重启界面以免丢失更改。",
                        "Unsaved or invalid profile edits could not be saved; UI restart canceled to avoid data loss."));
                return;
            }
        }
        if (dirty)
        {
            try { Save(); } catch { }
            if (dirty)
            {
                shell?.Notify(L.T("DualFusion · 界面恢复", "DualFusion · UI Recovery"),
                    L.T("配置保存失败，已取消重启界面以免丢失更改。",
                        "Failed to save settings; UI restart canceled to avoid data loss."));
                return;
            }
        }

        long confirmGen = uiHealth.Generation;
        var snapInput = CaptureIdleReclaimInput();
        if (IdleReclaimPolicy.CanRestartZeroDisconnect(in snapInput))
        {
            TryRecoverUiProcessAsync(UiRecoveryKind.UserSeamless, CoreRuntime.RecoverOpenTarget.Quick);
            return;
        }

        // Active virtual controller / HidHide / audio bridge / game-bound profile: require explicit Win32 confirmation.
        restartConfirmPending = true;
        int confirm;
        try
        {
            confirm = await Task.Run(() => Shell.MessageBox(
                0,
                L.T("当前正处于虚拟手柄 / 隐藏实体手柄 / 音频桥接或游戏方案会话中。\n\n立即重启界面会导致游戏内手柄短暂重连（约 1-2 秒）。是否立即重启 DualFusion 界面？",
                    "A virtual controller, HidHide cloak, audio bridge, or game profile session is currently active.\n\nRestarting the UI now will briefly reconnect the controller (~1-2 seconds). Restart DualFusion UI now?"),
                L.T("确认重启 DualFusion 界面", "Confirm DualFusion UI Restart"),
                0x40134)); // MB_YESNO | MB_ICONWARNING | MB_DEFBUTTON2 | MB_TOPMOST
        }
        finally
        {
            restartConfirmPending = false;
        }
        if (confirm != 6 || quitting) return;
        if (!uiHealth.IsUserRecoveryStillValid(confirmGen))
        {
            Log.Write("等待确认期间界面渲染已恢复正常，已自动取消有感重启");
            return;
        }

        TryRecoverUiProcessAsync(UiRecoveryKind.ExplicitDisruptive, CoreRuntime.RecoverOpenTarget.Quick);
    }

    async void TryRecoverUiProcessAsync(UiRecoveryKind kind, CoreRuntime.RecoverOpenTarget openTarget)
    {
        bool isAuto = kind == UiRecoveryKind.AutomaticSeamless;
        bool isSeamless = kind != UiRecoveryKind.ExplicitDisruptive;

        if (reclaimInProgress || restartConfirmPending || quitting || Testing || Busy || takeoverReserved || UpdateInstalling || Updating)
        {
            if (isAuto && !quitting && !Testing)
                uiHealth.RecordAutoRecoverOutcome(Environment.TickCount64, succeeded: false);
            return;
        }
        if (StoreEnv.IsPackaged || StoreEnv.IsStoreBuild)
        {
            if (isAuto) uiHealth.RecordAutoRecoverOutcome(Environment.TickCount64, succeeded: false);
            NotifyUiDegradedIfDue(Environment.TickCount64, inGameVirtual: false);
            return;
        }

        long expectedHealthGen = uiHealth.Generation;
        bool HealthValidForKind() => isAuto
            ? uiHealth.IsRecoveryStillValid(expectedHealthGen)
            : uiHealth.IsUserRecoveryStillValid(expectedHealthGen);

        if (isSeamless)
        {
            var initial = CaptureIdleReclaimInput();
            if (!HealthValidForKind() || !IdleReclaimPolicy.CanRestartZeroDisconnect(in initial))
            {
                if (isAuto) uiHealth.RecordAutoRecoverOutcome(Environment.TickCount64, succeeded: false);
                return;
            }
        }
        else
        {
            if (!HealthValidForKind() || IsRecoveryHardwareBusy() || Draft.IsDirty || dirty)
            {
                shell?.Notify(L.T("DualFusion · 界面恢复", "DualFusion · UI Recovery"),
                    L.T("当前状态已变化（界面已恢复、存在未保存更改或硬件操作），已取消重启界面。",
                        "State changed (UI recovered, unsaved edits, or hardware operation active); UI restart canceled."));
                return;
            }
        }

        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
        {
            if (isAuto) uiHealth.RecordAutoRecoverOutcome(Environment.TickCount64, succeeded: false);
            return;
        }

        bool capturedPaused = Paused;
        bool capturedLowBat = lowBatteryNotified;
        string capturedLowBatPath = lowBatteryDevicePath;
        bool capturedBtIdleHas = false;
        string capturedBtIdlePath = "";
        long capturedBtIdleElapsedMs = 0;
        long capturedBtIdleEpoch = 0;
        // Only transfer Bluetooth idle elapsed time on seamless restarts validated under Engine quiescence;
        // omit BT idle transfer on disruptive restarts so stale activity cannot trigger premature BT disconnect.
        if (isSeamless && engine != null)
        {
            engine.CaptureBtIdleReclaimSnapshot(
                Environment.TickCount64,
                out capturedBtIdleHas,
                out capturedBtIdlePath,
                out capturedBtIdleElapsedMs,
                out capturedBtIdleEpoch);
        }

        reclaimInProgress = true;
        EventWaitHandle? ready = null;
        EventWaitHandle? commit = null;
        EventWaitHandle? abort = null;
        EventWaitHandle? commitAck = null;
        Semaphore? decisionSlot = null;
        Process? child = null;
        bool engineReserved = false;
        bool committed = false;
        try
        {
            var ticket = Guid.NewGuid();
            ready = new EventWaitHandle(false, EventResetMode.ManualReset, CoreRuntime.ReclaimReadyName(ticket));
            commit = new EventWaitHandle(false, EventResetMode.ManualReset, CoreRuntime.ReclaimCommitName(ticket));
            abort = new EventWaitHandle(false, EventResetMode.ManualReset, CoreRuntime.ReclaimAbortName(ticket));
            commitAck = new EventWaitHandle(false, EventResetMode.ManualReset, CoreRuntime.ReclaimCommitAckName(ticket));
            decisionSlot = new Semaphore(1, 1, CoreRuntime.ReclaimDecisionSlotName(ticket));

            string userSid;
            using (var user = System.Security.Principal.WindowsIdentity.GetCurrent())
                userSid = user.User?.Value ?? "";
            if (string.IsNullOrEmpty(userSid))
                throw new InvalidOperationException("Missing current Windows user SID.");

            string launchArgs = CoreRuntime.FormatRecoverArgs(
                ticket,
                Environment.ProcessId,
                userSid,
                capturedPaused,
                openTarget,
                capturedLowBat,
                capturedLowBatPath,
                isSeamless ? capturedBtIdlePath : null,
                isSeamless ? capturedBtIdleElapsedMs : 0);
            var readyHandle = ready;

            var (spawned, childReady, childReadyAtMs) = await Task.Run(() =>
            {
                var psi = new ProcessStartInfo(exePath, launchArgs)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = AppContext.BaseDirectory
                };
                var proc = Process.Start(psi);
                if (proc == null) return ((Process?)null, false, 0L);
                long deadline = Environment.TickCount64 + 8_000;
                while (Environment.TickCount64 < deadline)
                {
                    if (readyHandle.WaitOne(50))
                        return (proc, !proc.HasExited, Environment.TickCount64);
                    if (proc.HasExited)
                        return (proc, false, 0L);
                }
                bool rdy = readyHandle.WaitOne(0) && !proc.HasExited;
                return (proc, rdy, rdy ? Environment.TickCount64 : 0L);
            });
            child = spawned;

            if (!childReady || child == null || child.HasExited)
            {
                CoreRuntime.SignalAbortHandoff(abort, decisionSlot);
                if (isAuto) uiHealth.RecordAutoRecoverOutcome(Environment.TickCount64, succeeded: false);
                Log.Write($"界面恢复未能启动新实例 (kind={kind}, target={openTarget})");
                if (!isAuto)
                {
                    shell?.Notify(L.T("DualFusion · 界面恢复", "DualFusion · UI Recovery"),
                        L.T("重启界面未能完成，请右键托盘点「退出」后手动重新打开 DualFusion。",
                            "UI restart did not complete; right-click tray -> Exit and relaunch DualFusion."));
                }
                return;
            }

            if (quitting || Busy || restartConfirmPending || takeoverReserved || UpdateInstalling || Updating
                || Draft.IsDirty || dirty || IsRecoveryHardwareBusy())
            {
                CoreRuntime.SignalAbortHandoff(abort, decisionSlot);
                if (isAuto) uiHealth.RecordAutoRecoverOutcome(Environment.TickCount64, succeeded: false);
                Log.Write($"界面恢复交接前状态已变化（更新/接管/编辑/硬件操作），已安全取消 (kind={kind})");
                return;
            }

            if (isSeamless)
            {
                if (!HealthValidForKind())
                {
                    CoreRuntime.SignalAbortHandoff(abort, decisionSlot);
                    Log.Write($"界面渲染管线已自恢复（gen={uiHealth.Generation} != {expectedHealthGen}），已取消进行中的重启");
                    return;
                }
                var engForQuiesce = engine;
                engineReserved = engForQuiesce == null || await Task.Run(() => engForQuiesce.TryQuiesceForReclaim(400));
                var finalCheck = CaptureIdleReclaimInput() with { ReclaimInProgress = false };
                bool btIdleStillMatches = true;
                if (engine != null)
                {
                    engine.CaptureBtIdleReclaimSnapshot(
                        Environment.TickCount64,
                        out bool nowBtIdleHas,
                        out string nowBtIdlePath,
                        out _,
                        out long nowBtIdleEpoch);
                    btIdleStillMatches =
                        nowBtIdleHas == capturedBtIdleHas &&
                        nowBtIdleEpoch == capturedBtIdleEpoch &&
                        string.Equals(nowBtIdlePath, capturedBtIdlePath, StringComparison.OrdinalIgnoreCase);
                }
                bool transferStillMatches =
                    Paused == capturedPaused &&
                    lowBatteryNotified == capturedLowBat &&
                    string.Equals(lowBatteryDevicePath, capturedLowBatPath, StringComparison.OrdinalIgnoreCase) &&
                    btIdleStillMatches;
                if (!engineReserved || !transferStillMatches || !HealthValidForKind()
                    || !IdleReclaimPolicy.CanRestartZeroDisconnect(in finalCheck))
                {
                    CoreRuntime.SignalAbortHandoff(abort, decisionSlot);
                    if (isAuto) uiHealth.RecordAutoRecoverOutcome(Environment.TickCount64, succeeded: false);
                    Log.Write($"界面无感恢复交接前状态已变化，已安全取消并保留当前手柄会话 (kind={kind})");
                    return;
                }
            }
            else
            {
                // Explicit user-confirmed disruptive restart: lock out concurrent BT disconnect / async trim,
                // revalidate pause/transfer/health/hardware state, and proceed straight to synchronous commit.
                var engForReserve = engine;
                engineReserved = engForReserve == null || engForReserve.TryAcquireReclaimReservation();
                bool transferStillMatches =
                    Paused == capturedPaused &&
                    lowBatteryNotified == capturedLowBat &&
                    string.Equals(lowBatteryDevicePath, capturedLowBatPath, StringComparison.OrdinalIgnoreCase);
                if (!engineReserved || !transferStillMatches || !HealthValidForKind() || quitting || Busy
                    || restartConfirmPending || takeoverReserved || UpdateInstalling || Updating
                    || Draft.IsDirty || dirty || IsRecoveryHardwareBusy())
                {
                    CoreRuntime.SignalAbortHandoff(abort, decisionSlot);
                    Log.Write("手动重启界面交接前状态已变化或硬件操作进行中，已安全取消");
                    return;
                }
            }

            // Execute positively acknowledged commit synchronously right after final validation so no
            // dispatcher continuation can mutate state (late frame / pause / edit) or stall before Quit().
            bool acked = CoreRuntime.TryCommitHandoff(
                commit,
                abort,
                commitAck,
                decisionSlot,
                childReadyAtMs,
                Environment.TickCount64,
                () => !child.HasExited,
                ackWaitMs: 1_500);
            if (!acked)
            {
                if (isAuto) uiHealth.RecordAutoRecoverOutcome(Environment.TickCount64, succeeded: false);
                Log.Write($"界面恢复子进程未确认接管，已安全保持当前实例 (kind={kind}, target={openTarget})");
                if (!isAuto)
                {
                    shell?.Notify(L.T("DualFusion · 界面恢复", "DualFusion · UI Recovery"),
                        L.T("重启界面交接超时，当前实例保持运行；请重试或右键退出后重开。",
                            "UI restart handoff timed out (current instance kept alive); retry or Exit and reopen."));
                }
                return;
            }

            committed = true;
            try { Log.Write($"正在执行界面假死恢复交接 (kind={kind}, target={openTarget}, reason={uiHealth.LastReason})"); } catch { }
        }
        catch (Exception ex)
        {
            if (!committed) CoreRuntime.SignalAbortHandoff(abort, decisionSlot);
            if (isAuto) uiHealth.RecordAutoRecoverOutcome(Environment.TickCount64, succeeded: false);
            Log.Write($"界面恢复异常 (kind={kind})：{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            try { child?.Dispose(); } catch { }
            try { ready?.Dispose(); } catch { }
            try { commit?.Dispose(); } catch { }
            try { abort?.Dispose(); } catch { }
            try { commitAck?.Dispose(); } catch { }
            try { decisionSlot?.Dispose(); } catch { }
            if (!committed)
            {
                if (engineReserved) engine?.ReleaseReclaimReservation();
                reclaimInProgress = false;
            }
        }
        if (committed)
            Quit(forceExitWatchdog: true);
    }
}

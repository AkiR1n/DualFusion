using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using System.Runtime.InteropServices.WindowsRuntime;

namespace DualFusion;

public partial class App
{
    sealed class UpdateFixture(bool timeout = false) : System.Net.Http.HttpMessageHandler
    {
        internal int Calls;
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, System.Threading.CancellationToken token)
        {
            Calls++;
            if (timeout) throw new TaskCanceledException();
            return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.Redirect)
            {
                Headers = { Location = new Uri("https://release-assets.githubusercontent.com/redirect") }
            });
        }
    }

    static readonly Status Demo = new("DualSense Edge", "直连", new Frame(128, 128, 128, 128, 0, 0, 0, 0, 0, 100, false, true, false), Rate: 1000);

    static async Task Capture(UIElement view, string name)
    {
        await Task.Delay(260);
        var bitmap = new RenderTargetBitmap();
        int targetW = view is FrameworkElement fe && fe.ActualWidth > 0
            ? (int)Math.Round(fe.ActualWidth * 2.0)
            : 0;
        if (targetW > 0) await bitmap.RenderAsync(view, targetW, 0);
        else await bitmap.RenderAsync(view);
        var data = await bitmap.GetPixelsAsync();
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 192, 192, data.ToArray());
        await encoder.FlushAsync();
        stream.Seek(0);
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        await reader.LoadAsync((uint)stream.Size);
        var bytes = new byte[(int)stream.Size];
        reader.ReadBytes(bytes);
        File.WriteAllBytes(FileInApp(name + ".png"), bytes);
    }

    async Task Smoke()
    {
        // Pin deterministic zh-CN for baseline Chinese smoke checks, then explicitly test en-US live switching below.
        SaveGeneral(General with { Language = AppLanguage.ZhCn });
        using var log = new StreamWriter(FileInApp("smoke-results.txt")) { AutoFlush = true };
        void Check(bool ok, string label)
        {
            if (!ok) throw new Exception(label);
            log.WriteLine("PASS " + label);
        }
        void Click(Button button)
        {
            var peer = new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(button);
            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)peer).Invoke();
        }
        Task FlushDispatcherQueueAsync()
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!quickWindow.DispatcherQueue.TryEnqueue(() => tcs.TrySetResult(true)))
                tcs.TrySetResult(false);
            return tcs.Task;
        }

        // ---- Recent Foreground & Lazy Companion Editor ----
        Observe(@"D:\Games\Aurora\Game.exe");
        Observe("");
        Observe(@"C:\Windows\explorer.exe");
        Check(Recent.EndsWith("Game.exe") && !RecentIsForeground, "recent app survives tray focus");
        Check(companion == null && !Coordinator.HasCompanion, "defer hidden companion window and editor");

        // ---- Tray-First Primary Popover (Zero Logging When Primary Alone Is Open) ----
        // A child that never returns from activation must not delay opening the primary panel.
        string? barFailure = null;
        // Use a 6s timeout (strictly below GameBarStall's 15s sleep) so slow CI runners' first-frame ShowQuick() + 320ms delay never races the timeout.
        using var stalledBar = new GameBarMonitor(_ => { }, message => System.Threading.Volatile.Write(ref barFailure, message), "--test --gamebar-stall startup", timeoutMs: 6000);
        ShowQuick(); Tick();
        await Task.Delay(320);
        Check(quickView.IsLoaded && Coordinator.IsPrimaryVisible && !Coordinator.IsCompanionVisible && !logging, "tray primary opens without input recording");
        Check(!stalledBar.Completion.IsCompleted, $"primary panel opens while Game Bar activation is stalled (barFailure={System.Threading.Volatile.Read(ref barFailure) ?? "none"})");
        Check(shell?.HasTray == true, "tray icon");
        TrayAction(0); Check(!Coordinator.IsPrimaryVisible, "tray hide");
        TrayAction(0); Check(Coordinator.IsPrimaryVisible, "tray restore");

        // ---- Header Close (x) Button & No-Tray Hide / Blur Consistency ----
        Click(quickView.HideButtonForSmoke);
        Check(!Coordinator.IsPrimaryVisible, "hideButton hides primary panel to tray when HasTray is true");
        ShowQuick();
        Check(Coordinator.IsPrimaryVisible && Coordinator.CanAutoDismiss?.Invoke() == true, "primary panel restored with CanAutoDismiss enabled");

        shell!.OverrideHasTrayForTesting(false, () => false);
        Check(Coordinator.CanAutoDismiss?.Invoke() == false, "CanAutoDismiss disables blur-hide when HasTray is false");
        Coordinator.SimulateExternalDeactivateForTesting();
        Check(Coordinator.IsPrimaryVisible && Coordinator.IsPrimaryActiveVisible && !Coordinator.IsPrimaryMinimized, "external focus loss does not hide window when HasTray is false");
        Click(quickView.HideButtonForSmoke);
        Tick();
        Check(Coordinator.IsPrimaryMinimized && !Coordinator.IsPrimaryActiveVisible && !Coordinator.IsAnyActiveVisible &&
              !timerFast && engine?.TelemetryRequested != true && quickWindow.AppWindow.IsShownInSwitchers,
            "hideButton minimizes primary to taskbar, stops active telemetry, and drops UI cadence to 250ms when HasTray is false");
        // M1: external taskbar click restore (outside ShowQuick) re-enters active visibility and 40ms cadence
        Coordinator.SimulateExternalRestoreForTesting();
        await Task.Delay(80);
        Coordinator.SyncPrimaryActiveVisibilityAfterExternalChange();
        Check(Coordinator.IsPrimaryVisible && Coordinator.IsPrimaryActiveVisible && !Coordinator.IsPrimaryMinimized && timerFast,
            "external taskbar restore brings minimized primary back to active visibility and 40ms cadence");

        // M2: Busy while minimized defers chrome removal & hide until Busy clears, preserving taskbar entry
        Click(quickView.HideButtonForSmoke);
        Check(Coordinator.IsPrimaryMinimized && quickWindow.AppWindow.IsShownInSwitchers, "hideButton re-minimizes primary to taskbar while HasTray is false");
        Busy = true;
        try
        {
            shell.OverrideHasTrayForTesting(true, null);
            Check(shell.HasTray && Coordinator.IsPrimaryMinimized && quickWindow.AppWindow.IsShownInSwitchers && pendingTrayAvailabilityReconcile,
                "tray recovery while minimized and Busy preserves taskbar entry and arms deferred reconcile");
        }
        finally
        {
            Busy = false;
        }
        Check(shell.HasTray && !Coordinator.IsPrimaryVisible && !Coordinator.IsPrimaryMinimized && !quickWindow.AppWindow.IsShownInSwitchers && !pendingTrayAvailabilityReconcile,
            "clearing Busy reconciles deferred tray recovery and tucks minimized primary into tray cleanly");
        ShowQuick();
        await Task.Delay(80);
        Check(Coordinator.IsPrimaryVisible && Coordinator.IsPrimaryActiveVisible && !Coordinator.IsPrimaryMinimized && !quickWindow.AppWindow.IsShownInSwitchers,
            "ShowQuick restores primary cleanly after deferred tray-recovery tuck");

        // Background tray recovery (non-Busy) while minimized must tuck cleanly into tray and stay restorable without stuck WS_MINIMIZE
        shell.OverrideHasTrayForTesting(false, () => false);
        Click(quickView.HideButtonForSmoke);
        Check(Coordinator.IsPrimaryMinimized && quickWindow.AppWindow.IsShownInSwitchers, "hideButton minimizes primary before background tray recovery");
        shell.OverrideHasTrayForTesting(true, null);
        Check(shell.HasTray && !Coordinator.IsPrimaryVisible && !Coordinator.IsPrimaryMinimized && !quickWindow.AppWindow.IsShownInSwitchers,
            "background tray recovery tucks minimized primary into tray cleanly");
        ShowQuick();
        await Task.Delay(80);
        Check(Coordinator.IsPrimaryVisible && Coordinator.IsPrimaryActiveVisible && !Coordinator.IsPrimaryMinimized && !quickWindow.AppWindow.IsShownInSwitchers,
            "ShowQuick restores primary cleanly after tray-recovery tuck");

        // S1: async DispatcherQueue out-of-order notifications converge strictly to live shell.HasTray
        shell.OverrideHasTrayForTesting(false, () => false);
        Click(quickView.HideButtonForSmoke);
        Check(Coordinator.IsPrimaryMinimized && quickWindow.AppWindow.IsShownInSwitchers, "minimized primary ready for async tray reconcile checks");
        // Sequence 1: false -> true -> false before queued callbacks drain must NOT hide minimized primary
        shell.SetHasTrayRawForTesting(true, () => false);
        TryEnqueueUi(quickWindow.DispatcherQueue, OnTrayAvailabilityChanged, "SmokeTrayAsyncFalseTrueFalse_1");
        shell.SetHasTrayRawForTesting(false, () => false);
        TryEnqueueUi(quickWindow.DispatcherQueue, OnTrayAvailabilityChanged, "SmokeTrayAsyncFalseTrueFalse_2");
        await FlushDispatcherQueueAsync();
        Check(!shell.HasTray && Coordinator.IsPrimaryMinimized && quickWindow.AppWindow.IsShownInSwitchers,
            "async DispatcherQueue false->true->false sequence preserves minimized primary and taskbar entry");
        // Sequence 2: true -> false -> true before queued callbacks drain must converge to tucked tray state
        shell.SetHasTrayRawForTesting(true, null);
        shell.SetHasTrayRawForTesting(false, () => false);
        TryEnqueueUi(quickWindow.DispatcherQueue, OnTrayAvailabilityChanged, "SmokeTrayAsyncTrueFalseTrue_1");
        shell.SetHasTrayRawForTesting(true, null);
        TryEnqueueUi(quickWindow.DispatcherQueue, OnTrayAvailabilityChanged, "SmokeTrayAsyncTrueFalseTrue_2");
        await FlushDispatcherQueueAsync();
        Check(shell.HasTray && !Coordinator.IsPrimaryVisible && !Coordinator.IsPrimaryMinimized && !quickWindow.AppWindow.IsShownInSwitchers,
            "async DispatcherQueue true->false->true sequence converges to live HasTray and tucks minimized primary");
        ShowQuick();
        await Task.Delay(80);

        shell.OverrideHasTrayForTesting(false, () => true);
        Click(quickView.HideButtonForSmoke);
        Check(shell.HasTray && !Coordinator.IsPrimaryVisible && !quickWindow.AppWindow.IsShownInSwitchers, "hideButton restores tray icon and hides cleanly when TryRestoreTrayIcon succeeds");

        shell.OverrideHasTrayForTesting(true, null);
        ShowQuick();
        await Task.Delay(80);
        Check(Coordinator.IsPrimaryVisible && Coordinator.IsPrimaryActiveVisible && shell.HasTray, "primary restored after no-tray consistency checks");

        // ---- Unified 5-Mode Protocol Order (Xbox / Direct / DS5 / Keyboard / DS4) across DS5 USB, DS5 BT & DSE ----
        var ds5Modes = ProtocolTheme.ModesFor("DualSense", OutputMode.Direct, bluetooth: false);
        var ds5BtModes = ProtocolTheme.ModesFor("DualSense", OutputMode.Direct, bluetooth: true);
        var dseModes = ProtocolTheme.ModesFor("DualSense Edge", OutputMode.Direct, bluetooth: false);
        Check(ds5Modes.SequenceEqual([OutputMode.XInput, OutputMode.Direct, OutputMode.DS5, OutputMode.Keyboard, OutputMode.DS4]),
            "DS5 USB mode order is Xbox -> Direct -> DS5 -> Keyboard -> DS4");
        Check(ds5BtModes.SequenceEqual([OutputMode.XInput, OutputMode.Direct, OutputMode.DS5, OutputMode.Keyboard, OutputMode.DS4]),
            "DS5 Bluetooth mode order is Xbox -> Direct -> DS5 -> Keyboard -> DS4");
        Check(dseModes.SequenceEqual([OutputMode.XInput, OutputMode.Direct, OutputMode.DS5, OutputMode.Keyboard, OutputMode.DS4]),
            "DSE mode order is Xbox -> Direct -> DS5 -> Keyboard -> DS4");

        // ---- Scheme B: Polar Radial Wheel Overlay (Right Stick Mode, Left Stick Intensity, △/□/×/R1/○) ----
        radial!.Open("DualSense", OutputMode.XInput, "艾尔登法环", false, false, true, 80, fromGamepad: true, epoch: 10);
        await Task.Delay(180);
        Check(radial.IsOpen && radial.VisualRoot.IsLoaded && !radial.StickArmed, "radial overlay cold-start loads XAML and opens (DS5 5-mode)");
        // Tilted right stick before 60ms neutral must NOT select or close
        radial.FeedGamepad(Demo.Raw!.Value with { RX = 245, RY = 128 }, 1000);
        Check(radial.IsOpen && !radial.StickArmed && radial.PreviewMode == OutputMode.XInput, "radial ignores tilted right stick before neutral");
        // Hold neutral 60ms to arm right stick
        radial.FeedGamepad(Demo.Raw!.Value, 1010);
        radial.FeedGamepad(Demo.Raw!.Value, 1075);
        Check(radial.StickArmed, "radial arms right stick after 60ms neutral");
        radial.FeedGamepad(Demo.Raw!.Value with { RX = 128, RY = 10 }, 1085); // Up -> Xbox (-90°)
        Check(radial.PreviewMode == OutputMode.XInput, "radial DS5 right stick up selects XInput");
        radial.FeedGamepad(Demo.Raw!.Value with { RX = 245, RY = 92 }, 1095); // Upper-right -> Direct (-18°)
        Check(radial.PreviewMode == OutputMode.Direct, "radial DS5 right stick upper-right selects Direct");
        radial.FeedGamepad(Demo.Raw!.Value with { RX = 200, RY = 230 }, 1105); // Lower-right -> DS5 (54°)
        Check(radial.PreviewMode == OutputMode.DS5, "radial DS5 right stick lower-right selects DS5");
        radial.FeedGamepad(Demo.Raw!.Value with { RX = 50, RY = 230 }, 1115); // Lower-left -> Keyboard (126°)
        Check(radial.PreviewMode == OutputMode.Keyboard, "radial DS5 right stick lower-left selects Keyboard");
        radial.FeedGamepad(Demo.Raw!.Value with { RX = 10, RY = 92 }, 1125); // Upper-left -> DS4 (-162°)
        Check(radial.PreviewMode == OutputMode.DS4, "radial DS5 right stick upper-left selects DS4");
        radial.Close();
        Check(!radial.IsOpen, "radial overlay close (DS5)");

        // Next test 5-mode regular pentagon for DualSense Edge (Right Stick)
        ToggleRadialOverlay(fromGamepad: false);
        await Task.Delay(180);
        Check(radial.IsOpen, "radial overlay open (DSE 5-mode)");
        radial.Open("DualSense Edge", OutputMode.XInput, "艾尔登法环", false, false, true, 80, fromGamepad: true, epoch: 11);
        radial.FeedGamepad(Demo.Raw!.Value, 2000);
        radial.FeedGamepad(Demo.Raw!.Value, 2070);
        radial.FeedGamepad(Demo.Raw!.Value with { RX = 128, RY = 10 }, 2080); // Up -> Xbox (-90°)
        Check(radial.PreviewMode == OutputMode.XInput, "radial DSE right stick up selects XInput");
        radial.FeedGamepad(Demo.Raw!.Value with { RX = 200, RY = 230 }, 2090); // Lower-right -> DS5 (54°)
        Check(radial.PreviewMode == OutputMode.DS5, "radial DSE right stick lower-right selects DS5");
        radial.FeedGamepad(Demo.Raw!.Value with { RX = 50, RY = 230 }, 2100); // Lower-left -> Keyboard (126°)
        Check(radial.PreviewMode == OutputMode.Keyboard, "radial DSE right stick lower-left selects Keyboard");
        ToggleRadialOverlay(fromGamepad: false);
        Check(!radial.IsOpen, "radial overlay close (DSE)");

        NotifyHud("测试 HUD 胶囊", "DualSense Edge · Xbox 360", modeOverride: OutputMode.XInput);
        await Task.Delay(160);
        Check(hud is { IsVisible: true } && hud.VisualRoot.IsLoaded, "overlay hud cold-start loads XAML and shows (bottom-center)");
        hud?.Hide();
        Check(hud is { IsVisible: false }, "overlay hud hidden");

        // ---- Companion Popout Routes: Mapping, Axes, Feel, Log (Logging Gate) ----
        Mode(OutputMode.XInput);
        OpenCompanion(CompanionRoute.Mapping, toggleIfSame: false);
        Tick();
        await Task.Delay(250);
        Check(Coordinator.IsPrimaryVisible && Coordinator.IsCompanionVisible && companion != null && companion.MappingTiles != null && !logging, "mapping popout materializes tiles without input logging");
        if (companion == null) throw new Exception("companion not materialized");

        OpenCompanion(CompanionRoute.Log, toggleIfSame: false);
        Tick();
        await Task.Delay(160);
        Check(companion.Route == CompanionRoute.SettingsDebug && logging, "log route opens Debug settings and activates input recording");
        Coordinator.CloseCompanion();
        Tick();
        Check(!Coordinator.IsCompanionVisible && !logging, "closing debug settings stops input recording");

        // ---- General Options, 5-Slot Shortcuts & Press-to-Record Dialog ----
        Check(!StartAtLogin && !General.Silent && !StartInTray("--login", false, false) &&
            StartInTray("--login", true, false) && StartInTray("", true, false) &&
            StartInTray("--tray", false, true) && !StartInTray("--restart-admin", true, false), "independent login and tray flags");
        Check(LoginCommand(@"C:\Apps Folder\DualFusion.exe") == "\"C:\\Apps Folder\\DualFusion.exe\" --login", "quoted login command");
        Check(CoreRuntime.IsInstalledAt(@"D:\Custom Dir\DualFusion\DualFusion.exe", @"D:\Custom Dir\DualFusion\", @"C:\Users\Test\AppData\Local\Programs\DualFusion", false, false, false) &&
              !CoreRuntime.IsInstalledAt(@"C:\Users\Test\AppData\Local\Programs\DualFusion\DualFusion.exe", @"D:\Custom Dir\DualFusion", @"C:\Users\Test\AppData\Local\Programs\DualFusion", false, false, false) &&
              !CoreRuntime.IsInstalledAt(@"C:\Users\Test\AppData\Local\Programs\DualFusion\DualFusion.exe", CoreRuntime.RegisteredInstallLocationState.InvalidOrUnreadable, null, @"C:\Users\Test\AppData\Local\Programs\DualFusion", false, false, false) &&
              !CoreRuntime.IsInstalledAt(@"\\server\share\DualFusion\DualFusion.exe", @"\\server\share\DualFusion", @"C:\Users\Test\AppData\Local\Programs\DualFusion", false, false, false),
              "custom install location detection parity");
        Check(Bound(0) && !Bound(1) && General.Bindings[0].ToString() == "Ctrl + Alt + F12", "default global shortcuts");
        Check(ChangeShortcut(1, new(3, 123)) != "" && !Bound(1) && Bound(0), "reject duplicate shortcuts");
        Check(ChangeShortcut(1, new(4, 65)) != "" && ChangeShortcut(1, new(1, 115)) != "" && !Bound(1), "reject unsafe shortcuts");
        Check(ChangeShortcut(4, new(6, 82)) == "" && Bound(4), "custom radial shortcut slot 4");
        Check(new GeneralOptions().RadialTrigger == RadialTrigger.MuteHold && new GeneralOptions().LaunchAnimation, "default radial trigger is MuteHold and launch animation is enabled");
        var roundTrip = GeneralOptions.Parse(System.Text.Json.JsonSerializer.Serialize(General with
        {
            Silent = true,
            HudEnabled = false,
            TrayScroll = false,
            LaunchAnimation = false,
            Language = AppLanguage.EnUs,
            RadialTrigger = RadialTrigger.TouchOptions,
            HudPosition = OverlayPosition.TopRight,
            RadialPosition = OverlayPosition.BottomRight,
            BtIdleDisconnectMinutes = 15,
            BtAntiSniff = false
        }, AppJsonContext.Default.GeneralOptions));
        Check(roundTrip.Silent && !roundTrip.HudEnabled && !roundTrip.TrayScroll && !roundTrip.LaunchAnimation &&
              roundTrip.Language == AppLanguage.EnUs &&
              roundTrip.RadialTrigger == RadialTrigger.TouchOptions &&
              roundTrip.HudPosition == OverlayPosition.TopRight &&
              roundTrip.RadialPosition == OverlayPosition.BottomRight &&
              roundTrip.BtIdleDisconnectMinutes == 15 &&
              !roundTrip.BtAntiSniff &&
              roundTrip.Bindings[4].ToString() == "Ctrl + Shift + R",
              "persist general options, language, launch animation, overlay positions, BT idle disconnect, BT anti-sniff, tray scroll, and 5 shortcuts");
        // Verify OverlayPlacement geometry across all 7 screen anchors
        {
            var area = new Windows.Graphics.RectInt32(0, 0, 1920, 1040);
            var c = OverlayPlacement.Compute(area, 264, 52, OverlayPosition.Center, 20, 48);
            var tl = OverlayPlacement.Compute(area, 264, 52, OverlayPosition.TopLeft, 20, 48);
            var tr = OverlayPlacement.Compute(area, 264, 52, OverlayPosition.TopRight, 20, 48);
            var bl = OverlayPlacement.Compute(area, 264, 52, OverlayPosition.BottomLeft, 20, 48);
            var bc = OverlayPlacement.Compute(area, 264, 52, OverlayPosition.BottomCenter, 20, 48);
            var br = OverlayPlacement.Compute(area, 264, 52, OverlayPosition.BottomRight, 20, 48);
            Check(tl.X == 20 && tl.Y == 20 && tr.X == 1920 - 264 - 20 && tr.Y == 20 &&
                  bl.X == 20 && br.X == tr.X && bc.X == c.X && bc.Y == 1040 - 52 - 48 &&
                  c.X == (1920 - 264) / 2 && c.Y == (1040 - 52) / 2,
                  "overlay placement computes all anchors accurately");
        }
        var legacy4 = GeneralOptions.Parse("{\"Silent\":false,\"Bindings\":[{\"Modifiers\":3,\"Key\":123},{\"Modifiers\":0,\"Key\":0},{\"Modifiers\":0,\"Key\":0},{\"Modifiers\":0,\"Key\":0}]}");
        Check(legacy4.Bindings.Length == 5 && legacy4.Bindings[0].Key == 123 && legacy4.TrayScroll && legacy4.BtAntiSniff && legacy4.Language == AppLanguage.System, "legacy 4-slot general.json migration");
        var appDefault = new Appearance();
        Check(appDefault.FollowSystem && appDefault.Glass == GlassLevel.Solid, "appearance defaults to FollowSystem and Solid");
        var appParsed = Appearance.Parse("{\"Layout\":1,\"PointerLight\":true,\"Glass\":0}");
        Check(appParsed.Layout == PanelLayout.Standard && !appParsed.PointerLight && appParsed.Glass == GlassLevel.Ultra, "appearance legacy Layout & PointerLight retirement");
        Check(ChangeShortcut(4, default) == "" && !Bound(4), "unbind shortcut");

        // ---- Settings Popout Navigation (General / Drivers / About) ----
        Click(quickView.SettingsBtn); await Task.Delay(200);
        Check(companion.Route == CompanionRoute.SettingsGeneral && companion.BindingButtons.All(b => b.ActualHeight >= 32), "gear opens settings popout");
        var backKey = companion.BackBtn.KeyboardAccelerators.Single();
        Check(backKey.Key == Windows.System.VirtualKey.Left && backKey.Modifiers == Windows.System.VirtualKeyModifiers.Menu, "Alt+Left back accelerator on companion");
        companion.LoginToggle!.IsOn = true; Check(StartAtLogin && !General.Silent, "login toggle independent");
        companion.SilentToggle!.IsOn = true; companion.LoginToggle.IsOn = false;
        Check(!StartAtLogin && General.Silent, "silent toggle independent");
        companion.SilentToggle.IsOn = false;

        var pickerDialog = companion.ShortcutDialog(0);
        var opened = pickerDialog.ShowAsync();
        try
        {
            await Capture(pickerDialog, "shortcut");
            Check(pickerDialog.IsPrimaryButtonEnabled && pickerDialog.IsSecondaryButtonEnabled, "hotkey recorder dialog");
            var dlgRecBtn = (pickerDialog.Content as StackPanel)?.Children.OfType<Button>().FirstOrDefault();
            Check(dlgRecBtn != null, "hotkey recorder dialog exposes recorder button");
            Click(dlgRecBtn!);
            for (int w = 0; w < 100 && !Engine.IsKeyboardCaptureActive; w++) await Task.Delay(15);
            Check(Engine.IsKeyboardCaptureActive, "hotkey recorder dialog enters Engine.IsKeyboardCaptureActive when recording");
        }
        finally
        {
            pickerDialog.Hide();
            await opened;
        }
        Check(!Engine.IsKeyboardCaptureActive, "hotkey recorder dialog releases Engine.IsKeyboardCaptureActive on close");
        Click(companion.BackBtn); await Task.Delay(150);
        Check(!Coordinator.IsCompanionVisible, "back closes companion popout");

        // ---- Permissions & ProtocolTheme ----
        Check(ParsePermission("ask-admin") == true && ParsePermission("standard") == false && ParsePermission("unexpected") == null, "startup preference validation");
        Check(!AutoRequest(null, false, false) && AutoRequest(true, false, false) && !AutoRequest(true, true, false) && !AutoRequest(true, false, true) && !AutoRequest(true, false, false, packaged: true), "admin startup guard");
        // Verify independent USB vs Bluetooth transport mode storage on Edited profile.
        Mode(OutputMode.Direct, bluetoothOverride: false);
        Mode(OutputMode.DS5, bluetoothOverride: true);
        Check(Edited.Mode == OutputMode.Direct && Edited.BluetoothMode == OutputMode.DS5 &&
              Edited.ModeFor(false) == OutputMode.Direct && Edited.ModeFor(true) == OutputMode.DS5, "independent USB and Bluetooth output modes");
        Mode(OutputMode.XInput, bluetoothOverride: false);
        Check(Edited.Mode == OutputMode.XInput && Edited.BluetoothMode == OutputMode.DS5 &&
              Edited.ModeFor(false) == OutputMode.XInput && Edited.ModeFor(true) == OutputMode.DS5, "changing USB mode preserves independent Bluetooth mode");
        Edited.BluetoothMode = null;
        Check(ResumeFlags(false, true, true) == " --permissions --paused" && ResumeFlags(true, false, false) == " --tray", "preserve pause and destination");
        Check(ProtocolTheme.TrayIconName(Demo with { Released = true, ProbedConnected = true }, false) == "DSE-Direct", "DSE direct tray icon state");
        Check(ProtocolTheme.TrayIconName(new Status("DualSense", Note: "直连") { Released = true, ProbedConnected = true }, false) == "Direct", "DS5 connected direct tray icon state");
        Check(ProtocolTheme.TrayIconName(new Status("", Note: "直连") { Released = true, ProbedConnected = false }, false) == "Waiting", "unplugged direct shows Waiting tray icon");
        Check(ProtocolTheme.TrayIconName(Demo, true) == "Paused", "paused tray icon state");

        // ---- Bind a sample game so Profiles Popout renders real game entries cleanly ----
        const string sampleGamePath = @"D:\Games\Aurora\Game.exe";
        Reload(Config.Bind(sampleGamePath));
        Check(Edited.Exe == sampleGamePath && Edited.Xbox, "bind new game defaults to Xbox");
        RenameProfile("极光远征");
        Check(Edited.Title == "极光远征", "rename bound game");
        TogglePreviewProfile();
        Check(PreviewingProfile && active == Edited, "preview override activates edited profile");
        TogglePreviewProfile();
        Check(!PreviewingProfile, "stop preview override");
        // B1 regression: previewing profile -> tray lost -> restore fails -> minimize via hideButton -> preview ends & active profile restores
        TogglePreviewProfile();
        Check(PreviewingProfile && active == Edited, "preview override re-activated before trayless minimize check");
        shell!.OverrideHasTrayForTesting(false, () => false);
        Click(quickView.HideButtonForSmoke);
        Check(Coordinator.IsPrimaryMinimized && !Coordinator.IsPrimaryActiveVisible && !PreviewingProfile && active == Config.Profiles[0],
            "minimizing without tray runs GroupDismissing, ends preview profile, and restores active profile");
        shell.OverrideHasTrayForTesting(true, null);
        ShowQuick();
        await Task.Delay(80);
        Check(Coordinator.IsPrimaryActiveVisible && !PreviewingProfile && active == Config.Profiles[0],
            "restoring primary after trayless preview-minimize keeps preview disabled and active profile intact");
        Select(0);

        // ---- Theme Loop: Dark & Light Visual Captures for Tray-First Primary + All Companion Popouts ----
        foreach (bool isDark in new[] { false, true })
        {
            SetTheme(isDark, false); Tick();
            Mode(OutputMode.XInput); Save();
            var demoInput = Demo with
            {
                Mode = OutputMode.XInput,
                Xbox = true,
                Managed = true,
                Note = "XInput · 已连接",
                Raw = Demo.Raw!.Value with { LX = 39, LY = 60, RX = 222, RY = 158, LT = 87, RT = 198, Battery = 78, Bits = (1 << 1) | (1 << 7) | (1 << 10) | (1 << 14) | (1 << 15) | (1 << 21) }
            };

            // Primary Tray Popover (DSE 5-mode Virtual XInput — resting rail hidden!)
            ShowQuick();
            quickView.SetRailRevealForTesting(false);
            quickView.Render(demoInput, "");
            Check(quickView.RailCount == 5 && !quickView.IsRailVisible && quickView.RailTranslation.X > 5f, "DSE primary vertical rail hidden at rest with facade translation");
            await Capture(quickView, "tray-primary" + (isDark ? "-dark" : ""));

            if (isDark)
            {
                // Hover/Scroll reveals labeled protocol rail + directional 52% progressive fill across Output Orb
                quickView.SetRailRevealForTesting(true);
                StepModeCandidate(OutputMode.Keyboard, +1, fromTray: false);
                quickView.Render(demoInput, "");
                quickView.RefreshCandidateVisuals(progressOverrideForTesting: 0.52);
                Check(ModeCandidate.Active && quickView.IsRailVisible && quickView.RailTranslation.X == 0f, "1.0s candidate reveals labeled rail via facade Opacity+Translation without conflict");
                await Capture(quickView, "tray-candidate-dark");
                quickView.SetRailRevealForTesting(false);
                CancelModeCandidate();
                Check(!ModeCandidate.Active && !quickView.IsRailVisible && quickView.RailTranslation.X > 5f, "cancel restores clean resting orb and rail translation");
            }

            // Companion: Per-Game Auto-Profiles Popout
            OpenCompanion(CompanionRoute.Profiles, toggleIfSame: false);
            companion.Render(demoInput, "");
            await Capture(companion, "companion-profiles" + (isDark ? "-dark" : ""));

            // Companion: Mapping Popout (clean + B-tier dirty footer check)
            OpenCompanion(CompanionRoute.Mapping, toggleIfSame: false);
            companion.Render(demoInput, "");
            await Capture(companion, "companion-mapping" + (isDark ? "-dark" : ""));
            if (isDark)
            {
                Draft.Working.Left = 18;
                companion.MarkDraftDirty();
                Check(Draft.IsDirty && companion.SaveDraftBtn.Visibility == Visibility.Visible, "B-tier draft shows explicit Save/Cancel footer");
                await Capture(companion, "companion-mapping-dirty-dark");
                DiscardDraft();
                Check(!Draft.IsDirty && Edited.Left == 8, "discard restores clean draft without touching committed profile");
            }

            // Companion: Axes & Live Curve Popout
            OpenCompanion(CompanionRoute.Axes, toggleIfSame: false);
            companion.Render(demoInput, "");
            Check(companion.AxisView is { Live: true }, "live axis preview in companion");
            if (isDark) await Capture(companion, "companion-axes-dark");

            // Companion: Advanced Feel Popout
            OpenCompanion(CompanionRoute.Feel, toggleIfSame: false);
            companion.Render(demoInput, "");
            if (isDark) await Capture(companion, "companion-feel-dark");

            // Companion: Settings Popouts (All 5 Win11 Flat Zero-Scroll Tabs: 通用 / 外观 / 驱动 / 调试 / 关于)
            OpenCompanion(CompanionRoute.SettingsGeneral, toggleIfSame: false);
            await Task.Delay(60);
            Check(companion.TrayScrollToggle != null && companion.BtIdleChoice != null && companion.BtAntiSniffToggle != null && companion.BtAntiSniffToggle.IsOn == General.BtAntiSniff,
                  "tray scroll toggle, BT idle auto-off picker, and BT anti-sniff toggle present in General settings");
            companion.BtAntiSniffToggle!.IsOn = false;
            Check(!General.BtAntiSniff, "General BtAntiSniff toggle disables anti-sniff keepalive");
            companion.BtAntiSniffToggle.IsOn = true;
            Check(General.BtAntiSniff, "General BtAntiSniff toggle re-enables anti-sniff keepalive");
            Check(companion.SettingsScrollableHeight <= 1.0, $"General settings zero-scroll (actual={companion.SettingsScrollableHeight:F1})");
            await Capture(companion, "companion-settings-general" + (isDark ? "-dark" : ""));

            OpenCompanion(CompanionRoute.SettingsAppearance, toggleIfSame: false);
            await Task.Delay(60);
            Check(companion.HudPositionChoice != null && companion.RadialPositionChoice != null && companion.LaunchAnimToggle != null, "overlay position pickers and launch animation toggle present in Appearance settings");
            Check(companion.SettingsScrollableHeight <= 1.0, $"Appearance settings zero-scroll (actual={companion.SettingsScrollableHeight:F1})");
            if (isDark) await Capture(companion, "companion-settings-appearance-dark");

            OpenCompanion(CompanionRoute.SettingsDrivers, toggleIfSame: false);
            await Task.Delay(60);
            Check(companion.SettingsScrollableHeight <= 1.0, $"Drivers settings zero-scroll (actual={companion.SettingsScrollableHeight:F1})");
            await Capture(companion, "companion-settings-drivers" + (isDark ? "-dark" : ""));

            if (isDark)
            {
                OpenCompanion(CompanionRoute.SettingsDebug, toggleIfSame: false);
                await Task.Delay(80);
                Check(logging, "Debug settings activates embedded input logging");
                await Capture(companion, "companion-settings-debug-dark");

                OpenCompanion(CompanionRoute.SettingsAbout, toggleIfSame: false);
                await Task.Delay(60);
                Check(companion.SettingsScrollableHeight <= 1.0, $"About settings zero-scroll (actual={companion.SettingsScrollableHeight:F1})");
                await Capture(companion, "companion-settings-about-dark");
            }
            Coordinator.CloseCompanion();

            // Direct mode on Primary Tray Popover (frameless 2-row audio + vibration icon + mic icon + toggleable 跟随系统 + inline 1000Hz)
            Mode(OutputMode.Direct); Save();
            quickView.SetAudioHealthForTesting(new AudioHealth(
                Found: true, HasRender: true, HasCapture: true,
                Channels: 4, ChannelMask: 0x33u, Quadraphonic: true,
                VolumePercent: 85, RenderMuted: false, MicMuted: false,
                DefaultRenderHijacked: false, DefaultCaptureHijacked: false,
                DeviceName: "DualSense Wireless Controller",
                RenderState: EndpointState.Unique, CaptureState: EndpointState.Unique,
                VolumeValid: true, MicMuteValid: true));
            quickView.Render(new Status("DualSense", "直连", Rate: 250)
            {
                Released = true,
                ProbedConnected = true,
                PassiveFresh = true,
                PassiveFull = true,
                PassiveBattery = 78
            }, "");
            await Capture(quickView, "tray-direct" + (isDark ? "-dark" : ""));
            if (isDark)
            {
                quickView.SetAudioHealthForTesting(new AudioHealth(
                    Found: false, HasRender: false, HasCapture: false,
                    Channels: 0, ChannelMask: 0, Quadraphonic: false,
                    VolumePercent: 0, RenderMuted: false, MicMuted: false,
                    DefaultRenderHijacked: false, DefaultCaptureHijacked: false,
                    DeviceName: ""));
                quickView.Render(new Status("DualSense", "直连", Rate: 250)
                {
                    Released = true,
                    ProbedConnected = true,
                    ProbedBluetooth = true,
                    PassiveFresh = true,
                    PassiveFull = true,
                    PassiveBattery = 78
                }, "");
                await Capture(quickView, "tray-direct-bt-dark");
            }

            // Scheme B: Radial Wheel Overlay capture (dark & light)
            radial!.Open(demoInput.Model, OutputMode.XInput, "极光远征", false, false, true, 80, fromGamepad: false, epoch: 20, battery: 78, charging: false);
            await Capture(radial.VisualRoot, "radial-wheel" + (isDark ? "-dark" : ""));
            radial.Close();

            // Win11 Bottom-Center OSD Toast capture (explicit target mode color!)
            hud!.Show("极光远征 · Xbox 360", "切换已生效", demoInput.Model, OutputMode.XInput, paused: false, waiting: false, direct: false, durationMs: 4000);
            await Capture(hud.VisualRoot, "overlay-hud" + (isDark ? "-dark" : ""));
            hud.Hide();

            if (isDark)
            {
                // Standard DS5 connected -> unified 5-mode labeled rail (Xbox / 直连 / DS5 / 键盘 / DS4) + inline 1000Hz overclock
                Mode(OutputMode.XInput); Save();
                var ds5Input = demoInput with { Model = "DualSense", Rate = 250 };
                quickView.SetRailRevealForTesting(true);
                quickView.Render(ds5Input, "");
                Check(quickView.RailCount == 5 && quickView.IsRailVisible, "DS5 primary labeled protocol rail has 5 nodes on hover");
                await Capture(quickView, "tray-primary-ds5-dark");
                quickView.SetRailRevealForTesting(false);

                radial!.Open("DualSense", OutputMode.Direct, "极光远征", false, false, false, 85, fromGamepad: false, epoch: 21);
                await Capture(radial.VisualRoot, "radial-ds5-dark");
                radial.Close();

                // DS4 state
                Mode(OutputMode.DS4); Save();
                quickView.Render(demoInput with { Mode = OutputMode.DS4, Xbox = false, Note = "DS4 · 已连接" }, "");
                await Capture(quickView, "tray-ds4-dark");

                // Keyboard state (Primary + Keyboard Mapping Popout + real Flyout Win / Alt+Tab / ModifierBar & capture guard)
                static async Task WaitUntilAsync(Func<bool> predicate, string label, int timeoutMs = 1500)
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    while (!predicate() && sw.ElapsedMilliseconds < timeoutMs)
                        await Task.Delay(15);
                    if (!predicate())
                        throw new TimeoutException($"Timed out waiting for {label} after {timeoutMs}ms");
                }
                static async Task ShowFlyoutAsync(Flyout flyout, FrameworkElement anchor, string label)
                {
                    var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    EventHandler<object>? onOpen = null;
                    onOpen = (_, _) => tcs.TrySetResult();
                    flyout.Opened += onOpen;
                    try
                    {
                        flyout.ShowAt(anchor);
                        await tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(1500));
                    }
                    catch (TimeoutException)
                    {
                        throw new TimeoutException($"Timed out waiting for {label} Opened");
                    }
                    finally
                    {
                        flyout.Opened -= onOpen;
                    }
                }
                static async Task HideFlyoutAsync(Flyout flyout, string label)
                {
                    if (!flyout.IsOpen) return;
                    var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    EventHandler<object>? onClose = null;
                    onClose = (_, _) => tcs.TrySetResult();
                    flyout.Closed += onClose;
                    try
                    {
                        flyout.Hide();
                        await tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(1500));
                    }
                    catch (TimeoutException)
                    {
                        throw new TimeoutException($"Timed out waiting for {label} Closed");
                    }
                    finally
                    {
                        flyout.Closed -= onClose;
                    }
                }
                static void ToggleClick(Microsoft.UI.Xaml.Controls.Primitives.ToggleButton toggle)
                {
                    var peer = new Microsoft.UI.Xaml.Automation.Peers.ToggleButtonAutomationPeer(toggle);
                    ((Microsoft.UI.Xaml.Automation.Provider.IToggleProvider)peer).Toggle();
                }

                var savedKbKeys = (int[])Edited.KeyboardKeys.Clone();
                try
                {
                    Mode(OutputMode.Keyboard);
                    Edited.KeyboardKeys[8] = 91;                           // Create -> Win
                    Edited.KeyboardKeys[10] = KeyboardOutput.PresetAltTab; // L1 -> Alt+Tab
                    Save();
                    Draft.Bind(Edited);
                    quickView.Render(demoInput with { Mode = OutputMode.Keyboard, Xbox = false, Note = "键盘" }, "");
                    await Capture(quickView, "tray-keyboard-dark");
                    OpenCompanion(CompanionRoute.KeyboardMapping, toggleIfSame: false);
                    await Task.Delay(80);
                    Check(HotkeyBox.NormalizeVirtualKey(Windows.System.VirtualKey.LeftWindows) == 91 &&
                          HotkeyBox.NormalizeVirtualKey(Windows.System.VirtualKey.RightWindows) == 91,
                          "HotkeyBox normalizes Left/Right Windows keys to VK_LWIN (91)");
                    {
                        var rows = companion.MappingTiles?.Children.OfType<Grid>().ToArray() ?? [];
                        var createBtn = rows.Length > 8 ? rows[8].Children.OfType<Button>().FirstOrDefault() : null;
                        var l1Btn = rows.Length > 10 ? rows[10].Children.OfType<Button>().FirstOrDefault() : null;
                        string createText = (createBtn?.Content as TextBlock)?.Text ?? "";
                        string l1Text = (l1Btn?.Content as TextBlock)?.Text ?? "";
                        Check(createText == "Win" && l1Text == "Alt+Tab",
                              $"KeyboardMapping displays seeded Create='Win' and L1='Alt+Tab' (got '{createText}', '{l1Text}')");

                        var l1Flyout = l1Btn?.Flyout as Flyout;
                        Check(l1Btn != null && l1Flyout != null, "KeyboardMapping L1 keycap exposes picker Flyout");
                        try
                        {
                            await ShowFlyoutAsync(l1Flyout!, l1Btn!, "KeyboardMapping L1 Flyout");
                            var flyoutStack = l1Flyout!.Content as StackPanel;
                            var capBtn = flyoutStack?.Children.OfType<Button>().FirstOrDefault();
                            var grids = flyoutStack?.Children.OfType<Grid>().ToArray() ?? [];
                            var presetGrid = grids.Length > 0 ? grids[0] : null;
                            var modRoot = grids.Length > 1 ? grids[1] : null;
                            var modPills = modRoot?.Children.OfType<Grid>().FirstOrDefault()?.Children.OfType<Microsoft.UI.Xaml.Controls.Primitives.ToggleButton>().ToArray() ?? [];
                            var keyScroll = flyoutStack?.Children.OfType<ScrollViewer>().FirstOrDefault();
                            var keyGrid = keyScroll?.Content as Grid;

                            bool hasPresetsAndWin = presetGrid != null &&
                                presetGrid.Children.OfType<Button>().Any(b => b.Tag is int code && code == KeyboardOutput.PresetAltTab) &&
                                presetGrid.Children.OfType<Button>().Any(b => b.Tag is int code && code == KeyboardOutput.PresetWinTab) &&
                                keyGrid != null &&
                                keyGrid.Children.OfType<Button>().Any(b => b.Tag is int vk && vk == 91);
                            Check(capBtn != null && hasPresetsAndWin && modPills.Length == 4,
                                  "KeyboardMapping Flyout exposes capture button, Alt+Tab/Win+Tab presets, 4 real modifier toggles, and scrollable Win key grid");

                            // Real ModifierBar state synced from L1 = Alt+Tab: only Alt (index 2) is checked
                            Check(modPills[0].IsChecked != true && modPills[1].IsChecked != true &&
                                  modPills[2].IsChecked == true && modPills[3].IsChecked != true,
                                  "KeyboardMapping real ModifierBar syncs Alt toggle from existing Alt+Tab binding");

                            // Toggle Alt OFF, Win ON, and click real Tab (9) tile -> commits Win+Tab to Draft.Working
                            ToggleClick(modPills[2]); // Alt OFF
                            ToggleClick(modPills[3]); // Win ON
                            var tabTile = keyGrid!.Children.OfType<Button>().First(b => b.Tag is int vk && vk == 9);
                            var closeTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                            EventHandler<object>? onPickClose = null;
                            onPickClose = (_, _) => closeTcs.TrySetResult();
                            l1Flyout.Closed += onPickClose;
                            try
                            {
                                Click(tabTile);
                                await closeTcs.Task.WaitAsync(TimeSpan.FromMilliseconds(1500));
                            }
                            catch (TimeoutException)
                            {
                                throw new TimeoutException("Timed out waiting for KeyboardMapping Flyout close after clicking Tab tile");
                            }
                            finally
                            {
                                l1Flyout.Closed -= onPickClose;
                            }
                            Check(Draft.Working.KeyboardKeys[10] == KeyboardOutput.PresetWinTab,
                                  "Clicking real ModifierBar Win + Tab tile binds Win+Tab to Draft.Working");

                            // Mutate Draft.Working.KeyboardKeys[10] to a DIFFERENT combo while closed, then reopen to prove SetFromCode actually resyncs!
                            Draft.Working.KeyboardKeys[10] = KeyboardOutput.Pack(27, ctrl: true, shift: true); // Ctrl+Shift+Esc
                            await ShowFlyoutAsync(l1Flyout, l1Btn!, "KeyboardMapping L1 Flyout reopen");
                            Check(modPills[0].IsChecked == true && modPills[1].IsChecked == true &&
                                  modPills[2].IsChecked != true && modPills[3].IsChecked != true,
                                  "Reopening KeyboardMapping Flyout resyncs real ModifierBar from Ctrl+Shift+Esc (Ctrl+Shift ON, Alt+Win OFF)");
                            Click(capBtn!);
                            await WaitUntilAsync(() => Engine.IsKeyboardCaptureActive, "KeyboardMapping capture active");
                            bool capGuardEntered = Engine.IsKeyboardCaptureActive;
                            await HideFlyoutAsync(l1Flyout, "KeyboardMapping L1 Flyout");
                            await WaitUntilAsync(() => !Engine.IsKeyboardCaptureActive, "KeyboardMapping capture released");
                            bool capGuardReleased = !Engine.IsKeyboardCaptureActive;
                            Check(capGuardEntered && capGuardReleased,
                                  "KeyboardMapping capture button enters Engine.IsKeyboardCaptureActive and releases cleanly on Flyout close");
                        }
                        finally
                        {
                            await HideFlyoutAsync(l1Flyout!, "KeyboardMapping L1 Flyout cleanup");
                        }
                    }
                    await Capture(companion, "companion-keyboard-dark");
                    DiscardDraft();
                    Coordinator.CloseCompanion();

                    // Also exercise real KeyPicker Hybrid tab Flyout (Mapping mode) for Win / Alt+Tab / ModifierBar / capture guard
                    Mode(OutputMode.XInput);
                    Save();
                    Draft.Bind(Edited);
                    OpenCompanion(CompanionRoute.Mapping, toggleIfSame: false);
                    await Task.Delay(80);
                    var mapRow = companion.MappingTiles?.Children.OfType<Grid>().FirstOrDefault();
                    var mapBtn = mapRow?.Children.OfType<Button>().FirstOrDefault();
                    var mapFlyout = mapBtn?.Flyout as Flyout;
                    Check(mapBtn != null && mapFlyout != null, "Mapping KeyPicker exposes Flyout");
                    try
                    {
                        await ShowFlyoutAsync(mapFlyout!, mapBtn!, "KeyPicker Flyout");
                        var rootStack = mapFlyout!.Content as StackPanel;
                        var topBar = rootStack?.Children.OfType<Grid>().FirstOrDefault();
                        var tabBtns = topBar?.Children.OfType<StackPanel>().FirstOrDefault()?.Children.OfType<Microsoft.UI.Xaml.Controls.Primitives.ToggleButton>().ToArray() ?? [];
                        var kbdTab = tabBtns.FirstOrDefault(t => Equals(t.Tag, "tab-kbd"));
                        Check(tabBtns.Length == 3 && tabBtns.Any(t => Equals(t.Tag, "tab-pad")) &&
                              tabBtns.Any(t => Equals(t.Tag, "tab-combo")) && kbdTab != null,
                              "KeyPicker exposes Pad, Combo, and Key tabs");
                        ToggleClick(kbdTab!); // switch to Key/Mouse tab via stable Tag
                        await Task.Delay(30);
                        var hybridStack = rootStack?.Children.OfType<StackPanel>().FirstOrDefault(sp => Equals(sp.Tag, "panel-kbd"));
                        var hCapBtn = hybridStack?.Children.OfType<Button>().FirstOrDefault();
                        var hGrids = hybridStack?.Children.OfType<Grid>().ToArray() ?? [];
                        var hPresetGrid = hGrids.Length > 0 ? hGrids[0] : null;
                        var hModPills = hGrids.Length > 1 ? hGrids[1].Children.OfType<Grid>().FirstOrDefault()?.Children.OfType<Microsoft.UI.Xaml.Controls.Primitives.ToggleButton>().ToArray() ?? [] : [];
                        var hQuickGrid = hGrids.Length > 2 ? hGrids[2] : null;
                        bool hHasWinAndAltTab = hPresetGrid != null &&
                            hPresetGrid.Children.OfType<Button>().Any(b => b.Tag is int c && c == KeyboardOutput.PresetAltTab) &&
                            hQuickGrid != null &&
                            hQuickGrid.Children.OfType<Button>().Any(b => b.Tag is int v && v == 91) &&
                            hModPills.Length == 4;
                        Check(hCapBtn != null && hHasWinAndAltTab,
                              "KeyPicker Hybrid tab exposes capture button, Alt+Tab preset, 4 modifier toggles, and Win tile");
                        Click(hCapBtn!);
                        await WaitUntilAsync(() => Engine.IsKeyboardCaptureActive, "KeyPicker capture active");
                        bool hCapEntered = Engine.IsKeyboardCaptureActive;
                        await HideFlyoutAsync(mapFlyout, "KeyPicker Flyout");
                        await WaitUntilAsync(() => !Engine.IsKeyboardCaptureActive, "KeyPicker capture released");
                        Check(hCapEntered && !Engine.IsKeyboardCaptureActive,
                              "KeyPicker Hybrid capture button enters and releases Engine.IsKeyboardCaptureActive cleanly");
                    }
                    finally
                    {
                        await HideFlyoutAsync(mapFlyout!, "KeyPicker Flyout cleanup");
                    }
                    Coordinator.CloseCompanion();
                }
                finally
                {
                    Array.Copy(savedKbKeys, Edited.KeyboardKeys, savedKbKeys.Length);
                    Mode(OutputMode.Keyboard);
                    Save();
                    Draft.Bind(Edited);
                }

                // Paused state (two orbs turn muted gray and pull apart cleanly; Direct preserves hollow ring + center dot!)
                Paused = true;
                Mode(OutputMode.XInput); Save();
                quickView.Render(demoInput, "");
                await Task.Delay(40);
                await Capture(quickView, "tray-paused-dark");
                Mode(OutputMode.Direct); Save();
                quickView.Render(new Status("DualSense", "直连", Rate: 250) { Released = true, ProbedConnected = true, PassiveBattery = 78 }, "");
                await Task.Delay(40);
                await Capture(quickView, "tray-paused-direct-dark");
                Paused = false;

                // Waiting state
                Mode(OutputMode.Direct); Save();
                quickView.Render(new Status("", "等待 DualSense 接入"), "");
                await Capture(quickView, "tray-waiting-dark");
            }
        }

        // ---- Main Flyout live Rumble & Touchpad 3-state toggle sync (must preserve dirty B-tier draft & Swipes round-trip) ----
        Mode(OutputMode.XInput);
        OpenCompanion(CompanionRoute.Feel, toggleIfSame: false);
        await Task.Delay(80);
        quickView.RumbleSlider.Value = 57;
        Check(Edited.Rumble == 57, "primary rumble live sync");
        int origLeftDz = Edited.Left;
        Draft.Working.Left = 17;
        quickView.TouchMouseToggle.IsOn = true;
        await Task.Delay(40);
        Check(Edited.TouchMouse && Draft.Working.TouchMouse && Draft.Working.Left == 17 && Draft.IsDirty,
              "primary touchpad mouse toggle syncs live without clobbering dirty draft");
        quickView.TouchMouseToggle.IsOn = false;
        await Task.Delay(40);
        Check(!Edited.TouchMouse && Draft.Working.Left == 17 && Draft.IsDirty,
              "primary touchpad mouse toggle off preserves dirty draft");
        DiscardDraft();
        Check(Edited.Left == origLeftDz && !Draft.IsDirty, "discard restores clean draft after touch toggle");

        // Verify Swipes -> Off -> On restores 4-Way Swipes, and disabling Swipes via Mapping SaveDraft returns toggle to Mouse
        Edited.TouchMouse = false;
        Edited.TouchSwipe = true;
        Draft.SyncTouchToggleFrom(Edited);
        quickView.Sync();
        await Task.Delay(40);
        Check(quickView.TouchMouseToggle.IsOn, "primary touchpad toggle reflects active 4-Way Swipes");
        quickView.TouchMouseToggle.IsOn = false;
        await Task.Delay(40);
        Check(!Edited.TouchSwipe && !Edited.TouchMouse, "primary touchpad toggle off disables active 4-Way Swipes");
        quickView.TouchMouseToggle.IsOn = true;
        await Task.Delay(40);
        Check(Edited.TouchSwipe && !Edited.TouchMouse, "primary touchpad toggle back on restores 4-Way Swipes");
        Draft.Bind(Edited);
        Draft.Working.TouchSwipe = false;
        SaveDraft();
        await Task.Delay(40);
        Check(!Edited.TouchSwipe && !Edited.TouchMouse && !quickView.TouchMouseToggle.IsOn,
              "disabling 4-Way Swipes via Mapping SaveDraft turns off primary toggle");
        quickView.TouchMouseToggle.IsOn = true;
        await Task.Delay(40);
        Check(Edited.TouchMouse && !Edited.TouchSwipe,
              "re-enabling primary toggle after disabling Swipes in Mapping switches cleanly to Touchpad Mouse");
        quickView.TouchMouseToggle.IsOn = false;
        await Task.Delay(40);
        Check(!Edited.TouchSwipe && !Edited.TouchMouse, "primary touchpad toggle off cleanup");

        // ---- KeyVisual & Audio PCM ----
        Check(Profile.Targets.Count(key => new KeyVisual(key).SystemGlyph != null) == 16, "Windows controller glyphs");
        Check(Profile.Sources.Concat(Profile.Targets).All(key => new KeyVisual(key).Icon().Children.Count > 0), "every controller key has content");
        Check(SpeakerCheck.Chime().Length > 0 && AudioGuard.BuildQuadHapticPcm().Length > 0, "speaker and 4ch haptic PCM generators");

        // ---- GamePicker with Icons & Launcher Tag ----
        var picker = new GamePicker(Config, sampleGamePath) { XamlRoot = companion.XamlRoot, RequestedTheme = ElementTheme.Dark };
        picker.Populate([
            new(sampleGamePath, "极光远征", true, true),
            new(@"C:\Program Files (x86)\Steam\steam.exe", "Steam", true, false),
            new(@"E:\Games\Rally.exe", "山地拉力", true, false)
        ]);
        var shown = picker.ShowAsync(); await Task.Delay(220);
        Check(picker.Rows.Items.Count == 3, "game picker renders icons and launcher tag");
        picker.Hide(); await shown;

        // ---- Update Release Parser & Debug Bundle ----
        byte[] bytes = [12, 2, 34, 71, 90];
        string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        string assetName = "DualFusion-0.2.0-Setup.exe";
        string Remote(string hash, string repository) => System.Text.Json.JsonSerializer.Serialize(new SmokeReleasePayload(
            tag_name: "v0.2.0", draft: false, prerelease: false,
            assets: [new SmokeReleaseAsset(name: assetName, size: bytes.Length, digest: "sha256:" + hash, browser_download_url: repository + "/releases/download/v0.2.0/" + assetName)]),
            AppJsonContext.Default.SmokeReleasePayload);
        var rel = Release.Parse(Remote(digest, Dashboard.Repository), new BuildId(new Version(0, 1, 0)))!;
        Check(rel.Version == new BuildId(new Version(0, 2, 0)), "update release parser");
        Check(Release.Client.Timeout == System.Threading.Timeout.InfiniteTimeSpan &&
              UpdateRound.IsAllowedHost("github.com") &&
              UpdateRound.IsAllowedHost("release-assets.githubusercontent.com") &&
              UpdateRound.IsAllowedHost("github-releases.githubusercontent.com") &&
              UpdateRound.IsAllowedHost("cdn.gh-proxy.org", "gh-proxy.org") &&
              !UpdateRound.IsAllowedHost("example.com", "gh-proxy.org"), "update client timeout and redirect host allowlist");
        Check(MirrorUrl.Normalize("gh-proxy.org") == "https://gh-proxy.org/" &&
              MirrorUrl.Normalize("https://my.proxy.dev/gh") == "https://my.proxy.dev/gh/" &&
              MirrorUrl.Normalize("https://my.proxy.dev/?u={url}") == "https://my.proxy.dev/?u={url}" &&
              MirrorUrl.Normalize("http://insecure.example.com/") == null &&
              MirrorUrl.DownloadRoutes(new UpdateOptions(), rel.Url).Length == 3 &&
              MirrorUrl.DownloadRoutes(new UpdateOptions(Mirror: MirrorMode.Direct), rel.Url).Length == 1 &&
              MirrorUrl.DownloadRoutes(new UpdateOptions(Mirror: MirrorMode.Custom, CustomMirror: "https://my.proxy.dev/"), rel.Url)[0].Url.Host == "my.proxy.dev",
              "github mirror normalization and fallback routes");
        long lastProg = -1;
        using (var srcMs = new MemoryStream(bytes))
        using (var dstMs = new MemoryStream())
            await rel.VerifyCopy(srcMs, dstMs, System.Threading.CancellationToken.None, (got, _) => lastProg = got);
        Check(lastProg == bytes.Length, "update download progress callback");
        var radialIconView = KeyVisual.RadialWheelIcon(14);
        Check(radialIconView.Child is PathIcon pi && pi.Data != null && !pi.Data.Bounds.IsEmpty, "custom radial wheel vector icon");
        var fixture = Directory.CreateDirectory(FileInApp("support-" + Guid.NewGuid().ToString("N"))).FullName;
        var reportSnap = companion.Snapshot(true, false);
        string bundle = await Task.Run(() => reportSnap.Export(fixture, fixture, false));
        Check(File.Exists(bundle), "debug report export");

        // ---- Live English (en-US) i18n Switch, Zero-Scroll Settings & Visual Captures ----
        SetTheme(true, false);
        SaveGeneral(General with { Language = AppLanguage.EnUs });
        await Task.Delay(120);
        Check(L.IsEnglish && ProtocolTheme.OutputFullName(OutputMode.Direct) == "Direct" && Profile.Targets[0] == "None", "live switch to English (en-US)");
        Check(Profile.Targets.Count(key => new KeyVisual(key).SystemGlyph != null) == 16, "English Windows controller glyphs");
        Check(Profile.Sources.Concat(Profile.Targets).All(key => new KeyVisual(key).Icon().Children.Count > 0), "English controller keys all render icons");

        Mode(OutputMode.XInput); Save();
        var enDemoInput = Demo with
        {
            Mode = OutputMode.XInput,
            Xbox = true,
            Managed = true,
            Note = "XInput · Connected",
            Raw = Demo.Raw!.Value with { LX = 39, LY = 60, RX = 222, RY = 158, LT = 87, RT = 198, Battery = 78 }
        };
        ShowQuick();
        quickView.SetRailRevealForTesting(false);
        quickView.Render(enDemoInput, "");
        await Capture(quickView, "tray-primary-en-dark");

        Mode(OutputMode.Direct); Save();
        quickView.Render(new Status("DualSense", "Direct", Rate: 250)
        {
            Released = true,
            ProbedConnected = true,
            PassiveFresh = true,
            PassiveFull = true,
            PassiveBattery = 78
        }, "");
        await Capture(quickView, "tray-direct-en-dark");

        Mode(OutputMode.Keyboard); Save();
        Edited.ApplyDesktopKeyboardPreset();
        quickView.Sync();
        quickView.Render(enDemoInput with { Mode = OutputMode.Keyboard, Xbox = false, Note = "Keyboard" }, "");
        await Capture(quickView, "tray-keyboard-en-dark");

        radial!.Open("DualSense", OutputMode.XInput, "Aurora", false, false, true, 80, fromGamepad: false, epoch: 30);
        await Capture(radial.VisualRoot, "radial-wheel-en-dark");
        radial.Close();

        OpenCompanion(CompanionRoute.SettingsGeneral, toggleIfSame: false);
        await Task.Delay(80);
        Check(companion.LanguageChoice?.SelectedIndex == (int)AppLanguage.EnUs && companion.BtIdleChoice != null, "Language picker shows English and BT idle picker present");
        Check(companion.SettingsScrollableHeight <= 1.0, $"English General settings zero-scroll (actual={companion.SettingsScrollableHeight:F1})");
        await Capture(companion, "companion-settings-general-en-dark");

        SetTheme(false, false);
        companion.BuildEditor();
        await Task.Delay(80);
        Check(companion.SettingsScrollableHeight <= 1.0, $"English Light General settings zero-scroll (actual={companion.SettingsScrollableHeight:F1})");
        await Capture(companion, "companion-settings-general-en-light");
        SetTheme(true, false);
        companion.BuildEditor();
        await Task.Delay(60);

        // Verify opaque Win11 Fluent 2 dropdown surface in both Dark & Light ThemeDictionaries (no transparent bleed)
        var darkDict = (ResourceDictionary)Application.Current.Resources.ThemeDictionaries["Dark"];
        var lightDict = (ResourceDictionary)Application.Current.Resources.ThemeDictionaries["Light"];
        Check(darkDict["ComboBoxDropDownBackground"] is Microsoft.UI.Xaml.Media.SolidColorBrush db && db.Color.A == 255 &&
              lightDict["ComboBoxDropDownBackground"] is Microsoft.UI.Xaml.Media.SolidColorBrush lb && lb.Color.A == 255 &&
              darkDict["MenuFlyoutPresenterBackground"] is Microsoft.UI.Xaml.Media.SolidColorBrush dmb && dmb.Color.A == 255,
              "opaque ComboBox and MenuFlyout dropdown backgrounds in Dark and Light themes");

        OpenCompanion(CompanionRoute.SettingsAppearance, toggleIfSame: false);
        await Task.Delay(80);
        Check(companion.SettingsScrollableHeight <= 1.0, $"English Appearance settings zero-scroll (actual={companion.SettingsScrollableHeight:F1})");
        await Capture(companion, "companion-settings-appearance-en-dark");

        OpenCompanion(CompanionRoute.SettingsDrivers, toggleIfSame: false);
        await Task.Delay(80);
        Check(companion.SettingsScrollableHeight <= 1.0, $"English Drivers settings zero-scroll (actual={companion.SettingsScrollableHeight:F1})");
        await Capture(companion, "companion-settings-drivers-en-dark");

        OpenCompanion(CompanionRoute.SettingsAbout, toggleIfSame: false);
        await Task.Delay(80);
        Check(companion.SettingsScrollableHeight <= 1.0, $"English About settings zero-scroll (actual={companion.SettingsScrollableHeight:F1})");
        await Capture(companion, "companion-settings-about-en-dark");

        // ---- Phase 1: Hardware Precision Telemetry (Zero-Scroll in BOTH zh-CN & en-US + Apply Deadzone) ----
        {
            ActiveTelemetry.Reset();
            long q = System.Diagnostics.Stopwatch.GetTimestamp();
            uint ts = 300_000;
            for (int k = 0; k < 128; k++)
            {
                double a = (k + 0.5) * (Math.PI * 2.0 / 128.0);
                byte lx = (byte)Math.Clamp(Math.Round(127.5 + Math.Cos(a) * 124), 0, 255);
                byte ly = (byte)Math.Clamp(Math.Round(127.5 + Math.Sin(a) * 124), 0, 255);
                byte rx = (byte)Math.Clamp(Math.Round(127.5 + Math.Cos(a) * 127), 0, 255);
                byte ry = (byte)Math.Clamp(Math.Round(127.5 + Math.Sin(a) * 127), 0, 255);
                q += System.Diagnostics.Stopwatch.Frequency / 1000;
                ts += 3000;
                ActiveTelemetry.Record(new Frame(lx, ly, rx, ry, (byte)(k * 2), (byte)(255 - k * 2),
                    k == 127 ? (1 << 1) | (1 << 10) : 0, 12, -8, 85, false, true, false,
                    TouchX: 300 + k * 10, TouchY: 320 + (k % 16) * 20, Finger: 1,
                    SensorTimestamp: ts, Roll: 5, AccelX: 120, AccelY: -64, AccelZ: 8192), q, 36.0);
            }

            // English Telemetry 3-tab zero-scroll check
            OpenCompanion(CompanionRoute.Telemetry, toggleIfSame: false);
            for (int t = 0; t < 3; t++)
            {
                companion.SelectTelemetryTab(t);
                await Task.Delay(90);
                Check(companion.SettingsScrollableHeight <= 1.0, $"English Telemetry tab {t} zero-scroll (actual={companion.SettingsScrollableHeight:F1})");
            }

            // Chinese Telemetry 3-tab zero-scroll check + high-res visual captures
            SaveGeneral(General with { Language = AppLanguage.ZhCn });
            await Task.Delay(90);
            string[] telNames = ["companion-telemetry-sticks-dark", "companion-telemetry-link-dark", "companion-telemetry-inputs-dark"];
            for (int t = 0; t < 3; t++)
            {
                companion.SelectTelemetryTab(t);
                await Task.Delay(90);
                Check(companion.SettingsScrollableHeight <= 1.0, $"Chinese Telemetry tab {t} zero-scroll (actual={companion.SettingsScrollableHeight:F1})");
                await Capture(companion, telNames[t]);
            }

            ApplyRecommendedDeadzones(6, 7);
            Check(Edited.Left == 6 && Edited.Right == 7, "Telemetry ApplyRecommendedDeadzones updates active profile");

            // Bluetooth 33 Hz diagnostic zero-scroll matrix across (zh-CN / en-US) x (Dark / Light) x (0x31 SuspectedSniff / Direct 0x01 Basic) + stale invalidation (M4 + M7)
            var savedThemeDark = dark;
            var btSniffFrame = new Frame(128, 128, 128, 128, 0, 0, 0, 0, 0, 75, false, Full: true, BT: true, SensorTimestamp: 300_000);
            var btBasicFrame = new Frame(128, 128, 128, 128, 0, 0, 0, 0, 0, -1, false, Full: false, BT: true, SensorTimestamp: 0);
            var btCases = new (string Tag, Frame Frame, Status Status, BtPollingIssue Expected)[]
            {
                ("Full0x31-Sniff", btSniffFrame, new Status("DualSense", "DS5 · 已连接", btSniffFrame, default, Rate: 33, Xbox: false, Name: "全局默认", Mode: OutputMode.DS5)
                {
                    Authoritative = true, ProbedConnected = true, ProbedBluetooth = true, DeviceGeneration = 101
                }, BtPollingIssue.SuspectedSniff),
                ("Direct0x01-Basic", btBasicFrame, new Status("DualSense", "直连", null, default, Rate: 33, Xbox: false, Name: "全局默认", Mode: OutputMode.Direct)
                {
                    Authoritative = true, Released = true, ProbedConnected = true, ProbedBluetooth = true, PassiveFresh = true, PassiveReportKnown = true, PassiveFull = false, DeviceGeneration = 102
                }, BtPollingIssue.DirectBasicReport)
            };
            foreach (bool themeDark in new[] { true, false })
            {
                SetTheme(themeDark, false);
                foreach (var lang in new[] { AppLanguage.ZhCn, AppLanguage.EnUs })
                {
                    SaveGeneral(General with { Language = lang });
                    foreach (var bc in btCases)
                    {
                        OpenCompanion(CompanionRoute.Telemetry, toggleIfSame: false);
                        companion.SelectTelemetryTab(1);
                        // Establish device status & DeviceGeneration FIRST, then inject samples bound to that generation (R2-M3).
                        companion.Render(bc.Status, "");
                        ActiveTelemetry.BindDeviceGeneration(bc.Status.DeviceGeneration);
                        long btQ = System.Diagnostics.Stopwatch.GetTimestamp();
                        long step30ms = System.Diagnostics.Stopwatch.Frequency * 30 / 1000;
                        for (int sampleIdx = 0; sampleIdx < 40; sampleIdx++)
                        {
                            btQ += step30ms;
                            ActiveTelemetry.Record(
                                bc.Frame with { SensorTimestamp = bc.Frame.Full ? (uint)(300_000 + sampleIdx * 90_000) : 0u },
                                btQ,
                                bc.Status.Released ? 0.0 : 18.0,
                                deviceGeneration: bc.Status.DeviceGeneration);
                        }
                        quickView.Render(bc.Status, "");
                        companion.Render(bc.Status, "");
                        await Task.Delay(50);
                        var btTelSnap = companion.Telemetry!.LatestSnapshot;
                        Check(btTelSnap.DeviceGeneration == bc.Status.DeviceGeneration &&
                              btTelSnap.TotalSamples == 40 &&
                              btTelSnap.MeasuredHz is >= 30 and <= 36,
                              $"BT 33Hz {bc.Tag} Telemetry snapshot bound to DeviceGeneration with 40 samples & ~33Hz ({lang}-{(themeDark ? "Dark" : "Light")}: gen={btTelSnap.DeviceGeneration}, n={btTelSnap.TotalSamples}, hz={btTelSnap.MeasuredHz})");
                        Check(quickView.ActualWidth >= TrayCoordinator.PrimaryWidthDip - 2.0 &&
                              quickView.ActualWidth <= TrayCoordinator.PrimaryWidthDip + 0.5 &&
                              quickView.ActualHeight >= TrayCoordinator.PrimaryBaseHeightDip - 2.0 &&
                              quickView.ActualHeight <= TrayCoordinator.PrimaryBaseHeightDip + 0.5,
                              $"BT 33Hz {bc.Tag} preserves QuickFlyout 392x496 DIP ({lang}-{(themeDark ? "Dark" : "Light")}: {quickView.ActualWidth:F0}x{quickView.ActualHeight:F0})");
                        Check(companion.SettingsScrollableHeight <= 0.0 &&
                              companion.Telemetry.LastBtIssueForSmoke == bc.Expected &&
                              companion.Telemetry.IsBtDiagVisibleForSmoke,
                              $"BT 33Hz {bc.Tag} Telemetry Tab 1 zero-scroll (overflow=0.0) & guide visible ({lang}-{(themeDark ? "Dark" : "Light")}: overflow={companion.SettingsScrollableHeight:F1})");
                        var btDbgSummary = new DebugReport(bc.Status, Edited.Copy() with { Exe = "" }, 0, 0,
                            false, Manage, Config.Auto, Config.KeepRunning, AlwaysAdmin, false, Triggers,
                            themeDark ? "Dark" : "Light", 1.0, null, null, 0, default, false, General.BtAntiSniff, 14, 1).Summary(Components.Read());
                        Check(btDbgSummary.Contains("33 Hz") && btDbgSummary.Contains(bc.Expected.ToString()),
                              $"DebugReport Summary records BT 33Hz {bc.Tag} telemetry ({lang})");
                    }
                }
            }
            // M4 + R2-M3: Disconnect -> BT reconnect and switch to USB immediately invalidate stale BT 33Hz MeasuredHz & collapse guide button
            var discStatus = new Status("", "等待 DualSense 接入", null, default, Rate: 0, Mode: OutputMode.Direct) { Authoritative = true, Released = true, ProbedConnected = false, ProbedBluetooth = false, DeviceGeneration = 103 };
            companion.Render(discStatus, "");
            Check(companion.Telemetry!.LastBtIssueForSmoke == BtPollingIssue.None && !companion.Telemetry.IsBtDiagVisibleForSmoke &&
                  companion.Telemetry.LatestSnapshot.TotalSamples == 0 && companion.Telemetry.LatestSnapshot.MeasuredHz == 0,
                  "Telemetry Link tab clears BT 33Hz warning & stale samples immediately on disconnect");
            var btReconnStatus = new Status("DualSense", "DS5 · 已连接", btSniffFrame, default, Rate: 0, Mode: OutputMode.DS5)
            {
                Authoritative = true, ProbedConnected = true, ProbedBluetooth = true, DeviceGeneration = 105
            };
            companion.Render(btReconnStatus, "");
            Check(companion.Telemetry.LastBtIssueForSmoke == BtPollingIssue.None && !companion.Telemetry.IsBtDiagVisibleForSmoke &&
                  companion.Telemetry.LatestSnapshot.TotalSamples == 0 && companion.Telemetry.LatestSnapshot.MeasuredHz == 0,
                  "Telemetry Link tab does not inherit prior BT device MeasuredHz across BT -> disconnect -> BT reconnect");
            var usbStatus = new Status("DualSense", "DS5 · 已连接", new Frame(128, 128, 128, 128, 0, 0, 0, 0, 0, 90, false, true, false), default, Rate: 250, Mode: OutputMode.DS5)
            {
                Authoritative = true, ProbedConnected = true, ProbedBluetooth = false, DeviceGeneration = 104
            };
            companion.Render(usbStatus, "");
            Check(companion.Telemetry.LastBtIssueForSmoke == BtPollingIssue.None && !companion.Telemetry.IsBtDiagVisibleForSmoke,
                  "Telemetry Link tab clears stale BT 33Hz warning immediately when switching to USB");
            SetTheme(savedThemeDark, false);
            SaveGeneral(General with { Language = AppLanguage.ZhCn });
            await Task.Delay(60);

            // Bluetooth Direct mode UI clarity + QuickFlyout 392x496 DIP zero-overflow matrix (zh-CN / en-US x Dark / Light)
            var savedBtDirectMode = Edited.BluetoothMode;
            var savedBtDirectOverride = smokeStatusOverride;
            try
            {
                static bool HasTreeText(DependencyObject root, string needle)
                {
                    if (root is TextBlock tb && tb.Text.Contains(needle, StringComparison.OrdinalIgnoreCase)) return true;
                    if (root is ContentControl cc && cc.Content is string cs && cs.Contains(needle, StringComparison.OrdinalIgnoreCase)) return true;
                    int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
                    for (int i = 0; i < count; i++)
                        if (HasTreeText(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i), needle)) return true;
                    return false;
                }
                Mode(OutputMode.Direct, bluetoothOverride: true);
                var btDirectSnap = new Status("DualSense", "直连", null, default, Rate: 250, Xbox: false, Name: Edited.Title, Mode: OutputMode.Direct)
                {
                    Authoritative = true, Released = true, ProbedConnected = true, ProbedBluetooth = true, DeviceGeneration = 106
                };
                smokeStatusOverride = btDirectSnap;
                foreach (bool themeDark in new[] { true, false })
                {
                    SetTheme(themeDark, false);
                    foreach (var lang in new[] { AppLanguage.ZhCn, AppLanguage.EnUs })
                    {
                        SaveGeneral(General with { Language = lang });
                        quickView.Sync();
                        quickView.Render(CurrentStatusSnapshot, "");
                        OpenCompanion(CompanionRoute.Feel, toggleIfSame: false);
                        companion.BuildEditor(force: true);
                        await Task.Delay(40);
                        double btDirOv = quickView.GetLayoutOverflowDipForSmoke();
                        quickView.UpdateLayout();
                        string expBanner = lang == AppLanguage.ZhCn ? "原生直连已启用（蓝牙）" : "Native Direct Mode Active (Bluetooth)";
                        string expBtn = lang == AppLanguage.ZhCn ? "切换至蓝牙全功能（DS5）" : "Switch to Wireless Full (DS5)";
                        bool btHostVis = quickView.DirectBtHostForSmoke.Visibility == Visibility.Visible;
                        bool btHintOk = quickView.DirectBtOnlyTextForSmoke.Visibility == Visibility.Visible && !quickView.DirectBtOnlyTextForSmoke.IsTextTrimmed;
                        bool btFullBtnOk = quickView.DirectBtFullModeBtnForSmoke.Visibility == Visibility.Visible && !quickView.DirectBtFullModeBtnTextForSmoke.IsTextTrimmed;
                        Check(CurrentTransportIsBt &&
                              btDirOv == 0.0 &&
                              btHostVis && btHintOk && btFullBtnOk &&
                              quickView.ActualWidth >= TrayCoordinator.PrimaryWidthDip - 2.0 &&
                              quickView.ActualWidth <= TrayCoordinator.PrimaryWidthDip + 0.5 &&
                              quickView.ActualHeight >= TrayCoordinator.PrimaryBaseHeightDip - 2.0 &&
                              quickView.ActualHeight <= TrayCoordinator.PrimaryBaseHeightDip + 0.5 &&
                              HasTreeText(companion.Page, expBanner) &&
                              HasTreeText(companion.Page, expBtn),
                              $"BT Direct preserves QuickFlyout 392x496 DIP zero-overflow ({btDirOv:F1}), non-trimmed BT hint/button (host={btHostVis}, hint={btHintOk}, btn={btFullBtnOk}) & DirectGuardPage BT switch ({lang}-{(themeDark ? "Dark" : "Light")})");
                    }
                }
            }
            finally
            {
                smokeStatusOverride = savedBtDirectOverride;
                Edited.BluetoothMode = savedBtDirectMode;
                SetTheme(savedThemeDark, false);
                SaveGeneral(General with { Language = AppLanguage.ZhCn });
                quickView.Sync();
                quickView.Render(CurrentStatusSnapshot, "");
            }
            await Task.Delay(60);
        }

        // ---- Phase 3: Bluetooth Haptics & Audio Debug Panel (Zero-Scroll in zh-CN & en-US + Back Stack) ----
        {
            OpenCompanion(CompanionRoute.SettingsDebug, toggleIfSame: false);
            await Task.Delay(70);
            OpenCompanion(CompanionRoute.Telemetry, toggleIfSame: false, returnTo: CompanionRoute.SettingsDebug);
            await Task.Delay(70);
            Click(companion.BackBtn);
            await Task.Delay(70);
            Check(companion.Route == CompanionRoute.SettingsDebug && Coordinator.IsCompanionVisible,
                  "Back from Hardware Test opened via Debug returns to Debug instead of closing companion");

            OpenCompanion(CompanionRoute.BtDebug, toggleIfSame: false, returnTo: CompanionRoute.SettingsDebug);
            await Task.Delay(90);
            Check(companion.Route == CompanionRoute.BtDebug, "BtDebug companion route opens cleanly");
            Check(companion.SettingsScrollableHeight <= 1.0, $"Chinese BtDebug zero-scroll (actual={companion.SettingsScrollableHeight:F1})");
            await Capture(companion, "companion-bt-debug-dark");

            SaveGeneral(General with { Language = AppLanguage.EnUs });
            await Task.Delay(90);
            Check(companion.SettingsScrollableHeight <= 1.0, $"English BtDebug zero-scroll (actual={companion.SettingsScrollableHeight:F1})");
            SaveGeneral(General with { Language = AppLanguage.ZhCn });
            await Task.Delay(60);
            Click(companion.BackBtn);
            await Task.Delay(70);
            Check(companion.Route == CompanionRoute.SettingsDebug, "Back from BtDebug returns to SettingsDebug");
        }

        // ---- Phase 2: Direct-Mode Mapping Discoverability + Hybrid/Turbo/Outer/RapidTrigger UI ----
        {
            Mode(OutputMode.Direct); Save();
            OpenCompanion(CompanionRoute.Mapping, toggleIfSame: false);
            await Task.Delay(120);
            Check(companion.Route == CompanionRoute.Mapping && companion.MappingTiles != null,
                  "Direct mode opens MappingPage with switch banner instead of blocking");

            Mode(OutputMode.XInput);
            Edited.HybridKeys[21] = 123; // F12 on Left Paddle
            Edited.TurboMask = 1 << 1;   // Turbo on Cross
            Edited.LeftOuter = 85;
            Edited.RapidTrigger = true;
            Save();
            OpenCompanion(CompanionRoute.Mapping, toggleIfSame: false);
            await Task.Delay(100);
            await Capture(companion, "companion-mapping-phase2-dark");
            OpenCompanion(CompanionRoute.Axes, toggleIfSame: false);
            await Task.Delay(100);
            Check(companion.AxisView != null, "Axes view renders outer deadzone and Rapid Trigger");
            await Capture(companion, "companion-axes-phase2-dark");
            Edited.HybridKeys[21] = 0;
            Edited.TurboMask = 0;
            Edited.LeftOuter = 100;
            Edited.RapidTrigger = false;
            Save();
        }

        // ---- v0.4.3 / v0.5.0: Chords, Combo Shortcuts in Keyboard mode, Xbox One Impulse Triggers & Touchpad 4-Way Swipes ----
        {
            bool prevGip = Edited.XboxImpulseTriggers;
            int prevImp = Edited.ImpulseStrength;
            Mode(OutputMode.XInput);
            Draft.Bind(Edited);
            Draft.Working.Chords.Clear();
            Draft.Working.Chords.Add(new ChordBinding(12, 13, 0, KeyboardOutput.PresetNvidiaReplay));
            Draft.Working.AltHybridKeys[8] = KeyboardOutput.PresetWinScreenshot;
            Draft.Working.TouchMouse = false;
            Draft.Working.TouchSwipe = true;
            Draft.Working.TouchSwipeKeys[0] = KeyboardOutput.PresetSteamScreenshot;
            Draft.Working.TouchSwipeKeys[1] = KeyboardOutput.PresetGameBarRecord;
            Draft.Working.XboxImpulseTriggers = true;
            Draft.Working.ImpulseStrength = 85;
            SaveDraft();

            OpenCompanion(CompanionRoute.Mapping, toggleIfSame: false);
            companion.SelectMappingLayer(0);
            await Task.Delay(120);
            Check(companion.Route == CompanionRoute.Mapping && companion.SwipeToggle != null && companion.SwipeToggle.IsOn && Edited.TouchSwipe && !Edited.TouchMouse,
                  "Mapping Normal layer renders relocated Touchpad 4-Way Swipes toggle cleanly");
            companion.SelectMappingLayer(1);
            await Task.Delay(120);
            Check(companion.Route == CompanionRoute.Mapping && Edited.Chords.Count == 1, "Mapping Shift layer with 2-key Chords renders cleanly");
            await Capture(companion, "companion-mapping-chords-dark");
            companion.SelectMappingLayer(0);

            OpenCompanion(CompanionRoute.Feel, toggleIfSame: false);
            await Task.Delay(120);
            Check(companion.Route == CompanionRoute.Feel && Edited.TouchSwipe && !Edited.TouchMouse &&
                  companion.FeelLightingRowCountForSmoke == 3 &&
                  companion.PlayerLedBatteryToggle != null && !companion.PlayerLedBatteryToggle.IsOn && !Edited.PlayerLedBattery,
                  "Feel page renders 3-row Lighting+Mic card cleanly with Touchpad Swipes active (mouse feel card hidden), Xbox One Impulse Triggers, and Player LED battery toggle defaulting off");
            // Verify C-tier live Player LED battery toggle syncs immediately without dirtying or clobbering B-tier drafts
            Draft.Working.Left = 19;
            companion.PlayerLedBatteryToggle!.IsOn = true;
            await Task.Delay(40);
            Check(Edited.PlayerLedBattery && Draft.Working.PlayerLedBattery && Draft.Baseline.PlayerLedBattery && Draft.Working.Left == 19 && Draft.IsDirty,
                  "Player LED battery toggle applies live (C-tier) without clobbering dirty B-tier draft");
            await Capture(companion, "companion-feel-v043-dark");
            DiscardDraft();
            Check(Edited.PlayerLedBattery && !Draft.IsDirty, "discarding dirty draft preserves committed live Player LED battery setting");
            // Verify English & Light theme + BT Composite DS5 Feel page render cleanly with Player LED battery toggle
            var prevBtModeFeel = Edited.BluetoothMode;
            try
            {
                SaveGeneral(General with { Language = AppLanguage.EnUs });
                SetTheme(false, save: false);
                Mode(OutputMode.DS5, bluetoothOverride: true);
                smokeStatusOverride = Demo with
                {
                    Mode = OutputMode.DS5,
                    Xbox = false,
                    Managed = true,
                    Note = "DS5 · Bluetooth",
                    Raw = Demo.Raw!.Value with { BT = true, Battery = 75, Charging = false }
                };
                quickView.Render(CurrentStatusSnapshot, "");
                OpenCompanion(CompanionRoute.Feel, toggleIfSame: false);
                await Task.Delay(100);
                Check(CurrentTransportIsBt && ModeOf(Edited) == OutputMode.DS5 &&
                      companion.FeelLightingRowCountForSmoke == 5 &&
                      companion.PlayerLedBatteryToggle != null && companion.PlayerLedBatteryToggle.IsOn &&
                      companion.PlayerLedBatteryToggle.ActualWidth > 0 && companion.PlayerLedBatteryToggle.ActualHeight > 0 &&
                      quickView.ActualWidth >= TrayCoordinator.PrimaryWidthDip - 2.0 &&
                      quickView.ActualWidth <= TrayCoordinator.PrimaryWidthDip + 0.5 &&
                      quickView.ActualHeight >= TrayCoordinator.PrimaryBaseHeightDip - 2.0 &&
                      quickView.ActualHeight <= TrayCoordinator.PrimaryBaseHeightDip + 0.5,
                      $"BT Composite DS5 Feel page renders 5-row Lighting+BT Audio card (rows={companion.FeelLightingRowCountForSmoke}) with Player LED toggle in en-US Light while QuickFlyout preserves 392x496 DIP ({quickView.ActualWidth:F0}x{quickView.ActualHeight:F0})");
                companion.PlayerLedBatteryToggle!.IsOn = false;
                await Task.Delay(40);
                Check(!Edited.PlayerLedBattery && !Draft.IsDirty, "Player LED battery toggle turns back off cleanly in BT Composite DS5 mode");

                // Verify BT DS5 + USB Direct split profile with OverrideNativeTriggers enabled does NOT show bogus Direct-mode hint
                var prevUsbModeFeel = Edited.Mode;
                var prevOverFeel = Edited.OverrideNativeTriggers;
                var prevTrigFeel = Edited.TriggerEffects;
                try
                {
                    Mode(OutputMode.Direct, bluetoothOverride: false);
                    Mode(OutputMode.DS5, bluetoothOverride: true);
                    Edited.OverrideNativeTriggers = false;
                    Edited.TriggerEffects = null;
                    Draft.Bind(Edited);
                    OpenCompanion(CompanionRoute.Feel, toggleIfSame: false);
                    companion.BuildEditor(force: true);
                    await Task.Delay(80);
                    Check(companion.OverrideNativeTriggersToggle != null, "BT DS5 Feel page renders OverrideNativeTriggers toggle");
                    companion.OverrideNativeTriggersToggle!.IsOn = true;
                    await Task.Delay(40);
                    static bool ContainsText(DependencyObject root, string needle)
                    {
                        if (root is TextBlock tb && tb.Text.Contains(needle, StringComparison.OrdinalIgnoreCase)) return true;
                        int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
                        for (int i = 0; i < count; i++)
                            if (ContainsText(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i), needle)) return true;
                        return false;
                    }
                    bool hasBogusDirectHint = ContainsText(companion.Page, "Switch to a virtual controller mode for adaptive triggers")
                        || ContainsText(companion.Page, "切到虚拟手柄后，自适应扳机设置才会生效");
                    Check(Draft.Working.OverrideNativeTriggers && Draft.Working.TriggerEffects is { Enabled: true } && !hasBogusDirectHint,
                          "BT DS5 + USB Direct split profile enables OverrideNativeTriggers without bogus non-virtual trigger hint");
                    DiscardDraft();

                    // Verify QuickFlyout footer notice classification, Hide/Dismiss button, persistence across reopen, re-arming, & 392x496 DIP invariant
                    static async Task ShowNoticeFlyoutAsync(Flyout flyout, FrameworkElement anchor)
                    {
                        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        EventHandler<object>? onOpen = null;
                        onOpen = (_, _) => tcs.TrySetResult();
                        flyout.Opened += onOpen;
                        try
                        {
                            flyout.ShowAt(anchor);
                            await tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(1500));
                        }
                        finally { flyout.Opened -= onOpen; }
                    }
                    static async Task ClickDismissAndWaitClosedAsync(Flyout flyout, Button dismissBtn)
                    {
                        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        EventHandler<object>? onClose = null;
                        onClose = (_, _) => tcs.TrySetResult();
                        flyout.Closed += onClose;
                        try
                        {
                            var peer = new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(dismissBtn);
                            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)peer).Invoke();
                            await tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(1500));
                        }
                        finally { flyout.Closed -= onClose; }
                    }
                    static async Task HideNoticeFlyoutAsync(Flyout flyout)
                    {
                        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        EventHandler<object>? onClose = null;
                        onClose = (_, _) => tcs.TrySetResult();
                        flyout.Closed += onClose;
                        try
                        {
                            flyout.Hide();
                            await tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(1500));
                        }
                        finally { flyout.Closed -= onClose; }
                    }
                    bool CheckQuickBoundsAndZeroOverflow(out double qOv)
                    {
                        qOv = quickView.GetLayoutOverflowDipForSmoke();
                        return quickView.ActualWidth >= TrayCoordinator.PrimaryWidthDip - 2.0
                            && quickView.ActualWidth <= TrayCoordinator.PrimaryWidthDip + 0.5
                            && quickView.ActualHeight >= TrayCoordinator.PrimaryBaseHeightDip - 2.0
                            && quickView.ActualHeight <= TrayCoordinator.PrimaryBaseHeightDip + 0.5
                            && qOv == 0.0;
                    }

                    quickView.ResetNoticeDismissal();
                    Coordinator.CloseCompanion();
                    ShowQuick();
                    await Task.Delay(60);

                    // (a) 4-quadrant (zh-CN / en-US x Dark / Light) QuickFlyout 392x496 DIP lower+upper bounds & overflow == 0.0
                    foreach (var (qLang, qDark, qTag) in new[]
                    {
                        (AppLanguage.ZhCn, true, "zh-CN Dark"),
                        (AppLanguage.ZhCn, false, "zh-CN Light"),
                        (AppLanguage.EnUs, true, "en-US Dark"),
                        (AppLanguage.EnUs, false, "en-US Light")
                    })
                    {
                        SaveGeneral(General with { Language = qLang });
                        SetTheme(qDark, save: false);
                        quickView.ResetNoticeDismissal();

                        smokeStatusOverride = Demo with
                        {
                            Mode = OutputMode.DS5,
                            Xbox = false,
                            Managed = true,
                            DeviceGeneration = 41,
                            Warning = FooterNoticeEvaluator.PureHidOptionalMessage(bluetooth: true),
                            Raw = Demo.Raw!.Value with { BT = true, Battery = 75, Charging = false }
                        };
                        quickView.Render(CurrentStatusSnapshot, CurrentWarningText);
                        await Task.Delay(30);
                        string expOpt = qLang == AppLanguage.EnUs ? "Optional" : "可选功能";
                        bool optBoundsOk = CheckQuickBoundsAndZeroOverflow(out double optOv);
                        Check(quickView.NoticeBadgeBtnForSmoke.Visibility == Visibility.Visible &&
                              quickView.NoticeBadgeTextForSmoke == expOpt && optBoundsOk,
                              $"Pure-HID BT DS5 optional USB/IP renders '{expOpt}' in {qTag} with 392x496 DIP & zero overflow (got '{quickView.NoticeBadgeTextForSmoke}', {quickView.ActualWidth:F0}x{quickView.ActualHeight:F0}, overflow={optOv:F2})");

                        smokeStatusOverride = Demo with
                        {
                            Mode = OutputMode.XInput,
                            Xbox = true,
                            Managed = true,
                            DeviceGeneration = 41,
                            Warning = qLang == AppLanguage.EnUs
                                ? "DS5 unavailable; fell back to XInput. Check drivers and admin privileges."
                                : "DS5 不可用，已切至 XInput。请检查驱动与管理员权限。",
                            Raw = Demo.Raw!.Value with { BT = true, Battery = 75, Charging = false }
                        };
                        quickView.Render(CurrentStatusSnapshot, CurrentWarningText);
                        await Task.Delay(30);
                        string expSetup = qLang == AppLanguage.EnUs ? "Setup needed" : "功能未就绪";
                        bool setupBoundsOk = CheckQuickBoundsAndZeroOverflow(out double setupOv);
                        Check(quickView.NoticeBadgeBtnForSmoke.Visibility == Visibility.Visible &&
                              quickView.NoticeBadgeTextForSmoke == expSetup && setupBoundsOk,
                              $"BT DS5 fallback renders '{expSetup}' in {qTag} with 392x496 DIP & zero overflow (got '{quickView.NoticeBadgeTextForSmoke}', {quickView.ActualWidth:F0}x{quickView.ActualHeight:F0}, overflow={setupOv:F2})");
                    }

                    // (b) English Audio notice 3-button Flyout (Hide / Re-check / Sound Settings) visibility & zero clipping
                    SaveGeneral(General with { Language = AppLanguage.EnUs });
                    SetTheme(false, save: false);
                    quickView.ResetNoticeDismissal();
                    smokeStatusOverride = Demo with
                    {
                        Mode = OutputMode.DS5,
                        Xbox = false,
                        Managed = true,
                        DeviceGeneration = 41,
                        Warning = "Virtual controller audio is 2ch; set Quadraphonic (4ch) in Sound Control Panel for full haptics",
                        Raw = Demo.Raw!.Value with { BT = true, Battery = 75, Charging = false }
                    };
                    quickView.Render(CurrentStatusSnapshot, CurrentWarningText);
                    await Task.Delay(30);
                    Check(quickView.NoticeBadgeBtnForSmoke.Visibility == Visibility.Visible &&
                          quickView.NoticeBadgeTextForSmoke == "Audio notice",
                          $"English Audio notice renders 'Audio notice' badge (got '{quickView.NoticeBadgeTextForSmoke}')");
                    await ShowNoticeFlyoutAsync(quickView.NoticeFlyoutForSmoke, quickView.NoticeBadgeBtnForSmoke);
                    quickView.NoticeFlyoutStackForSmoke.UpdateLayout();
                    var audioDismissBtn = quickView.NoticeDismissBtnForSmoke;
                    var audioRecheckBtn = quickView.NoticeRecheckBtnForSmoke;
                    var audioActionBtn = quickView.NoticeActionBtnForSmoke;
                    var audioBtnRow = quickView.NoticeBtnRowForSmoke;
                    var audioFlyoutStack = quickView.NoticeFlyoutStackForSmoke;
                    double audioBtnsMinWidth = audioDismissBtn.ActualWidth + audioRecheckBtn.ActualWidth + audioActionBtn.ActualWidth + 2 * audioBtnRow.Spacing;
                    bool audio3BtnNoClip = audioDismissBtn.Visibility == Visibility.Visible
                        && audioRecheckBtn.Visibility == Visibility.Visible
                        && audioActionBtn.Visibility == Visibility.Visible
                        && (audioDismissBtn.Content as string) == "Hide"
                        && (audioRecheckBtn.Content as string) == "Re-check"
                        && (audioActionBtn.Content as string) == "Sound Settings"
                        && audioDismissBtn.ActualWidth > 0 && audioDismissBtn.ActualHeight > 0
                        && audioRecheckBtn.ActualWidth > 0 && audioRecheckBtn.ActualHeight > 0
                        && audioActionBtn.ActualWidth > 0 && audioActionBtn.ActualHeight > 0
                        && audioDismissBtn.DesiredSize.Width <= audioDismissBtn.ActualWidth + 0.5
                        && audioRecheckBtn.DesiredSize.Width <= audioRecheckBtn.ActualWidth + 0.5
                        && audioActionBtn.DesiredSize.Width <= audioActionBtn.ActualWidth + 0.5
                        && audioBtnsMinWidth <= audioBtnRow.ActualWidth + 0.5
                        && audioBtnRow.ActualWidth <= audioFlyoutStack.ActualWidth + 0.5;
                    Check(audio3BtnNoClip,
                          $"English Audio notice Flyout renders all 3 buttons (Hide/Re-check/Sound Settings) visible without clipping (sum={audioBtnsMinWidth:F1}, row={audioBtnRow.ActualWidth:F1}, stack={audioFlyoutStack.ActualWidth:F1})");
                    await HideNoticeFlyoutAsync(quickView.NoticeFlyoutForSmoke);

                    // (c) zh-CN Dark: Steam allowlist renders "状态提示" (not "功能未就绪"), real fallback renders "功能未就绪" + Hide dismisses, stays hidden across reopen, and re-arms on replug
                    SaveGeneral(General with { Language = AppLanguage.ZhCn });
                    SetTheme(true, save: false);
                    smokeStatusOverride = Demo with
                    {
                        Mode = OutputMode.DS5,
                        Xbox = false,
                        Managed = true,
                        DeviceGeneration = 41,
                        Warning = "HidHide 白名单包含 Steam，请在 HidHide 中移除 Steam 避免双输入。",
                        Raw = Demo.Raw!.Value with { BT = true, Battery = 75, Charging = false }
                    };
                    quickView.Render(CurrentStatusSnapshot, CurrentWarningText);
                    await Task.Delay(30);
                    Check(quickView.NoticeBadgeBtnForSmoke.Visibility == Visibility.Visible &&
                          quickView.NoticeBadgeTextForSmoke == "状态提示",
                          $"HidHide Steam allowlist renders '状态提示' instead of '功能未就绪' (got '{quickView.NoticeBadgeTextForSmoke}')");

                    smokeStatusOverride = Demo with
                    {
                        Mode = OutputMode.XInput,
                        Xbox = true,
                        Managed = true,
                        DeviceGeneration = 41,
                        Warning = "DS5 不可用，已切至 XInput。请检查驱动与管理员权限。",
                        Raw = Demo.Raw!.Value with { BT = true, Battery = 75, Charging = false }
                    };
                    quickView.Render(CurrentStatusSnapshot, CurrentWarningText);
                    await Task.Delay(30);
                    Check(quickView.NoticeBadgeBtnForSmoke.Visibility == Visibility.Visible &&
                          quickView.NoticeBadgeTextForSmoke == "功能未就绪",
                          $"BT DS5 fallback warning renders '功能未就绪' in zh-CN Dark (got '{quickView.NoticeBadgeTextForSmoke}')");

                    await ShowNoticeFlyoutAsync(quickView.NoticeFlyoutForSmoke, quickView.NoticeBadgeBtnForSmoke);
                    Check(quickView.NoticeDismissBtnForSmoke.Visibility == Visibility.Visible &&
                          (quickView.NoticeDismissBtnForSmoke.Content as string) == "隐藏提示",
                          "Notice Flyout displays '隐藏提示' dismiss button");
                    await ClickDismissAndWaitClosedAsync(quickView.NoticeFlyoutForSmoke, quickView.NoticeDismissBtnForSmoke);
                    quickView.Render(CurrentStatusSnapshot, CurrentWarningText);
                    quickView.OnPrimaryHidden();
                    quickView.OnPrimaryOpened();
                    await Task.Delay(30);
                    Check(quickView.NoticeBadgeBtnForSmoke.Visibility == Visibility.Collapsed &&
                          quickView.IsSavedBadgeVisibleForSmoke,
                          "Dismissing '功能未就绪' hides footer notice immediately and stays hidden across QuickFlyout hide/reopen");

                    // (d) Re-arm automatically when controller replugs (DeviceGeneration changes)
                    smokeStatusOverride = smokeStatusOverride with { DeviceGeneration = 42 };
                    quickView.Render(CurrentStatusSnapshot, CurrentWarningText);
                    await Task.Delay(30);
                    Check(quickView.NoticeBadgeBtnForSmoke.Visibility == Visibility.Visible &&
                          quickView.NoticeBadgeTextForSmoke == "功能未就绪",
                          "Dismissed footer notice automatically re-arms after controller replug (DeviceGeneration change)");
                }
                finally
                {
                    Edited.Mode = prevUsbModeFeel;
                    Edited.OverrideNativeTriggers = prevOverFeel;
                    Edited.TriggerEffects = prevTrigFeel;
                    quickView.ResetNoticeDismissal();
                }
            }
            finally
            {
                smokeStatusOverride = null;
                Edited.BluetoothMode = prevBtModeFeel;
                SetTheme(true, save: false);
                SaveGeneral(General with { Language = AppLanguage.System });
            }

            Mode(OutputMode.Keyboard);
            Draft.Bind(Edited);
            Draft.Working.KeyboardKeys[8] = KeyboardOutput.PresetNvidiaReplay;
            SaveDraft();
            OpenCompanion(CompanionRoute.KeyboardMapping, toggleIfSame: false);
            await Task.Delay(100);
            Check(companion.Route == CompanionRoute.KeyboardMapping, "KeyboardPage renders bit-packed combo shortcut without crashing");

            Draft.Bind(Edited);
            Draft.Working.KeyboardKeys[8] = 0;
            Draft.Working.Chords.Clear();
            Draft.Working.AltHybridKeys[8] = 0;
            Draft.Working.TouchSwipe = false;
            Array.Clear(Draft.Working.TouchSwipeKeys);
            Draft.Working.XboxImpulseTriggers = prevGip;
            Draft.Working.ImpulseStrength = prevImp;
            SaveDraft();
            Mode(OutputMode.XInput);
            Save();
        }

        // ---- Single-Key -> Multi-Button Gamepad Combo Editor UI, Flyout Round-Trip & Direct-Mode Honesty ----
        {
            static T? FindByTag<T>(DependencyObject? root, object tag) where T : FrameworkElement
            {
                if (root == null) return null;
                if (root is T match && Equals(match.Tag, tag)) return match;
                if (root is Panel p)
                {
                    foreach (var child in p.Children)
                        if (FindByTag<T>(child, tag) is T found) return found;
                }
                else if (root is Border b)
                {
                    return FindByTag<T>(b.Child, tag);
                }
                else if (root is ContentControl cc && cc.Content is DependencyObject contentObj)
                {
                    return FindByTag<T>(contentObj, tag);
                }
                return null;
            }
            static async Task OpenFlyoutUnconditionalAsync(Flyout flyout, FrameworkElement anchor, string flyoutLabel)
            {
                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                EventHandler<object>? onOpen = null;
                onOpen = (_, _) => tcs.TrySetResult();
                flyout.Opened += onOpen;
                try
                {
                    flyout.ShowAt(anchor);
                    await tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(1500));
                }
                catch (TimeoutException)
                {
                    throw new TimeoutException($"Timed out waiting for {flyoutLabel} Opened");
                }
                finally
                {
                    flyout.Opened -= onOpen;
                }
            }
            static async Task AwaitFlyoutCloseAfterAsync(Flyout flyout, Action triggerClose, string flyoutLabel)
            {
                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                EventHandler<object>? onClose = null;
                onClose = (_, _) => tcs.TrySetResult();
                flyout.Closed += onClose;
                try
                {
                    triggerClose();
                    await tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(1500));
                }
                catch (TimeoutException)
                {
                    throw new TimeoutException($"Timed out waiting for {flyoutLabel} Closed");
                }
                finally
                {
                    flyout.Closed -= onClose;
                }
            }
            static void ToggleButtonClick(Microsoft.UI.Xaml.Controls.Primitives.ToggleButton toggle)
            {
                var peer = new Microsoft.UI.Xaml.Automation.Peers.ToggleButtonAutomationPeer(toggle);
                ((Microsoft.UI.Xaml.Automation.Provider.IToggleProvider)peer).Toggle();
            }
            static string ButtonLabel(Button? b) =>
                b?.Content is TextBlock tb ? tb.Text
                : b?.Content is Grid g ? g.Children.OfType<TextBlock>().FirstOrDefault()?.Text ?? ""
                : "";

            int expectedDownX = GamepadCombo.Pack(GamepadCombo.TargetDpadDown, GamepadCombo.TargetX);
            int expectedStickDownA = GamepadCombo.Pack(GamepadCombo.TargetStickDown, GamepadCombo.TargetA);
            int expectedLtRt = GamepadCombo.Pack(GamepadCombo.TargetLT, GamepadCombo.TargetRT);
            int expectedLongest4 = GamepadCombo.Pack(GamepadCombo.TargetLT, GamepadCombo.TargetRT, GamepadCombo.TargetBack, GamepadCombo.TargetStart);
            int expectedSonyTouchCombo = GamepadCombo.Pack(GamepadCombo.TargetDpadDown, GamepadCombo.TargetX, GamepadCombo.TargetTouchClick);
            Flyout? openComboFlyout = null;
            try
            {
                Mode(OutputMode.XInput);
                Save();
                OpenCompanion(CompanionRoute.Mapping, toggleIfSame: false);
                companion.SelectMappingLayer(0);
                await Task.Delay(100);

                // 1) Interactive Flyout round-trip: R1 (11) -> Combo tab -> verify opposing auto-swap (↑ -> ↓) + X -> Apply Combo -> verify tile & Draft
                var r1Btn = companion.GetMappingTargetButtonForSmoke(11);
                var r1Flyout = r1Btn?.Flyout as Flyout;
                Check(r1Btn != null && r1Flyout != null, "Mapping Normal layer exposes R1 KeyPicker Flyout");
                openComboFlyout = r1Flyout;
                await OpenFlyoutUnconditionalAsync(r1Flyout!, r1Btn!, "R1 combo bind");
                var comboTab = FindByTag<Microsoft.UI.Xaml.Controls.Primitives.ToggleButton>(r1Flyout!.Content as DependencyObject, "tab-combo");
                var upToggle = FindByTag<Microsoft.UI.Xaml.Controls.Primitives.ToggleButton>(r1Flyout.Content as DependencyObject, $"combo-{GamepadCombo.TargetDpadUp}");
                var downToggle = FindByTag<Microsoft.UI.Xaml.Controls.Primitives.ToggleButton>(r1Flyout.Content as DependencyObject, $"combo-{GamepadCombo.TargetDpadDown}");
                var xToggle = FindByTag<Microsoft.UI.Xaml.Controls.Primitives.ToggleButton>(r1Flyout.Content as DependencyObject, $"combo-{GamepadCombo.TargetX}");
                var previewTb = FindByTag<TextBlock>(r1Flyout.Content as DependencyObject, "combo-preview");
                var countTb = FindByTag<TextBlock>(r1Flyout.Content as DependencyObject, "combo-count");
                var applyBtn = FindByTag<Button>(r1Flyout.Content as DependencyObject, "combo-apply");
                Check(comboTab != null && upToggle != null && downToggle != null && xToggle != null && previewTb != null && countTb != null && applyBtn != null,
                      "KeyPicker Flyout builds Combo tab controls (preview, count, toggles, Apply)");
                ToggleButtonClick(comboTab!);
                await Task.Delay(40);
                Check(!applyBtn!.IsEnabled, "Apply Combo stays disabled when < 2 buttons selected");
                ToggleButtonClick(upToggle!);
                ToggleButtonClick(downToggle!); // opposing direction auto-replaces ↑ with ↓
                ToggleButtonClick(xToggle!);
                Check(upToggle!.IsChecked != true && downToggle!.IsChecked == true &&
                      previewTb!.Text == "↓ + X" && countTb!.Text == "2/4" && applyBtn.IsEnabled,
                      $"Combo builder auto-swaps opposing ↑->↓, previews '↓ + X' (2/4), and enables Apply (got '{previewTb.Text}', '{countTb.Text}')");
                await AwaitFlyoutCloseAfterAsync(r1Flyout, () => Click(applyBtn), "R1 combo bind");
                openComboFlyout = null;
                await Task.Delay(80);
                var r1After = companion.GetMappingTargetButtonForSmoke(11);
                string r1Label = ButtonLabel(r1After);
                Check(Draft.Working.Keys[11] == expectedDownX && Draft.IsDirty && r1Label == "↓+X",
                      $"Applying combo updates Draft R1 to ↓+X and renders tile label '{r1Label}'");

                // 2) Reopen R1 Flyout -> opens directly on Combo tab pre-checked -> switch to Pad tab -> revert to RB (12)
                var r1Flyout2 = r1After!.Flyout as Flyout;
                openComboFlyout = r1Flyout2;
                await OpenFlyoutUnconditionalAsync(r1Flyout2!, r1After, "R1 combo revert");
                var comboTab2 = FindByTag<Microsoft.UI.Xaml.Controls.Primitives.ToggleButton>(r1Flyout2!.Content as DependencyObject, "tab-combo");
                var padTab2 = FindByTag<Microsoft.UI.Xaml.Controls.Primitives.ToggleButton>(r1Flyout2.Content as DependencyObject, "tab-pad");
                var rbTile = FindByTag<Button>(r1Flyout2.Content as DependencyObject, $"pad-{GamepadCombo.TargetRB}");
                Check(comboTab2?.IsChecked == true && padTab2 != null && rbTile != null,
                      "Reopening combo-bound R1 opens directly on Combo tab and allows reverting via Pad tab");
                ToggleButtonClick(padTab2!);
                await Task.Delay(40);
                await AwaitFlyoutCloseAfterAsync(r1Flyout2, () => Click(rbTile!), "R1 combo revert");
                openComboFlyout = null;
                await Task.Delay(60);
                Check(Draft.Working.Keys[11] == GamepadCombo.TargetRB, "Selecting single RB in Pad tab cleanly reverts R1 combo back to single key");

                // 3) Default Shift & Hold (-1 sentinel) regression: opening default Shift/Hold tile opens Pad tab (NOT Combo) with 0/4 in Combo tab
                foreach (int layer in new[] { 1, 2 })
                {
                    companion.SelectMappingLayer(layer);
                    await Task.Delay(60);
                    var defBtn = companion.GetMappingTargetButtonForSmoke(11);
                    var defFlyout = defBtn?.Flyout as Flyout;
                    Check(defBtn != null && defFlyout != null, $"Default layer {layer} exposes R1 KeyPicker Flyout");
                    openComboFlyout = defFlyout;
                    await OpenFlyoutUnconditionalAsync(defFlyout!, defBtn!, $"default layer {layer} sentinel");
                    var defPadTab = FindByTag<Microsoft.UI.Xaml.Controls.Primitives.ToggleButton>(defFlyout!.Content as DependencyObject, "tab-pad");
                    var defComboTab = FindByTag<Microsoft.UI.Xaml.Controls.Primitives.ToggleButton>(defFlyout.Content as DependencyObject, "tab-combo");
                    var defCountTb = FindByTag<TextBlock>(defFlyout.Content as DependencyObject, "combo-count");
                    var defInheritTile = FindByTag<Button>(defFlyout.Content as DependencyObject, "pad--1");
                    Check(defPadTab?.IsChecked == true && defComboTab?.IsChecked != true &&
                          defCountTb?.Text == "0/4" && defInheritTile != null,
                          $"Default -1 sentinel on layer {layer} opens Pad tab (not Combo) with 0/4 count and inherit tile");
                    await AwaitFlyoutCloseAfterAsync(defFlyout, () => defFlyout.Hide(), $"default layer {layer} sentinel");
                    openComboFlyout = null;
                }
                companion.SelectMappingLayer(0);

                // 4) Cross-mode Sony TouchClick combo edited in Xbox mode shows warning bar & lets user remove TouchClick cleanly
                Draft.Bind(Edited);
                Draft.Working.Keys[11] = expectedSonyTouchCombo;
                SaveDraft();
                Mode(OutputMode.XInput);
                OpenCompanion(CompanionRoute.Mapping, toggleIfSame: false);
                companion.SelectMappingLayer(0);
                await Task.Delay(60);
                var touchComboBtn = companion.GetMappingTargetButtonForSmoke(11);
                var touchComboFlyout = touchComboBtn?.Flyout as Flyout;
                openComboFlyout = touchComboFlyout;
                await OpenFlyoutUnconditionalAsync(touchComboFlyout!, touchComboBtn!, "Xbox TouchClick combo");
                var touchHint = FindByTag<Grid>(touchComboFlyout!.Content as DependencyObject, "combo-xbox-touch-hint");
                var removeTouchBtn = FindByTag<Button>(touchComboFlyout.Content as DependencyObject, "combo-remove-touch");
                var touchCountTb = FindByTag<TextBlock>(touchComboFlyout.Content as DependencyObject, "combo-count");
                var touchApplyBtn = FindByTag<Button>(touchComboFlyout.Content as DependencyObject, "combo-apply");
                Check(touchHint?.Visibility == Visibility.Visible && removeTouchBtn != null && touchCountTb?.Text == "3/4",
                      "Xbox mode surfaces non-destructive warning and Remove action for hidden Sony TouchpadClick combo member");
                Click(removeTouchBtn!);
                await Task.Delay(30);
                Check(touchHint!.Visibility == Visibility.Collapsed && touchCountTb!.Text == "2/4" && touchApplyBtn!.IsEnabled,
                      "Removing TouchpadClick in Xbox mode hides warning and leaves ↓ + X (2/4) ready to apply");
                await AwaitFlyoutCloseAfterAsync(touchComboFlyout, () => Click(touchApplyBtn!), "Xbox TouchClick combo");
                openComboFlyout = null;
                await Task.Delay(60);
                Check(Draft.Working.Keys[11] == expectedDownX, "Applying after removing TouchpadClick persists clean ↓+X combo");

                // 5) 4-quadrant matrix (zh-CN / en-US x Dark / Light) + longest 4-key combo across Xbox / DS5 / Direct while preserving QuickFlyout 392x496 DIP zero-overflow
                Draft.Bind(Edited);
                Draft.Working.Keys[11] = expectedLongest4;
                Draft.Working.Keys[10] = expectedDownX;
                Draft.Working.Alternate[11] = expectedStickDownA;
                Draft.Working.Hold[11] = expectedLtRt;
                Draft.Working.Chords.Add(new ChordBinding(12, 13, expectedLtRt, 0));
                SaveDraft();
                foreach (var (comboLang, comboDark, comboMode) in new[]
                {
                    (AppLanguage.ZhCn, true, OutputMode.XInput),
                    (AppLanguage.ZhCn, false, OutputMode.DS5),
                    (AppLanguage.EnUs, true, OutputMode.XInput),
                    (AppLanguage.EnUs, false, OutputMode.DS5),
                    (AppLanguage.ZhCn, true, OutputMode.Direct)
                })
                {
                    SaveGeneral(General with { Language = comboLang });
                    SetTheme(comboDark, save: false);
                    Mode(comboMode);
                    quickView.Render(Demo with { Mode = comboMode, Xbox = comboMode == OutputMode.XInput }, "");
                    OpenCompanion(CompanionRoute.Mapping, toggleIfSame: false);
                    companion.SelectMappingLayer(0);
                    await Task.Delay(60);
                    string txtLong = ButtonLabel(companion.GetMappingTargetButtonForSmoke(11));
                    string txtDown = ButtonLabel(companion.GetMappingTargetButtonForSmoke(10));
                    string expectedDownTxt = comboMode == OutputMode.DS5 ? "↓+□" : "↓+X";
                    companion.SelectMappingLayer(1);
                    await Task.Delay(60);
                    string txt1 = ButtonLabel(companion.GetMappingTargetButtonForSmoke(11));
                    companion.SelectMappingLayer(2);
                    await Task.Delay(60);
                    string txt2 = ButtonLabel(companion.GetMappingTargetButtonForSmoke(11));
                    double quickOverflow = Math.Max(0.0, quickView.DesiredSize.Height - TrayCoordinator.PrimaryBaseHeightDip);
                    Check(txtLong.Contains("+") && txtDown == expectedDownTxt && txt1.Contains("L↓+") && txt2.Contains("+") &&
                          quickView.ActualWidth <= TrayCoordinator.PrimaryWidthDip + 0.5 &&
                          quickView.ActualHeight <= TrayCoordinator.PrimaryBaseHeightDip + 0.5 &&
                          quickOverflow <= 0.5,
                          $"Combo tiles & longest 4-key combo render cleanly in {comboMode}/{comboLang}/dark={comboDark} (4-key='{txtLong}', Down='{txtDown}', Shift='{txt1}', Hold='{txt2}') with QuickFlyout 392x496 DIP zero-overflow ({quickOverflow:F1})");
                }
                companion.SelectMappingLayer(0);
            }
            finally
            {
                if (openComboFlyout != null)
                {
                    try { await AwaitFlyoutCloseAfterAsync(openComboFlyout, () => openComboFlyout.Hide(), "combo smoke cleanup"); }
                    catch (TimeoutException) { }
                    openComboFlyout = null;
                }
                SetTheme(true, save: false);
                SaveGeneral(General with { Language = AppLanguage.System });
                Draft.Bind(Edited);
                Draft.Working.Keys[10] = GamepadCombo.TargetLB;
                Draft.Working.Keys[11] = GamepadCombo.TargetRB;
                Draft.Working.Alternate[11] = -1;
                Draft.Working.Hold[11] = -1;
                Draft.Working.Chords.Clear();
                SaveDraft();
                Mode(OutputMode.XInput);
                Save();
            }
        }

        // ---- Centered Landscape 2-Step OOBE Window (zh-CN / en-US, Dark / Light, GitHub / Store, Zero-Scroll) ----
        {
            Coordinator.CloseCompanion();
            SaveGeneral(General with { Language = AppLanguage.ZhCn, OnboardingVersion = 0 });
            OpenOnboarding(manual: true);
            Check(onboarding != null && onboarding.IsVisible, "Centered 596x336 landscape OOBE opens cleanly");
            await Task.Delay(120);

            // Step 1 (zh-CN, Dark, waiting -> BT connected)
            onboarding!.SetTestEnvForSmoke(
                new BluetoothProbeResult(BluetoothRadioState.On, HasPairedDualSense: false, PairedConnected: false),
                hidOk: true, usbipOk: false, elevated: false, vigemOk: true, ocOn: false, isStoreBuild: false);
            onboarding.Render(new Status("", "等待 DualSense 接入"));
            await Task.Delay(80);
            double s1ZhOv = onboarding.GetRightBodyOverflowDip();
            Check(s1ZhOv <= 0.5 && onboarding.PipsPagerPageIndex == 0, $"OOBE Step 1 zh-CN zero-scroll & PipsPager=0 (overflow={s1ZhOv:F1})");
            await Capture(onboarding.CaptureRoot, "oobe-step1-dark");

            // Step 2 (zh-CN, Dark, GitHub missing USB/IP + non-admin -> 1-click UAC)
            onboarding.SetStep(2);
            onboarding.Render(new Status("DualSense", "直连", Rate: 250) { Released = true, ProbedConnected = true, ProbedBluetooth = true, PassiveBattery = 84, PassiveFresh = true, PassiveFull = true });
            await Task.Delay(80);
            double s2GitOv = onboarding.GetRightBodyOverflowDip();
            Check(s2GitOv <= 0.5 && onboarding.PipsPagerPageIndex == 1, $"OOBE Step 2 zh-CN GitHub zero-scroll & PipsPager=1 (overflow={s2GitOv:F1})");
            await Capture(onboarding.CaptureRoot, "oobe-step2-github-dark");

            // Step 2 (zh-CN, Dark, worst-case 4-row + UAC quiet row: GitHub, non-elevated, ViGEmBus missing, USB standard DualSense)
            onboarding.SetTestEnvForSmoke(
                new BluetoothProbeResult(BluetoothRadioState.On, true, true),
                hidOk: true, usbipOk: false, elevated: false, vigemOk: false, ocOn: false, isStoreBuild: false, ocUsbFound: true);
            onboarding.Render(new Status("DualSense", "直连", Rate: 0) { Released = true, ProbedConnected = true, ProbedBluetooth = false });
            await Task.Delay(80);
            double s2WorstOv = onboarding.GetRightBodyOverflowDip();
            Check(s2WorstOv <= 0.5 && onboarding.PipsPagerPageIndex == 1, $"OOBE Step 2 zh-CN worst-case 4-row + UAC zero-scroll (overflow={s2WorstOv:F1})");
            await Capture(onboarding.CaptureRoot, "oobe-step2-4row-dark");

            // Step 2 (zh-CN, Dark, GitHub already elevated + USB/IP ready -> clean 3-row alignment with no bottom hint)
            onboarding.SetTestEnvForSmoke(
                new BluetoothProbeResult(BluetoothRadioState.On, true, true),
                hidOk: true, usbipOk: true, elevated: true, vigemOk: true, ocOn: false, isStoreBuild: false, ocUsbFound: true);
            await Task.Delay(80);
            double s2ReadyOv = onboarding.GetRightBodyOverflowDip();
            Check(s2ReadyOv <= 0.5 && onboarding.PipsPagerPageIndex == 1, $"OOBE Step 2 zh-CN Ready zero-scroll (overflow={s2ReadyOv:F1})");
            await Capture(onboarding.CaptureRoot, "oobe-step2-ready-dark");

            // Step 2 (zh-CN, Dark, HidHide installed in InverseMode & Busy -> never falsely shows "下载 ↗" or writes SetHidHide)
            onboarding.SetTestEnvForSmoke(
                new BluetoothProbeResult(BluetoothRadioState.On, true, true),
                hidOk: false, usbipOk: true, elevated: true, vigemOk: true, ocOn: false, isStoreBuild: false,
                hidStateOverride: HidHideState.InverseMode);
            await Task.Delay(60);
            double s2InvOv = onboarding.GetRightBodyOverflowDip();
            Check(s2InvOv <= 0.5 && onboarding.CurrentHidHideStateForSmoke == HidHideState.InverseMode &&
                  onboarding.HidActionButtonTextForSmoke == "打开配置 ↗" &&
                  onboarding.BuildSetupPlanForSmoke().SetHidHide == null,
                  $"OOBE Step 2 HidHide InverseMode shows Configure action without Download or SetHidHide (overflow={s2InvOv:F1})");
            onboarding.SetTestEnvForSmoke(
                new BluetoothProbeResult(BluetoothRadioState.On, true, true),
                hidOk: false, usbipOk: true, elevated: true, vigemOk: true, ocOn: false, isStoreBuild: false,
                hidStateOverride: HidHideState.Busy);
            await Task.Delay(60);
            double s2BusyOv = onboarding.GetRightBodyOverflowDip();
            Check(s2BusyOv <= 0.5 && onboarding.CurrentHidHideStateForSmoke == HidHideState.Busy &&
                  onboarding.HidActionButtonTextForSmoke == "重试" &&
                  onboarding.BuildSetupPlanForSmoke().SetHidHide == null,
                  $"OOBE Step 2 HidHide Busy shows Retry action without Download or SetHidHide (overflow={s2BusyOv:F1})");

            // Step 2 (zh-CN, Dark, Microsoft Store edition missing all drivers -> live download links)
            onboarding.SetTestEnvForSmoke(
                new BluetoothProbeResult(BluetoothRadioState.On, false, false),
                hidOk: false, usbipOk: false, elevated: false, vigemOk: false, ocOn: false, isStoreBuild: true);
            await Task.Delay(80);
            double s2StoreOv = onboarding.GetRightBodyOverflowDip();
            Check(s2StoreOv <= 0.5, $"OOBE Step 2 zh-CN Store zero-scroll (overflow={s2StoreOv:F1})");
            await Capture(onboarding.CaptureRoot, "oobe-step2-store-dark");

            // Step 2 (en-US, Dark, GitHub)
            SaveGeneral(General with { Language = AppLanguage.EnUs });
            onboarding.SetTestEnvForSmoke(
                new BluetoothProbeResult(BluetoothRadioState.On, false, false),
                hidOk: true, usbipOk: false, elevated: false, vigemOk: true, ocOn: false, isStoreBuild: false);
            await Task.Delay(80);
            double s2EnOv = onboarding.GetRightBodyOverflowDip();
            Check(s2EnOv <= 0.5, $"OOBE Step 2 en-US zero-scroll (overflow={s2EnOv:F1})");
            await Capture(onboarding.CaptureRoot, "oobe-step2-en-dark");

            // Step 3 (zh-CN, Dark, interactive 5-mode radial wheel + mode guide + wheel hit-testing + hover/commit isolation)
            SaveGeneral(General with { Language = AppLanguage.ZhCn });
            onboarding.SetStep(3);
            Check(!onboarding.Step3UserPicked && onboarding.BuildSetupPlanForSmoke().InitialMode == null,
                  "OOBE Step 3 does not overwrite existing profile mode until user explicitly picks one");
            onboarding.SelectGuideMode(OutputMode.DS5);
            bool hitHub = onboarding.HitTestWheelPointForSmoke(new Windows.Foundation.Point(92, 92));
            bool hitGap = onboarding.HitTestWheelPointForSmoke(new Windows.Foundation.Point(92 + 60 * Math.Cos(-54 * Math.PI / 180.0), 92 + 60 * Math.Sin(-54 * Math.PI / 180.0)));
            bool hitXbox = onboarding.HitTestWheelPointForSmoke(new Windows.Foundation.Point(92, 92 - 60));
            bool hitDs5 = onboarding.HitTestWheelPointForSmoke(new Windows.Foundation.Point(92 + 60 * Math.Cos(54 * Math.PI / 180.0), 92 + 60 * Math.Sin(54 * Math.PI / 180.0)));
            Check(!hitHub && !hitGap && hitXbox && hitDs5 && onboarding.Step3SelectedMode == OutputMode.DS5 && onboarding.Step3UserPicked,
                  "OOBE Step 3 wheel hit-test rejects hub/gaps and selects sectors accurately");
            // Hovering another mode previews without clobbering the committed click selection
            onboarding.PreviewGuideMode(OutputMode.DS4);
            Check(onboarding.Step3HoveredMode == OutputMode.DS4 && onboarding.Step3SelectedMode == OutputMode.DS5,
                  "OOBE Step 3 hover preview preserves committed selection");
            onboarding.PreviewGuideMode(null);
            Check(onboarding.Step3HoveredMode == null && onboarding.Step3SelectedMode == OutputMode.DS5,
                  "OOBE Step 3 hover exit snaps back to committed selection");
            await Task.Delay(80);
            double s3ZhOv = onboarding.GetRightBodyOverflowDip();
            Check(s3ZhOv <= 0.5 && onboarding.PipsPagerPageIndex == 2, $"OOBE Step 3 zh-CN zero-scroll & PipsPager=2 (overflow={s3ZhOv:F1})");
            await Capture(onboarding.CaptureRoot, "oobe-step3-dark");

            // Step 3 (en-US, Dark, Xbox sector selected) + verify setup plan applies Step 3 mode on both USB and BT transports
            SaveGeneral(General with { Language = AppLanguage.EnUs });
            onboarding.SelectGuideMode(OutputMode.XInput);
            onboarding.Render(new Status("DualSense", "Direct", Rate: 250) { Released = true, ProbedConnected = true, ProbedBluetooth = false });
            var usbPlan = onboarding.BuildSetupPlanForSmoke();
            Check(usbPlan.InitialMode == OutputMode.XInput && !usbPlan.InitialModeBluetooth,
                  "OOBE Step 3 USB plan carries explicitly selected InitialMode");
            var prevUsbMode = Edited.Mode;
            var prevBtMode = Edited.BluetoothMode;
            var inPlaceUsb = await ApplySetupPlanInPlaceAsync(new ElevationSetupPlan(EnableBtDs5: true, InitialMode: OutputMode.Keyboard, InitialModeBluetooth: false, MarkOobeDone: false));
            Check(inPlaceUsb.AllOk && Edited.Mode == OutputMode.Keyboard && Edited.BluetoothMode == OutputMode.DS5,
                  "ApplySetupPlanInPlaceAsync applies Step 3 USB mode while preserving independent BT DS5 slot");
            var inPlaceBt = await ApplySetupPlanInPlaceAsync(new ElevationSetupPlan(EnableBtDs5: true, InitialMode: OutputMode.XInput, InitialModeBluetooth: true, MarkOobeDone: false));
            Check(inPlaceBt.AllOk && Edited.Mode == OutputMode.Keyboard && Edited.BluetoothMode == OutputMode.XInput,
                  "ApplySetupPlanInPlaceAsync lets explicit Step 3 BT selection win on Bluetooth transport");
            Edited.Mode = prevUsbMode;
            Edited.BluetoothMode = prevBtMode;
            Save();
            await Task.Delay(80);
            double s3EnOv = onboarding.GetRightBodyOverflowDip();
            Check(s3EnOv <= 0.5 && onboarding.PipsPagerPageIndex == 2, $"OOBE Step 3 en-US zero-scroll (overflow={s3EnOv:F1})");
            await Capture(onboarding.CaptureRoot, "oobe-step3-en-dark");

            // Step 3 (zh-CN, Light)
            SaveGeneral(General with { Language = AppLanguage.ZhCn });
            SetTheme(false, save: false);
            onboarding.SelectGuideMode(OutputMode.Direct);
            await Task.Delay(80);
            double s3LightOv = onboarding.GetRightBodyOverflowDip();
            Check(s3LightOv <= 0.5, $"OOBE Step 3 Light zero-scroll (overflow={s3LightOv:F1})");
            await Capture(onboarding.CaptureRoot, "oobe-step3-light");

            // Step 1 (zh-CN, Light)
            onboarding.SetStep(1);
            await Task.Delay(80);
            double s1LightOv = onboarding.GetRightBodyOverflowDip();
            Check(s1LightOv <= 0.5, $"OOBE Step 1 Light zero-scroll (overflow={s1LightOv:F1})");
            await Capture(onboarding.CaptureRoot, "oobe-step1-light");

            // Finish marks OnboardingVersion = CurrentOnboardingVersion
            CloseOnboarding(markDone: true, openQuickAfter: false);
            Check(onboarding == null && General.OnboardingVersion == GeneralOptions.CurrentOnboardingVersion,
                  $"Closing OOBE disposes window and persists OnboardingVersion={GeneralOptions.CurrentOnboardingVersion}");
            SetTheme(true, save: false);
            SaveGeneral(General with { Language = AppLanguage.System, OnboardingVersion = 0 });
        }

        // ---- Charge ETA: Low (CC), High (CV), Full (Charged) across zh-CN / en-US & Dark / Light + Telemetry zero-scroll ----
        {
            Coordinator.CloseCompanion();
            ShowQuick();
            Mode(OutputMode.XInput);
            Save();

            var stLow = new Status("DualSense", "XInput · 已连接",
                Demo.Raw!.Value with { Battery = 25, Charging = true, BT = false, BatteryStatus = 1 },
                Rate: 250, Xbox: true, Managed: true, Mode: OutputMode.XInput);
            var stHigh = new Status("DualSense Edge", "XInput · 已连接",
                Demo.Raw!.Value with { Battery = 85, Charging = true, BT = false, BatteryStatus = 1 },
                Rate: 1000, Xbox: true, Managed: true, Mode: OutputMode.XInput)
            {
                ChargeEta = new ChargeEtaEstimate(ChargeEtaState.Estimating, 27, ChargePhase.ConstantVoltage, IsCalibrated: true, RateScale: 0.96, BatteryPercent: 85)
            };
            var stFull = new Status("DualSense", "XInput · 已连接",
                Demo.Raw!.Value with { Battery = 100, Charging = false, BT = false, BatteryStatus = 2 },
                Rate: 250, Xbox: true, Managed: true, Mode: OutputMode.XInput);

            foreach (var (lang, tag) in new[] { (AppLanguage.ZhCn, "zh"), (AppLanguage.EnUs, "en") })
            {
                SaveGeneral(General with { Language = lang });
                foreach (bool isDark in new[] { true, false })
                {
                    SetTheme(isDark, save: false);
                    string themeTag = isDark ? "dark" : "light";

                    quickView.Render(stLow, "");
                    await Task.Delay(80);
                    Check(quickView.ActualWidth <= TrayCoordinator.PrimaryWidthDip + 0.5 &&
                          quickView.ActualHeight <= TrayCoordinator.PrimaryBaseHeightDip + 0.5 &&
                          quickView.Orb.BatteryEtaTextForTesting == "" &&
                          quickView.Orb.InputTooltipTextForTesting.Contains(lang == AppLanguage.ZhCn ? "恒流快充" : "CC fast charge"),
                          $"Charge ETA low-battery ({tag}-{themeTag}) preserves clean orb + 392x496 DIP ({quickView.ActualWidth:F0}x{quickView.ActualHeight:F0}) & CC tooltip");
                    await Capture(quickView, $"charge-eta-low-{tag}-{themeTag}");

                    quickView.Render(stHigh, "");
                    await Task.Delay(80);
                    Check(quickView.ActualHeight <= TrayCoordinator.PrimaryBaseHeightDip + 0.5 &&
                          quickView.Orb.BatteryEtaTextForTesting == "" &&
                          quickView.Orb.InputTooltipTextForTesting.Contains(lang == AppLanguage.ZhCn ? "实测校准" : "calibrated"),
                          $"Charge ETA high-battery CV ({tag}-{themeTag}) preserves clean orb & calibrated hover tooltip without height growth");
                    if (isDark) await Capture(quickView, $"charge-eta-high-{tag}-{themeTag}");

                    quickView.Render(stFull, "");
                    await Task.Delay(80);
                    Check(quickView.ActualHeight <= TrayCoordinator.PrimaryBaseHeightDip + 0.5 &&
                          quickView.Orb.BatteryEtaTextForTesting == "" &&
                          quickView.Orb.InputTooltipTextForTesting.Contains(lang == AppLanguage.ZhCn ? "已充满" : "Charged"),
                          $"Charge ETA full state ({tag}-{themeTag}) preserves clean orb & switches tooltip cleanly to Charged");
                    await Capture(quickView, $"charge-eta-full-{tag}-{themeTag}");
                }

                // Telemetry Tab 1 (Polling & Link) zero-scroll verification under charging & charged states
                SetTheme(true, save: false);
                OpenCompanion(CompanionRoute.Telemetry, toggleIfSame: false);
                companion.SelectTelemetryTab(1);
                companion.Render(stHigh, "");
                await Task.Delay(90);
                Check(companion.SettingsScrollableHeight <= 0.5, $"Telemetry Link tab Charge ETA ({tag}) zero-scroll (overflow={companion.SettingsScrollableHeight:F1})");
                await Capture(companion, $"charge-eta-telemetry-{tag}-dark");
                Coordinator.CloseCompanion();
            }

            SetTheme(true, save: false);
        }

        // ---- Tier 2 In-Process Idle Shedding, Wallpaper Zero-Flicker Prewarm, BlurPicture Race & Glass Restoration ----
        {
            string tempWall = Path.Combine(Path.GetTempPath(), $"dualfusion-smoke-wall-{Guid.NewGuid():N}.png");
            var savedGlass = Look.Glass;
            var savedFrost = Look.Frost;
            var savedLayout = Look.Layout;
            try
            {
                // Generate a real 64x64 RGBA PNG wallpaper on disk for authentic Wallpaper.Read + Blur testing.
                byte[] wallPixels = new byte[64 * 64 * 4];
                for (int y = 0; y < 64; y++)
                {
                    for (int x = 0; x < 64; x++)
                    {
                        int off = (y * 64 + x) * 4;
                        wallPixels[off] = (byte)(80 + x * 2);     // B
                        wallPixels[off + 1] = (byte)(40 + y * 3); // G
                        wallPixels[off + 2] = 190;                // R
                        wallPixels[off + 3] = 255;                // A
                    }
                }
                using (var ms = new InMemoryRandomAccessStream())
                {
                    var enc = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, ms);
                    enc.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, 64, 64, 96, 96, wallPixels);
                    await enc.FlushAsync();
                    ms.Seek(0);
                    using var rd = new DataReader(ms.GetInputStreamAt(0));
                    await rd.LoadAsync((uint)ms.Size);
                    var pngBytes = new byte[(int)ms.Size];
                    rd.ReadBytes(pngBytes);
                    File.WriteAllBytes(tempWall, pngBytes);
                }

                // Verify wallpaper + all 3 GlassLevels (Solid / High / Ultra) survive Tier 2 trim and BlurPicture race cleanly.
                foreach (var level in new[] { GlassLevel.Solid, GlassLevel.High, GlassLevel.Ultra })
                {
                    Look.Glass = level;
                    ApplyAppearance(save: false);
                    Check(Look.Glass == level, $"GlassLevel {level} applies cleanly");
                }
                Look.Glass = GlassLevel.High;
                Look.Frost = 35;
                await LoadPicture(tempWall, save: false);
                OpenCompanion(CompanionRoute.SettingsAppearance, toggleIfSame: false);
                await Task.Delay(80);
                EnsureHud();
                EnsureRadial();
                Check(companion != null && companionWindow != null && Coordinator.HasCompanion && hud != null && radial != null &&
                      BackgroundPhoto != null && BackgroundPhoto.PixelWidth == 64 && BackgroundPhoto.PixelHeight == 64 &&
                      companion.WallpaperSource != null,
                      "Tier 2 trim precondition: companion, HUD, radial, and custom wallpaper exist");

                HideQuick();
                await Task.Delay(60);
                TrimInProcessMemoryForIdle(allowBlockingCompact: true);
                await Task.Delay(80);
                Check(companion == null && companionWindow == null && !Coordinator.HasCompanion &&
                      hud == null && radial == null && BackgroundPhoto == null && Look.Picture == tempWall,
                      "Tier 2 idle trim releases companion, HUD, radial, and wallpaper bitmap while preserving Look.Picture path");

                // Race test: dragging Frost slider (BlurPicture) while original == null after Tier 2 trim must reload instead of clearing BackgroundPhoto.
                Look.Frost = 50;
                await BlurPicture(delay: false);
                Check(BackgroundPhoto != null && BackgroundPhoto.PixelWidth == 64 && BackgroundPhoto.PixelHeight == 64 &&
                      string.IsNullOrEmpty(PictureError),
                      "BlurPicture reloads cached wallpaper safely when original was shed by Tier 2 trim");

                // Prewarm test: after Tier 2 trim, ShowQuick() prewarms wallpaper asynchronously before Companion opens (zero-flicker restore).
                TrimInProcessMemoryForIdle(allowBlockingCompact: true);
                await Task.Delay(60);
                Check(BackgroundPhoto == null, "Second Tier 2 trim sheds wallpaper cache again cleanly");
                ShowQuick();
                for (int wait = 0; wait < 30 && BackgroundPhoto == null; wait++)
                    await Task.Delay(25);
                Check(BackgroundPhoto != null && BackgroundPhoto.PixelWidth == 64,
                      "ShowQuick prewarms wallpaper bitmap before user opens Companion Settings");

                OpenCompanion(CompanionRoute.SettingsAppearance, toggleIfSame: false);
                await Task.Delay(100);
                var recreatedHud = EnsureHud();
                recreatedHud.Show("DualFusion", "Trim Re-open Check", "DualSense", OutputMode.Direct, durationMs: 500);
                await Task.Delay(40);
                recreatedHud.Hide();
                var recreatedRadial = EnsureRadial();
                recreatedRadial.Open("DualSense", OutputMode.XInput, "Aurora", false, false, true, 80, fromGamepad: false, epoch: 42);
                await Task.Delay(60);
                recreatedRadial.Close();
                Check(Coordinator.IsPrimaryVisible && Coordinator.IsCompanionVisible && companion != null &&
                      companion.Route == CompanionRoute.SettingsAppearance && hud != null && radial != null &&
                      BackgroundPhoto != null && ReferenceEquals(companion.WallpaperSource, BackgroundPhoto) &&
                      Look.Glass == GlassLevel.High && Look.Frost == 50 && Look.Layout == savedLayout &&
                      companion.RequestedTheme == ElementTheme.Dark && companion.backdrop.Level == GlassLevel.High,
                      "Re-opening primary, companion, HUD, and radial after Tier 2 trim restores wallpaper, frost, glass level, theme, and layout identically");
            }
            finally
            {
                Look.Glass = savedGlass;
                Look.Frost = savedFrost;
                Look.Layout = savedLayout;
                await LoadPicture("", save: false);
                try { if (File.Exists(tempWall)) File.Delete(tempWall); } catch { }
            }
        }

        Coordinator.CloseCompanion();
        SaveGeneral(General with { Language = AppLanguage.System });

        // Verify CompositionMotion.RunAnimationBatch closes/disposes batches safely on both exception and normal completion.
        if (CompositionMotion.TryGetVisual(quickView, out var batchProbeVisual))
        {
            var probeComp = batchProbeVisual.Compositor;
            using var tempVisual = probeComp.CreateContainerVisual();
            bool threwAsExpected = false;
            bool faultCompletedCalled = false;
            try
            {
                CompositionMotion.RunAnimationBatch(
                    probeComp,
                    () => throw new InvalidOperationException("synthetic batch setup fault"),
                    () => faultCompletedCalled = true);
            }
            catch (InvalidOperationException)
            {
                threwAsExpected = true;
            }
            var batchDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            CompositionMotion.RunAnimationBatch(
                probeComp,
                () =>
                {
                    var anim = probeComp.CreateScalarKeyFrameAnimation();
                    anim.InsertKeyFrame(0f, 0f);
                    anim.InsertKeyFrame(1f, 1f);
                    anim.Duration = TimeSpan.FromMilliseconds(25);
                    tempVisual.StartAnimation("Opacity", anim);
                },
                () => batchDone.TrySetResult());
            bool batchCompleted = await Task.WhenAny(batchDone.Task, Task.Delay(2000)) == batchDone.Task;
            Check(threwAsExpected && !faultCompletedCalled && batchCompleted,
                  "CompositionMotion.RunAnimationBatch ends/disposes cleanly on setup fault and completes subsequent batches");
        }

        // Verify CompositionTarget.Rendering add/remove WinRT projections deterministically (guards ILLink Slim trimming),
        // real DualCircleOrb fusion intro + watchdog + cleanup lifecycle, and live XAML frame delivery.
        {
            // 1) Deterministic subscribe + unsubscribe (zero swallowed exceptions — fails immediately if Slim trimmed remove_Rendering)
            EventHandler<object> noopRender = (_, _) => { };
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += noopRender;
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= noopRender;
            Check(true, "CompositionTarget.Rendering add/remove WinRT projections succeed cleanly (Slim trimming parity)");

            // 2) Controlled DualCircleOrb fusion intro composition + watchdog + cleanup lifecycle + overlay Hwnds
            bool orbIntroLifecycleOk = quickView.Orb.RunFusionIntroLifecycleForSmoke();
            Check(orbIntroLifecycleOk && radial != null && radial.Hwnd != 0 && hud != null && hud.Hwnd != 0,
                  "DualCircleOrb.RunFusionIntroLifecycleForSmoke exercises composition intro + watchdog + cleanup and overlay Hwnds are valid");

            // 3) Live rendering delivery probe against a controlled on-screen non-activating window (never offscreen -22000),
            //    with explicit Task.WhenAny winner check and unswallowed unsubscribe cleanup.
            var probeWindow = new Window { Title = "DualFusion Render Probe" };
            var probeRoot = new Border
            {
                Width = 64,
                Height = 64,
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent)
            };
            probeWindow.Content = probeRoot;
            try { probeWindow.AppWindow.IsShownInSwitchers = false; } catch (NotImplementedException) { }
            probeWindow.AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(0, 0, 64, 64));

            var renderTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler<object>? onRender = null;
            bool detachedInCallback = false;
            onRender = (_, _) =>
            {
                if (!detachedInCallback && onRender != null)
                {
                    detachedInCallback = true;
                    Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= onRender;
                }
                renderTcs.TrySetResult();
            };
            bool frameDelivered;
            try
            {
                try
                {
                    Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += onRender;
                    probeWindow.AppWindow.Show(false);
                    probeRoot.InvalidateArrange();
                    var winner = await Task.WhenAny(renderTcs.Task, Task.Delay(2500));
                    frameDelivered = winner == renderTcs.Task && renderTcs.Task.IsCompletedSuccessfully;
                }
                finally
                {
                    if (!detachedInCallback)
                        Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= onRender;
                }
            }
            finally
            {
                probeWindow.Close();
            }
            Check(frameDelivered,
                  frameDelivered
                      ? "CompositionTarget.Rendering delivered a live XAML frame on an on-screen probe window and unsubscribed cleanly"
                      : "CompositionTarget.Rendering timed out after 2500ms waiting for a live XAML frame");
        }

        // ---- High-Risk WinRT / CsWinRT Trimming Parity Checks (Wallpaper, Acrylic, ColorPicker, FileOpenPicker, MenuFlyout, ComboBox, XamlReader, DataPackage) ----
        {
            // 1) Wallpaper decoding (BitmapDecoder -> SoftwareBitmap -> CopyToBuffer -> Blur -> WriteableBitmap -> Extract)
            string samplePng = FileInApp("controller.png");
            var decodedWall = await Wallpaper.Read(samplePng);
            Check(decodedWall.Width > 0 && decodedWall.Height > 0 && decodedWall.Pixels.Length == decodedWall.Width * decodedWall.Height * 4,
                  $"Wallpaper.Read decodes PNG via BitmapDecoder/SoftwareBitmap ({decodedWall.Width}x{decodedWall.Height})");
            int prevFrost = Look.Frost;
            Look.Frost = 35;
            await LoadPicture(samplePng, save: false);
            Check(PictureError == "" && BackgroundPhoto is { PixelWidth: > 0, PixelHeight: > 0 },
                  "LoadPicture + BlurPicture builds WriteableBitmap cleanly with zero error");
            Look.Frost = prevFrost;
            await LoadPicture("", save: false);
            Check(BackgroundPhoto == null && PictureError == "", "Clearing background picture resets WriteableBitmap cleanly");

            // 2) DesktopAcrylicController Solid -> High -> Ultra -> Solid in Dark & Light
            OpenCompanion(CompanionRoute.SettingsAppearance, toggleIfSame: false);
            await Task.Delay(80);
            bool acrylicOk = true;
            foreach (bool darkMode in new[] { true, false })
            {
                foreach (var lvl in new[] { GlassLevel.Solid, GlassLevel.High, GlassLevel.Ultra, GlassLevel.Solid })
                {
                    if (!companion!.backdrop.ApplyForSmoke(darkMode, lvl))
                        acrylicOk = false;
                }
            }
            Check(acrylicOk && !companion!.backdrop.Supported,
                  $"DesktopAcrylicController Solid->High->Ultra->Solid passes in Dark & Light (supported={Microsoft.UI.Composition.SystemBackdrops.DesktopAcrylicController.IsSupported()})");

            // 3) ColorPicker inside ContentDialog
            var colorPicker = new ColorPicker
            {
                Color = Accent,
                IsAlphaEnabled = false,
                IsAlphaSliderVisible = false,
                IsAlphaTextInputVisible = false
            };
            var colorDialog = new ContentDialog
            {
                Title = "ColorPicker Smoke",
                XamlRoot = companion.XamlRoot,
                RequestedTheme = ElementTheme.Dark,
                Content = colorPicker,
                CloseButtonText = "OK"
            };
            var dialogTask = colorDialog.ShowAsync();
            await Task.Delay(180);
            bool pickerLaidOut = colorPicker.ActualWidth > 0 && colorPicker.ActualHeight > 0;
            colorPicker.Color = Windows.UI.Color.FromArgb(255, 0x33, 0x99, 0xFF);
            bool pickerMutated = colorPicker.Color.R == 0x33 && colorPicker.Color.G == 0x99 && colorPicker.Color.B == 0xFF;
            colorDialog.Hide();
            await dialogTask;
            Check(pickerLaidOut && pickerMutated, "ColorPicker inside ContentDialog renders and mutates Color cleanly");

            // 4) Microsoft.Windows.Storage.Pickers.FileOpenPicker construction & FileTypeFilter WinRT IList<string>
            var filePicker = companion.CreatePicker(".exe", ".png");
            filePicker.SuggestedStartLocation = Microsoft.Windows.Storage.Pickers.PickerLocationId.Desktop;
            Check(filePicker.FileTypeFilter.Count == 2 &&
                  filePicker.FileTypeFilter.Contains(".exe") &&
                  filePicker.FileTypeFilter.Contains(".png") &&
                  filePicker.SuggestedStartLocation == Microsoft.Windows.Storage.Pickers.PickerLocationId.Desktop,
                  "FileOpenPicker constructs with AppWindowId and populates FileTypeFilter cleanly");

            // 5) QuickFlyout MenuFlyouts, PageComboBox dropdown popup, KeyVisual XamlReader.Load, and DataPackage
            Check(quickView.BtAudioMenuForSmoke.Items.Count >= 5 && quickView.DirectMoreMenuForSmoke.Items.Count >= 4 &&
                  quickView.VirtualSpeakerSliderForSmoke.Maximum == 100,
                  "QuickFlyout BT audio & Direct more MenuFlyout items constructed intact");
            {
                // Verify mode-aware virtualSpeakerSlider bounds & real BtAudioMenu item clicks (B3 + M4):
                // - Non-BT Wired DS5 keeps Minimum = -1 so dragging left still restores -1 (Follow System / release physical endpoint)
                // - BT Composite DS5 switches to Minimum = 0 (left edge mutes cleanly to 0% Haptics-only),
                //   clicking real BtAudioMenu Mute/Follow/Headphone items updates Edited.Speaker & label,
                //   and per-profile mute restore memory never leaks across profiles.
                static async Task ClickBtAudioMenuToggleAsync(MenuFlyout menu, FrameworkElement anchor, ToggleMenuFlyoutItem item)
                {
                    var openedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    EventHandler<object>? onOpened = null;
                    onOpened = (_, _) => openedTcs.TrySetResult();
                    menu.Opened += onOpened;
                    try
                    {
                        menu.ShowAt(anchor);
                        await openedTcs.Task.WaitAsync(TimeSpan.FromMilliseconds(1500));
                    }
                    finally { menu.Opened -= onOpened; }

                    var closedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    EventHandler<object>? onClosed = null;
                    onClosed = (_, _) => closedTcs.TrySetResult();
                    menu.Closed += onClosed;
                    try
                    {
                        var peer = new Microsoft.UI.Xaml.Automation.Peers.ToggleMenuFlyoutItemAutomationPeer(item);
                        ((Microsoft.UI.Xaml.Automation.Provider.IToggleProvider)peer).Toggle();
                        await closedTcs.Task.WaitAsync(TimeSpan.FromMilliseconds(1500));
                    }
                    finally { menu.Closed -= onClosed; }
                }

                int origIdx = index;
                var origMode = Edited.Mode;
                int origSpk = Edited.Speaker;
                var origBtAudio = Edited.BtAudio;
                var origBtMode = Edited.BluetoothMode;
                var origStatusOverride = smokeStatusOverride;
                try
                {
                    ShowQuick();
                    // A) Non-BT Wired DS5: Minimum == -1, dragging to Minimum restores -1 (Follow System)
                    smokeStatusOverride = null;
                    Mode(OutputMode.DS5, bluetoothOverride: false);
                    quickView.Render(CurrentStatusSnapshot, "");
                    await Task.Delay(50);
                    Edited.Speaker = 50;
                    quickView.Sync();
                    bool wiredMinIsNeg1 = quickView.VirtualSpeakerSliderForSmoke.Minimum == -1;
                    quickView.VirtualSpeakerSliderForSmoke.Value = -1;
                    await Task.Delay(40);
                    bool wiredRestoresAuto = Edited.Speaker == -1;

                    // B) Switch to BT Composite DS5: Minimum == 0, -1 displays at 100, dragging to Minimum mutes to 0%
                    Mode(OutputMode.DS5, bluetoothOverride: true);
                    smokeStatusOverride = Demo with
                    {
                        Mode = OutputMode.DS5,
                        Xbox = false,
                        Managed = true,
                        Note = "DS5 · Bluetooth",
                        Raw = Demo.Raw!.Value with { BT = true, Battery = 80, Charging = false }
                    };
                    quickView.Render(CurrentStatusSnapshot, "");
                    await Task.Delay(50);
                    bool btMinIsZero = quickView.VirtualSpeakerSliderForSmoke.Minimum == 0 &&
                                       Edited.Speaker == -1 &&
                                       quickView.VirtualSpeakerSliderForSmoke.Value == 100 &&
                                       quickView.BtFollowSystemVolItemForSmoke.IsChecked &&
                                       !quickView.BtMuteSpeakerItemForSmoke.IsChecked;
                    quickView.VirtualSpeakerSliderForSmoke.Value = 0;
                    await Task.Delay(40);
                    bool btMinMutesOk = Edited.Speaker == 0 &&
                                        quickView.BtMuteSpeakerItemForSmoke.IsChecked &&
                                        !quickView.BtFollowSystemVolItemForSmoke.IsChecked;

                    // C) Real BtAudioMenu clicks: Follow System restores -1; Mute toggles 60 -> 0 -> 60; Headphone updates mute label
                    await ClickBtAudioMenuToggleAsync(quickView.BtAudioMenuForSmoke, quickView.VirtualVolButtonForSmoke, quickView.BtFollowSystemVolItemForSmoke);
                    bool followMenuRestoredAuto = Edited.Speaker == -1 && quickView.BtFollowSystemVolItemForSmoke.IsChecked;

                    Edited.Speaker = 60;
                    quickView.Sync();
                    string spkMuteLabel = quickView.BtMuteSpeakerItemForSmoke.Text;
                    await ClickBtAudioMenuToggleAsync(quickView.BtAudioMenuForSmoke, quickView.VirtualVolButtonForSmoke, quickView.BtMuteSpeakerItemForSmoke);
                    bool muteMenuZeroed = Edited.Speaker == 0 && quickView.BtMuteSpeakerItemForSmoke.IsChecked;

                    // D) Per-profile isolation (M4): muting & unmuting another profile must NOT inherit Profile 0's 60%
                    bool perProfileIsolated = true;
                    if (Config.Profiles.Count >= 2)
                    {
                        int otherIdx = origIdx == 0 ? 1 : 0;
                        int otherOrigSpk = Config.Profiles[otherIdx].Speaker;
                        var otherOrigBtMode = Config.Profiles[otherIdx].BluetoothMode;
                        try
                        {
                            Select(otherIdx);
                            Mode(OutputMode.DS5, bluetoothOverride: true);
                            Edited.Speaker = -1;
                            quickView.Render(CurrentStatusSnapshot, "");
                            quickView.Sync();
                            await ClickBtAudioMenuToggleAsync(quickView.BtAudioMenuForSmoke, quickView.VirtualVolButtonForSmoke, quickView.BtMuteSpeakerItemForSmoke);
                            bool otherMuted = Edited.Speaker == 0;
                            await ClickBtAudioMenuToggleAsync(quickView.BtAudioMenuForSmoke, quickView.VirtualVolButtonForSmoke, quickView.BtMuteSpeakerItemForSmoke);
                            bool otherRestoredAuto = Edited.Speaker == -1;
                            perProfileIsolated = otherMuted && otherRestoredAuto;
                        }
                        finally
                        {
                            Config.Profiles[otherIdx].Speaker = otherOrigSpk;
                            Config.Profiles[otherIdx].BluetoothMode = otherOrigBtMode;
                            Select(origIdx);
                            quickView.Render(CurrentStatusSnapshot, "");
                            quickView.Sync();
                        }
                    }

                    // Unmuting Profile 0 restores its own remembered 60%
                    await ClickBtAudioMenuToggleAsync(quickView.BtAudioMenuForSmoke, quickView.VirtualVolButtonForSmoke, quickView.BtMuteSpeakerItemForSmoke);
                    bool unmuteRestored60 = Edited.Speaker == 60;

                    // Switching route to 3.5mm Headphone updates mute label clearly
                    await ClickBtAudioMenuToggleAsync(quickView.BtAudioMenuForSmoke, quickView.VirtualVolButtonForSmoke, quickView.BtRouteHeadphoneItemForSmoke);
                    bool hpLabelChanged = Edited.BtAudio == BtAudioRoute.Headphone &&
                                          !string.Equals(quickView.BtMuteSpeakerItemForSmoke.Text, spkMuteLabel, StringComparison.Ordinal);

                    // E) Switch back to non-BT Wired DS5: Minimum returns to -1 cleanly without mutating Edited.Speaker
                    smokeStatusOverride = null;
                    Mode(OutputMode.DS5, bluetoothOverride: false);
                    quickView.Render(CurrentStatusSnapshot, "");
                    await Task.Delay(40);
                    bool backToWiredMinNeg1 = quickView.VirtualSpeakerSliderForSmoke.Minimum == -1 && Edited.Speaker == 60;

                    Check(wiredMinIsNeg1 && wiredRestoresAuto && btMinIsZero && btMinMutesOk &&
                          followMenuRestoredAuto && muteMenuZeroed && perProfileIsolated && unmuteRestored60 &&
                          hpLabelChanged && backToWiredMinNeg1,
                          $"QuickFlyout mode-aware virtual speaker slider (wired -1..100, BT 0..100) & BtAudioMenu real clicks pass (wired={wiredMinIsNeg1}/{wiredRestoresAuto}, bt={btMinIsZero}/{btMinMutesOk}, follow={followMenuRestoredAuto}, mute={muteMenuZeroed}/{unmuteRestored60}, iso={perProfileIsolated}, hpLbl={hpLabelChanged}, back={backToWiredMinNeg1})");
                }
                finally
                {
                    smokeStatusOverride = origStatusOverride;
                    Select(origIdx);
                    Edited.Mode = origMode;
                    Edited.Speaker = origSpk;
                    Edited.BtAudio = origBtAudio;
                    Edited.BluetoothMode = origBtMode;
                    quickView.Render(CurrentStatusSnapshot, "");
                    quickView.Sync();
                }
            }
            ShowQuick();
            Mode(OutputMode.Direct);
            await Task.Delay(80);
            quickView.DirectMoreMenuForSmoke.ShowAt(quickView.DirectMoreButtonForSmoke);
            await Task.Delay(80);
            quickView.DirectMoreMenuForSmoke.Hide();

            OpenCompanion(CompanionRoute.SettingsGeneral, toggleIfSame: false);
            await Task.Delay(80);
            companion.LanguageChoice!.IsDropDownOpen = true;
            await Task.Delay(80);
            bool comboOpened = companion.LanguageChoice.IsDropDownOpen;
            companion.LanguageChoice.IsDropDownOpen = false;
            Check(comboOpened && !companion.LanguageChoice.IsDropDownOpen,
                  "PageComboBox opens and closes dropdown popup cleanly (DropDownOpened template styling intact)");

            var parsedPath = (Microsoft.UI.Xaml.Shapes.Path)Microsoft.UI.Xaml.Markup.XamlReader.Load(
                "<Path xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Data='M3,3 H17 V17 H3 Z'/>");
            Check(parsedPath.Data != null, "XamlReader.Load parses Path vector geometry cleanly");

            var dataPkg = new Windows.ApplicationModel.DataTransfer.DataPackage();
            dataPkg.SetText("DualFusion-Parity-Check");
            Check(dataPkg.GetView() != null, "Windows.ApplicationModel.DataTransfer.DataPackage constructs cleanly");

            Coordinator.CloseCompanion();
        }

        await stalledBar.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Check(System.Threading.Volatile.Read(ref barFailure)?.Contains("超时") == true, $"Game Bar activation timeout falls back without blocking WinUI (barFailure={System.Threading.Volatile.Read(ref barFailure) ?? "none"})");
        log.WriteLine("PASS smoke complete");
    }
}

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;
using System.IO;
using HidSharp;

namespace DualFusion;

sealed record Status(string Model="",string Note="",Frame? Raw=null,Output Mapped=default,
                     int Rate=0,bool Xbox=false,string Name="",string Warning="",OutputMode Mode=OutputMode.Direct,bool Managed=false,bool TouchClick=false)
{
    public string DisplayNote => string.IsNullOrEmpty(Note) ? L.T("正在扫描 USB 与蓝牙…", "Scanning USB & Bluetooth…") : Note;
    public bool WaitingForeground {get;init;}
    public bool Authoritative {get;init;}
    public bool IsAuthoritative => Authoritative || Connected;
    public bool Virtual=>Mode is not (OutputMode.Direct or OutputMode.Keyboard);
    public bool Released {get;init;}
    public bool OverlayInput {get;init;}
    public bool ProbedConnected {get;init;}
    public bool ProbedBluetooth {get;init;}
    public bool PassiveRadialReady {get;init;}
    public int PassiveBattery {get;init;} = -1;
    public bool PassiveCharging {get;init;}
    public bool PassiveBatteryFull {get;init;}
    public bool PassiveBatteryFresh {get;init;}
    public bool PassiveFull {get;init;}
    public bool PassiveReportKnown {get;init;}
    public bool PassiveFresh {get;init;}
    public bool PassiveMeasuring {get;init;}
    public bool PassiveUnavailable {get;init;}
    public bool? PassiveHeadphoneState {get;init;}
    public long DeviceGeneration {get;init;}
    public string DevicePath {get;init;} = "";
    public string FilterWarning {get;init;} = "";
    public bool XboxOneGipActive {get;init;}
    public bool XboxOneGipFallback {get;init;}
    public int ActiveImpulseStrength {get;init;}
    public bool ActiveHasCustomResistance {get;init;}
    public Guid ActiveProfileKey {get;init;}
    public ChargeEtaEstimate ChargeEta {get;init;} = ChargeEtaEstimate.None;

    public int? StabilizedBattery {get;init;}
    public bool? StabilizedCharging {get;init;}

    public bool Connected => Raw != null || ProbedConnected;
    public int EffectiveBattery => StabilizedBattery ?? (Raw is Frame rf ? rf.Battery : ((PassiveFresh || PassiveBatteryFresh) && PassiveFull ? PassiveBattery : -1));
    public bool EffectiveCharging => StabilizedCharging ?? (Raw is Frame rf ? rf.Charging : ((PassiveFresh || PassiveBatteryFresh) && PassiveFull && PassiveCharging));
    public bool EffectiveBatteryFull => Raw is Frame rf ? rf.BatteryFull : ((PassiveFresh || PassiveBatteryFresh) && PassiveFull && PassiveBatteryFull);
    public ChargeEtaEstimate EffectiveChargeEta => ChargeEta.State != ChargeEtaState.NotCharging
        ? ChargeEta
        : ChargeEtaEstimator.FromSnapshot(Model, Connected, EffectiveBattery, EffectiveCharging, EffectiveBatteryFull);
    public bool? EffectiveHeadphoneState => Raw is Frame rf ? (rf.Full ? rf.HeadphonePlugged : (bool?)null) : PassiveHeadphoneState;
    public bool EffectiveHeadphonePlugged => EffectiveHeadphoneState == true;
}

// Debounced live 3.5mm headset insertion detector (0 -> 1 edge per DeviceGeneration).
// Ignores brief BT reports (!frame.Full) and never fires spuriously on initial connect.
internal struct HeadphonePlugDetector
{
    long trackedDeviceGen;
    bool initialized;
    bool stablePlugged;
    int consecutiveCount;
    const int DebounceFrames = 3;

    public void Reset()
    {
        trackedDeviceGen = 0;
        initialized = false;
        stablePlugged = false;
        consecutiveCount = 0;
    }

    public bool Update(Frame frame, long deviceGeneration)
    {
        if (!frame.Full || deviceGeneration == 0) return false;
        if (!initialized || deviceGeneration != trackedDeviceGen)
        {
            trackedDeviceGen = deviceGeneration;
            initialized = true;
            stablePlugged = frame.HeadphonePlugged;
            consecutiveCount = 0;
            return false;
        }
        if (frame.HeadphonePlugged == stablePlugged)
        {
            consecutiveCount = 0;
            return false;
        }
        if (++consecutiveCount < DebounceFrames)
            return false;
        consecutiveCount = 0;
        stablePlugged = frame.HeadphonePlugged;
        return stablePlugged;
    }
}

// Allocation-free ~1 second sliding window rate meter for passive Direct-mode Raw Input sampling.
// Uses fixed checkpoint ring sampled every ~250 ms; requires >=950 ms baseline before reporting a stable Hz,
// and resets cleanly on >1500 ms silence or monotonic clock jumps (e.g., sleep/resume).
sealed class PassiveRateMeter
{
    struct Checkpoint { public long TimeMs; public long Total; }

    const int Capacity = 12;
    const int SampleStepMs = 250;
    const int SilenceTimeoutMs = 1500;
    const int JumpResetMs = 2600;

    readonly Checkpoint[] ring = new Checkpoint[Capacity];
    int head, count;
    long totalFrames;
    long firstFrameMs = -1;
    long lastFrameMs = -1;
    long lastCheckpointMs = -1;

    public int RateHz { get; private set; }
    public bool Fresh { get; private set; }
    public bool Measuring { get; private set; }

    public void Reset()
    {
        head = 0;
        count = 0;
        totalFrames = 0;
        firstFrameMs = -1;
        lastFrameMs = -1;
        lastCheckpointMs = -1;
        RateHz = 0;
        Fresh = false;
        Measuring = false;
    }

    public void Record(int frames, long nowMs)
    {
        if (frames <= 0)
        {
            Tick(nowMs);
            return;
        }
        if (lastFrameMs >= 0 && (nowMs < lastFrameMs || nowMs - lastFrameMs > JumpResetMs))
            Reset();

        totalFrames += frames;
        lastFrameMs = nowMs;
        Fresh = true;

        if (firstFrameMs < 0)
        {
            firstFrameMs = nowMs;
            lastCheckpointMs = nowMs;
            // Anchor baseline AFTER the initial fencepost batch so [t0, t0+1000ms] counts only elapsed intervals.
            Push(nowMs, totalFrames);
        }
        else if (nowMs - lastCheckpointMs >= SampleStepMs)
        {
            Push(nowMs, totalFrames);
            lastCheckpointMs = nowMs;
        }

        Recompute(nowMs);
    }

    public void Tick(long nowMs)
    {
        if (lastFrameMs < 0) return;
        if (nowMs < lastFrameMs || nowMs - lastFrameMs > SilenceTimeoutMs)
        {
            Reset();
            return;
        }
        if (nowMs - lastCheckpointMs >= SampleStepMs)
        {
            Push(nowMs, totalFrames);
            lastCheckpointMs = nowMs;
        }
        Recompute(nowMs);
    }

    void Push(long timeMs, long total)
    {
        ring[head] = new Checkpoint { TimeMs = timeMs, Total = total };
        head = (head + 1) % Capacity;
        if (count < Capacity) count++;
    }

    void Recompute(long nowMs)
    {
        if (firstFrameMs < 0) { RateHz = 0; Measuring = false; return; }
        long spanSinceFirst = nowMs - firstFrameMs;
        if (spanSinceFirst < 950)
        {
            RateHz = 0;
            Measuring = true;
            return;
        }

        // Find checkpoint closest to (nowMs - 1000) within [600 ms, 1400 ms] ago.
        int bestIdx = -1;
        long bestDiff = long.MaxValue;
        for (int i = 0; i < count; i++)
        {
            var cp = ring[i];
            long dt = nowMs - cp.TimeMs;
            if (dt < 600 || dt > 1400) continue;
            long diff = Math.Abs(dt - 1000);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                bestIdx = i;
            }
        }

        if (bestIdx < 0)
        {
            // Fall back to oldest checkpoint within valid window.
            for (int i = 0; i < count; i++)
            {
                var cp = ring[i];
                long dt = nowMs - cp.TimeMs;
                if (dt >= 500 && dt <= 2000 && dt > bestDiff || (bestIdx < 0 && dt >= 500 && dt <= 2000))
                {
                    bestDiff = dt;
                    bestIdx = i;
                }
            }
        }

        if (bestIdx >= 0)
        {
            var anchor = ring[bestIdx];
            long dt = nowMs - anchor.TimeMs;
            long df = totalFrames - anchor.Total;
            RateHz = dt > 0 && df >= 0 ? (int)Math.Round(df * 1000.0 / dt) : 0;
            Measuring = false;
        }
        else
        {
            RateHz = 0;
            Measuring = true;
        }
    }
}

// Captured after submission. A missing target must never look like a successful remap.
readonly record struct Operation(Frame? Raw,OutputMode Mode=OutputMode.Direct,Output Sent=default,
    bool Touch=false,bool Shortcut=false,string? Keys=null,bool Waiting=false,
    DateTimeOffset Received=default,DateTimeOffset Submitted=default,int HoldStarted=0);

sealed class Engine : IDisposable
{
    const int RadialOpenAckTimeoutMs = 1500;

    readonly Thread worker;
    readonly ManualResetEvent stop=new(false);
    readonly CancellationTokenSource stopCts=new();
    readonly AutoResetEvent engineWake=new(false);
    readonly object compositeWakeGate=new();
    AutoResetEvent? activeCompositeWake;
    long compositeSessionGen;
    volatile string btAudioWarning="";
    readonly object radialGate=new();
    readonly RadialDetector radialDetector=new();
    readonly MuteTapDetector muteTap=new();
    readonly PsChordGuard chordGuard=new();
    HeadphonePlugDetector headphoneDetector;
    readonly BatteryStabilizer batteryStabilizer=new();
    readonly ChargeEtaEstimator chargeEta=new();
    public readonly RadialReducer Radial=new();
    public readonly TelemetryCollector Telemetry=new();

    volatile Profile desiredProfile=new();
    public Profile Desired
    {
        get => desiredProfile;
        set { desiredProfile = value; Wake(); }
    }
    public volatile Status Current=new();
    public volatile Action<Operation>? ObserveInput;
    public volatile RadialTrigger RadialMode=RadialTrigger.MuteHold;
    public volatile Action<long>? RadialOpenRequested;
    public volatile Action<long>? RadialCloseRequested;
    public volatile Action? RadialWakeUi;
    public volatile Action? PhysicalMicTapRequested;
    public volatile Action? PhysicalHeadphonePluggedRequested;
    int pendingHeadphonePlug;
    public bool ConsumePendingHeadphonePlug() => Interlocked.Exchange(ref pendingHeadphonePlug, 0) != 0;
    int takeoverRecoveryRequested;
    int takeoverRecoveredByEngine;
    public bool TakeoverRecoveredByEngine => Volatile.Read(ref takeoverRecoveredByEngine) != 0;
    bool IsTakeoverRecoveryPending => Volatile.Read(ref takeoverRecoveryRequested) != 0;
    public void RequestTakeoverRecovery()
    {
        Interlocked.Exchange(ref takeoverRecoveryRequested, 1);
        Wake();
    }
    internal static bool TryServiceTakeoverRecovery(
        ref int requestFlag,
        ref int recoveredFlag,
        bool filterActive,
        bool stopping,
        bool quiescing,
        Func<bool> recover)
    {
        if (filterActive || stopping || quiescing) return false;
        if (Interlocked.Exchange(ref requestFlag, 0) == 0) return false;
        bool ok = false;
        try { ok = recover(); }
        catch { ok = false; }
        if (ok) Volatile.Write(ref recoveredFlag, 1);
        return ok;
    }
    void RaisePhysicalHeadphonePlugged()
    {
        AudioGuard.SetPhysicalHeadphoneSafetyState(1);
        Interlocked.Exchange(ref pendingHeadphonePlug, 1);
        PhysicalHeadphonePluggedRequested?.Invoke();
    }
    public volatile Action<string, int>? BtIdleDisconnected;
    int btIdleDisconnectMinutes;
    public int BtIdleDisconnectMinutes
    {
        get => Volatile.Read(ref btIdleDisconnectMinutes);
        set
        {
            int next = BtIdleTracker.NormalizeMinutes(value);
            if (Interlocked.Exchange(ref btIdleDisconnectMinutes, next) != next)
                Wake();
        }
    }
    int btAntiSniffEnabled = 1;
    public bool BtAntiSniffEnabled
    {
        get => Volatile.Read(ref btAntiSniffEnabled) != 0;
        set
        {
            int next = value ? 1 : 0;
            if (Interlocked.Exchange(ref btAntiSniffEnabled, next) != next)
            {
                if (!value) activeBtPacer?.NotifyAntiSniffHint(false, 0, false, 0);
                Wake();
            }
        }
    }
    long btKeepAliveSent;
    long btEnhancedRetries;
    public long BtKeepAliveSent => Interlocked.Read(ref btKeepAliveSent) + (activeBtPacer?.PacketsKeepAliveSent ?? 0);
    public long BtEnhancedRetries => Interlocked.Read(ref btEnhancedRetries);
    public volatile bool Calibrate,Restart,GameBarFocused,TelemetryRequested,IsPaused;
    volatile bool diagnosticsRequested;
    long diagnosticsAntiSniffGen;
    public bool DiagnosticsRequested
    {
        get => diagnosticsRequested;
        set
        {
            if (diagnosticsRequested != value)
            {
                long nextGen = Interlocked.Increment(ref diagnosticsAntiSniffGen);
                diagnosticsRequested = value;
                if (value) Wake();
                else activeBtPacer?.RevokeDiagnosticsAntiSniffLease(nextGen);
            }
        }
    }
    public volatile bool GyroCalibrating,GyroCalibrated;
    public long TriggerLoadTestUntil;
    int deviceChangeEpoch;
    volatile BluetoothPacer? activeBtPacer;
    public void Wake() { try { engineWake.Set(); } catch { } }
    void SignalCompositeAudioWake()
    {
        lock (compositeWakeGate)
        {
            try { activeCompositeWake?.Set(); } catch { }
        }
    }
    readonly object defaultAudioGate = new();
    DefaultAudioSnapshot lastNonDsAudioDefaults = DefaultAudioSnapshot.Empty;
    int refreshingDefaults;
    public DefaultAudioSnapshot LastNonDualSenseAudioDefaults
    {
        get { lock (defaultAudioGate) return lastNonDsAudioDefaults; }
    }
    void RefreshNonDualSenseDefaultsAsync()
    {
        if (Interlocked.CompareExchange(ref refreshingDefaults, 1, 0) != 0) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                var snap = AudioGuard.CaptureNonDualSenseDefaults();
                lock (defaultAudioGate)
                {
                    lastNonDsAudioDefaults = AudioGuard.MergeDefaultSnapshots(snap, lastNonDsAudioDefaults);
                }
            }
            catch { }
            finally { Volatile.Write(ref refreshingDefaults, 0); }
        });
    }
    public void NotifyDeviceChange()
    {
        AudioGuard.InvalidateCache();
        RefreshNonDualSenseDefaultsAsync();
        Interlocked.Increment(ref deviceChangeEpoch);
        SignalCompositeAudioWake();
        Wake();
    }
    public void RecheckCompositeAudio()
    {
        AudioGuard.InvalidateCache();
        SignalCompositeAudioWake();
        Wake();
    }

    // Backoff schedule for composite DS5 virtual audio endpoint monitoring:
    // fast retries during initial 20 s mount window, moderate retries for 1 min while still mounting
    // or showing a warning, and low-churn steady-state polling thereafter (WM_DEVICECHANGE / RecheckCompositeAudio still wake immediately).
    internal static int ComputeCompositeAudioPollMs(bool stillMounting, long elapsedSinceMountMs, bool hasWarning)
    {
        if (stillMounting)
            return elapsedSinceMountMs < 20_000 ? 1500 : elapsedSinceMountMs < 60_000 ? 5000 : 15000;
        if (hasWarning)
            return elapsedSinceMountMs < 60_000 ? 5000 : 15000;
        return 60000;
    }
    public BtDebugSnapshot GetBtDebugSnapshot() => activeBtPacer?.GetDebugSnapshot() ?? default;
    volatile bool activeUsbBridge;
    volatile bool activeVirtualSession;
    volatile bool activeKeyboardSession;
    volatile bool btIdleDisconnecting;
    readonly object hardwareOpGate = new();
    int activeBtDisconnectOps;
    int activeTrimOps;
    int activeDirectUsbRestoreOps;
    bool disposing;
    bool workerStarted;
    bool reclaimReserved;
    bool reclaimQuiesceRequested;
    bool reclaimQuiesced;
    int reclaimQuiescePendingFlag;
    readonly object btIdleTransferGate = new();
    string pendingBtIdleSeedPath = "";
    long pendingBtIdleSeedElapsedMs;
    string snapBtIdlePath = "";
    long snapBtIdleSinceMs = -1;
    long snapBtIdleLastObsMs = -1;
    long snapBtIdleEpoch;
    bool snapBtIdleTracking;

    public bool IsUsbAudioBridgeActive => activeUsbBridge;
    public bool IsVirtualSessionActive => activeVirtualSession;
    public bool IsKeyboardSessionActive => activeKeyboardSession;
    public bool IsBtIdleDisconnecting => btIdleDisconnecting;
    public bool IsMemoryTrimActive { get { lock (hardwareOpGate) return activeTrimOps > 0; } }
    public bool IsDirectUsbRestoreActive { get { lock (hardwareOpGate) return activeDirectUsbRestoreOps > 0; } }
    public bool IsHidHideActive => filter.Active;
    public bool IsBtPacerActive => activeBtPacer != null;

    internal bool IsReclaimQuiescePending => Volatile.Read(ref reclaimQuiescePendingFlag) != 0;

    internal bool TryBeginBtIdleDisconnectOp()
    {
        lock (hardwareOpGate)
        {
            if (disposing || reclaimReserved || activeTrimOps > 0 || activeDirectUsbRestoreOps > 0) return false;
            activeBtDisconnectOps++;
            btIdleDisconnecting = true;
            return true;
        }
    }

    internal void EndBtIdleDisconnectOp()
    {
        lock (hardwareOpGate)
        {
            if (activeBtDisconnectOps > 0 && --activeBtDisconnectOps == 0)
                btIdleDisconnecting = false;
        }
    }

    internal bool TryBeginMemoryTrimOp()
    {
        lock (hardwareOpGate)
        {
            if (disposing || reclaimReserved || activeBtDisconnectOps > 0 || btIdleDisconnecting || activeDirectUsbRestoreOps > 0)
                return false;
            activeTrimOps++;
            return true;
        }
    }

    internal void EndMemoryTrimOp()
    {
        lock (hardwareOpGate)
        {
            if (activeTrimOps > 0) activeTrimOps--;
        }
    }

    internal bool TryAcquireReclaimReservation()
    {
        lock (hardwareOpGate)
        {
            if (disposing || reclaimReserved || activeBtDisconnectOps > 0 || btIdleDisconnecting || activeTrimOps > 0 || activeDirectUsbRestoreOps > 0)
                return false;
            reclaimReserved = true;
            return true;
        }
    }

    internal void SetWorkerStartedForTesting(bool value)
    {
        lock (hardwareOpGate) workerStarted = value;
    }

    internal bool TryQuiesceForReclaim(int timeoutMs = 400)
    {
        long span = Math.Clamp(timeoutMs, 50, 2000);
        long deadline = Environment.TickCount64 + span;
        lock (hardwareOpGate)
        {
            if (disposing || reclaimReserved || activeBtDisconnectOps > 0 || btIdleDisconnecting || activeTrimOps > 0 || activeDirectUsbRestoreOps > 0)
                return false;
            reclaimReserved = true;
            if (!workerStarted)
                return true;
            reclaimQuiesceRequested = true;
            reclaimQuiesced = false;
            Volatile.Write(ref reclaimQuiescePendingFlag, 1);
        }
        Wake();
        lock (hardwareOpGate)
        {
            while (!reclaimQuiesced && !disposing && reclaimQuiesceRequested)
            {
                long rem = deadline - Environment.TickCount64;
                if (rem <= 0) break;
                Monitor.Wait(hardwareOpGate, (int)Math.Min(rem, 50));
            }
            if (reclaimQuiesced && !disposing && reclaimQuiesceRequested)
                return true;
            reclaimReserved = false;
            reclaimQuiesceRequested = false;
            reclaimQuiesced = false;
            Volatile.Write(ref reclaimQuiescePendingFlag, 0);
            Monitor.PulseAll(hardwareOpGate);
            return false;
        }
    }

    internal bool WaitAtReclaimBarrier(Action? beforeAcknowledge = null)
    {
        if (!IsReclaimQuiescePending) return false;
        lock (hardwareOpGate)
        {
            if (!reclaimQuiesceRequested || disposing) return false;
        }
        beforeAcknowledge?.Invoke();
        lock (hardwareOpGate)
        {
            if (!reclaimQuiesceRequested || disposing) return false;
            reclaimQuiesced = true;
            Monitor.PulseAll(hardwareOpGate);
            while (reclaimQuiesceRequested && !disposing)
                Monitor.Wait(hardwareOpGate, 100);
            reclaimQuiesced = false;
            Monitor.PulseAll(hardwareOpGate);
            return true;
        }
    }

    internal void ReleaseReclaimReservation()
    {
        lock (hardwareOpGate)
        {
            reclaimReserved = false;
            reclaimQuiesceRequested = false;
            reclaimQuiesced = false;
            Volatile.Write(ref reclaimQuiescePendingFlag, 0);
            Monitor.PulseAll(hardwareOpGate);
        }
    }

    internal void SeedBtIdleTransfer(string? devicePath, long elapsedMs)
    {
        lock (btIdleTransferGate)
        {
            if (string.IsNullOrWhiteSpace(devicePath) || elapsedMs <= 0)
            {
                pendingBtIdleSeedPath = "";
                pendingBtIdleSeedElapsedMs = 0;
            }
            else
            {
                pendingBtIdleSeedPath = devicePath.Trim();
                pendingBtIdleSeedElapsedMs = Math.Min(elapsedMs, 86_400_000L);
            }
        }
    }

    void ApplyPendingBtIdleSeed(BtIdleTracker tracker)
    {
        string path;
        long elapsed;
        lock (btIdleTransferGate)
        {
            path = pendingBtIdleSeedPath;
            elapsed = pendingBtIdleSeedElapsedMs;
            pendingBtIdleSeedPath = "";
            pendingBtIdleSeedElapsedMs = 0;
        }
        if (elapsed > 0 && !string.IsNullOrEmpty(path))
            tracker.SeedIdleElapsed(path, elapsed);
    }

    void SyncBtIdleSnapshot(BtIdleTracker tracker)
    {
        lock (btIdleTransferGate)
        {
            snapBtIdleTracking = tracker.IsTracking;
            snapBtIdlePath = tracker.TrackedPath;
            snapBtIdleSinceMs = tracker.IdleSinceMs;
            snapBtIdleLastObsMs = tracker.LastObservedFrameMs;
            snapBtIdleEpoch = tracker.ActivityEpoch;
        }
    }

    internal void CaptureBtIdleReclaimSnapshot(
        long nowMs,
        out bool hasTransfer,
        out string devicePath,
        out long elapsedMs,
        out long activityEpoch)
    {
        lock (btIdleTransferGate)
        {
            activityEpoch = snapBtIdleEpoch;
            if (snapBtIdleTracking &&
                snapBtIdleLastObsMs >= 0 &&
                nowMs >= snapBtIdleSinceMs &&
                nowMs >= snapBtIdleLastObsMs &&
                nowMs - snapBtIdleLastObsMs <= BtIdleTracker.ObservationStaleMs &&
                !string.IsNullOrWhiteSpace(snapBtIdlePath))
            {
                long elapsed = nowMs - snapBtIdleSinceMs;
                if (elapsed > 0)
                {
                    hasTransfer = true;
                    devicePath = snapBtIdlePath;
                    elapsedMs = Math.Min(elapsed, 86_400_000L);
                    return;
                }
            }
            hasTransfer = false;
            devicePath = "";
            elapsedMs = 0;
        }
    }

    internal bool TryCaptureBtIdleTransfer(long nowMs, out string devicePath, out long elapsedMs)
    {
        CaptureBtIdleReclaimSnapshot(nowMs, out bool hasTransfer, out devicePath, out elapsedMs, out _);
        return hasTransfer;
    }
    public bool RadialOpening => radialOpening;
    public bool HasActiveImpulseOrLoadTest => pendingImpulseTest != null
        || Interlocked.Read(ref PulseUntil) > Environment.TickCount64
        || Interlocked.Read(ref TriggerLoadTestUntil) > Environment.TickCount64;
    public bool IsGuideOpening => Interlocked.Read(ref GuideUntil) > Environment.TickCount64;
    public void InjectBtHapticsTest(int durationMs = 800) => activeBtPacer?.InjectHapticsTest(durationMs);
    public void InjectBtSpeakerTest(int durationMs = 800) => activeBtPacer?.InjectSpeakerTest(durationMs);
    public void InjectBtTriggerTest(int durationMs = 2500) => activeBtPacer?.InjectTriggerTest(durationMs);
    public void ForceBtVoiceCoilInit() => activeBtPacer?.ForceVoiceCoilInit();
    public void TestTriggerLoad(int durationMs = 2000)
    {
        Interlocked.Exchange(ref TriggerLoadTestUntil, Environment.TickCount64 + Math.Clamp(durationMs, 400, 5000));
        Wake();
    }

    internal sealed record ImpulseTestRequest(long Revision, int LeftPct, int RightPct, int StrengthPct, long UntilMs, long OwnerGeneration);

    internal static (bool wantTest, bool changed, long nextRev) EvaluateImpulseRequest(
        ImpulseTestRequest? req,
        bool allowXbox,
        bool loadTestActive,
        long currentXboxGen,
        long wallNow,
        bool prevActive,
        long prevRev)
    {
        bool want = !loadTestActive && allowXbox && currentXboxGen != 0 && req != null && req.OwnerGeneration == currentXboxGen && wallNow < req.UntilMs;
        bool changed = want != prevActive || (want && req!.Revision != prevRev);
        return (want, changed, want ? req!.Revision : 0);
    }

    internal static bool TryClearExpiredPhysicalImpulse(
        bool expiredLoad,
        bool expiredTest,
        bool expiredGip,
        bool pendingZero,
        Func<bool> writeRestore,
        ref bool loadActive,
        ref bool testActive,
        ref long testRev,
        ref bool hwActive,
        ref bool pending)
    {
        if (!(expiredLoad || expiredTest || expiredGip || pendingZero)) return false;
        if (writeRestore())
        {
            if (expiredLoad) loadActive = false;
            if (expiredTest) { testActive = false; testRev = 0; }
            hwActive = false;
            pending = false;
            return true;
        }
        pending = true;
        return false;
    }

    long impulseTestRev;
    long nextXboxSessionGen;
    long activeXboxSessionGen;
    volatile ImpulseTestRequest? pendingImpulseTest;
    volatile IImpulseTarget? activeImpulseTarget;

    public ImpulseTriggerTelemetry GetXboxOneGipTelemetry() => activeImpulseTarget?.GetImpulseTelemetry() ?? default;
    public long ActiveXboxSessionGeneration => Volatile.Read(ref activeXboxSessionGen);

    public bool TestImpulseTriggers(int leftPct, int rightPct, int durationMs = 700, int strengthPct = -1, long expectedOwnerGen = 0)
    {
        int l = Math.Clamp(leftPct, 0, 100);
        int r = Math.Clamp(rightPct, 0, 100);
        if ((l == 0 && r == 0) || durationMs <= 0)
        {
            pendingImpulseTest = null;
            Wake();
            return true;
        }
        long ownerGen = Volatile.Read(ref activeXboxSessionGen);
        if (ownerGen == 0 || (expectedOwnerGen != 0 && ownerGen != expectedOwnerGen))
        {
            if (expectedOwnerGen == 0) pendingImpulseTest = null;
            return false;
        }
        int s = strengthPct < 0 ? -1 : Math.Clamp(strengthPct, 0, 100);
        pendingImpulseTest = new ImpulseTestRequest(
            Interlocked.Increment(ref impulseTestRev),
            l, r, s,
            Environment.TickCount64 + Math.Clamp(durationMs, 150, 3000),
            expectedOwnerGen != 0 ? expectedOwnerGen : ownerGen);
        Wake();
        return true;
    }

    long radialEpochCounter;
    long activeRadialEpoch;
    long radialOpeningAtMs;
    long deviceGenCounter;
    long AdvanceDeviceGeneration()
    {
        AudioGuard.SetPhysicalHeadphoneSafetyState(-1);
        return Interlocked.Increment(ref deviceGenCounter);
    }
    long manualMicGen;
    readonly object renderBaselineGate = new();
    long renderBaselineGen;
    int pendingBaselineSetPct = -1;
    int pendingBaselineClampPct = int.MaxValue;
    long micLedGen;
    long directMicLedGen;
    int desiredMicLed = -1; // -1 = unset, 0 = LED off (unmuted), 1 = solid orange (muted)
    volatile bool radialOpening;
    volatile bool radialOpen;
    int lastObservedBits;
    bool started;

    public bool RadialOpen => radialOpen;
    public long ActiveRadialEpoch => Interlocked.Read(ref activeRadialEpoch);
    public void NotifyManualMicToggle() => Interlocked.Increment(ref manualMicGen);
    public void NotifyPersistentRenderBaseline(int percent, bool clampOnly)
    {
        int clamped = Math.Clamp(percent, 0, 100);
        lock (renderBaselineGate)
        {
            if (clampOnly)
            {
                pendingBaselineClampPct = Math.Min(pendingBaselineClampPct, clamped);
                if (pendingBaselineSetPct > clamped) pendingBaselineSetPct = clamped;
            }
            else
            {
                pendingBaselineSetPct = AudioGuard.IsPhysicalHeadphoneSafetyActive
                    ? Math.Min(clamped, AudioGuard.SafeHeadphoneMaxPercent)
                    : clamped;
            }
            renderBaselineGen++;
        }
        Wake();
    }
    void SyncRenderBaseline(AudioGuard guard, ref long seenGen)
    {
        int setPct;
        int clampPct;
        lock (renderBaselineGate)
        {
            if (renderBaselineGen == seenGen) return;
            seenGen = renderBaselineGen;
            setPct = pendingBaselineSetPct;
            clampPct = pendingBaselineClampPct;
            pendingBaselineSetPct = -1;
            pendingBaselineClampPct = int.MaxValue;
        }
        if (setPct >= 0) guard.AdoptSavedRenderBaseline(setPct, clampOnly: false);
        if (clampPct <= 100) guard.AdoptSavedRenderBaseline(clampPct, clampOnly: true);
    }
    internal static bool CanWriteDirectUsbRestore(
        Status s,
        long expectedDeviceGen,
        out string normalizedPath,
        Func<string, bool>? isPhysicalCheck = null)
    {
        normalizedPath = "";
        if (!s.Released || !s.ProbedConnected || s.Mode != OutputMode.Direct)
            return false;
        if (s.ProbedBluetooth || (s.Raw is Frame rf && rf.BT))
            return false;
        if (expectedDeviceGen > 0 && s.DeviceGeneration != expectedDeviceGen)
            return false;
        if (string.IsNullOrWhiteSpace(s.DevicePath))
            return false;
        if (!Reports.IsPhysicalUsbDualSensePath(s.DevicePath, isPhysicalCheck))
            return false;
        normalizedPath = Reports.NormalizeDevicePath(s.DevicePath);
        return normalizedPath.Length > 0;
    }

    public bool TryWriteDirectUsbRestoreAudioHaptics(long expectedDeviceGen = 0) =>
        TryWriteDirectUsbRestoreAudioHapticsCore(expectedDeviceGen);

    internal bool TryWriteDirectUsbRestoreAudioHapticsCore(
        long expectedDeviceGen = 0,
        int timeoutMs = 150,
        Func<string, bool>? isPhysicalCheck = null,
        Func<string, Stream?>? openStreamOverride = null)
    {
        // Pre-validate physical USB DualSense/Edge identity outside hardwareOpGate (avoids devnode syscalls under lock).
        if (!CanWriteDirectUsbRestore(Current, expectedDeviceGen, out string normPath, isPhysicalCheck))
            return false;

        int leaseDone = 0;
        Task? deferredCleanup = null;
        Func<bool>? deferredFail = null;
        Func<bool> leaseSettledCheck = () => Volatile.Read(ref leaseDone) != 0 && (Volatile.Read(ref deferredCleanup) is not { } dt || dt.IsCompleted);
        Func<bool> leaseFailureCheck = () => Volatile.Read(ref deferredFail) is { } df && df();

        // Atomic admission under hardwareOpGate (mutually exclusive with reclaim/quiesce/shutdown/trim/BT-disconnect,
        // zero I/O or syscalls under lock): verify Direct USB state, generation, and path identity, increment
        // activeDirectUsbRestoreOps, and register the UnsettledCleanupTracker lease BEFORE opening HID (B2-R3 / AGENTS.md §4.3).
        lock (hardwareOpGate)
        {
            if (disposing || reclaimReserved || reclaimQuiesceRequested || IsReclaimQuiescePending ||
                activeBtDisconnectOps > 0 || btIdleDisconnecting || activeTrimOps > 0 || stop.WaitOne(0))
                return false;
            if (IsPaused || IsVirtualSessionActive || IsKeyboardSessionActive || Desired.ForTransport(false).Mode != OutputMode.Direct)
                return false;
            var live = Current;
            if (!live.Released || !live.ProbedConnected || live.Mode != OutputMode.Direct ||
                live.ProbedBluetooth || (live.Raw is Frame rf && rf.BT) ||
                (expectedDeviceGen > 0 && live.DeviceGeneration != expectedDeviceGen) ||
                !Reports.NormalizeDevicePath(live.DevicePath).Equals(normPath, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            activeDirectUsbRestoreOps++;
            unsettledCleanups.Record(normPath, leaseSettledCheck, leaseFailureCheck);
        }

        int opReleased = 0;
        void ReleaseHardwareOpLeaseOnce()
        {
            if (Interlocked.Exchange(ref opReleased, 1) != 0) return;
            lock (hardwareOpGate)
            {
                if (activeDirectUsbRestoreOps > 0) activeDirectUsbRestoreOps--;
                Monitor.PulseAll(hardwareOpGate);
            }
        }

        try
        {
            var outcome = Reports.TryWriteUsbRestoreAudioHapticsTracked(
                normPath,
                isBluetooth: false,
                timeoutMs: timeoutMs,
                isPhysicalCheck: isPhysicalCheck,
                openStreamOverride: openStreamOverride);
            // Publish deferred failure probe & cleanup task BEFORE releasing leaseDone so UnsettledCleanupTracker
            // can never observe leaseDone == 1 with null deferred state during the handoff window.
            Volatile.Write(ref deferredFail, outcome.HasCloseFailure);
            Volatile.Write(ref deferredCleanup, outcome.DeferredCleanupTask);
            return outcome.Succeeded;
        }
        finally
        {
            var cleanupTask = Volatile.Read(ref deferredCleanup);
            bool transferredToCleanup = false;
            if (cleanupTask != null)
            {
                try
                {
                    _ = cleanupTask.ContinueWith(
                        _ => ReleaseHardwareOpLeaseOnce(),
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                    transferredToCleanup = true;
                }
                catch
                {
                    transferredToCleanup = false;
                }
            }
            Volatile.Write(ref leaseDone, 1);
            if (cleanupTask == null && Volatile.Read(ref deferredFail) == null)
                unsettledCleanups.RemoveSettled(normPath, leaseSettledCheck, leaseFailureCheck);
            if (!transferredToCleanup)
                ReleaseHardwareOpLeaseOnce();
        }
    }

    internal bool HasUnsettledCleanupForTesting(string devicePath, Func<string, bool>? isDevicePresent = null) =>
        unsettledCleanups.HasUnsettled(Reports.NormalizeDevicePath(devicePath), isDevicePresent ?? Reports.IsDevicePresent);

    public void SetMicLed(bool muted, bool alreadyWritten = false, bool force = false, bool directWrite = false)
    {
        int next = muted ? 1 : 0;
        int prev = Interlocked.Exchange(ref desiredMicLed, next);
        if (!alreadyWritten && (force || prev != next))
        {
            Interlocked.Increment(ref micLedGen);
            if (directWrite) Interlocked.Increment(ref directMicLedGen);
            Wake();
        }
    }

    long suspendUntil;
    public void SuspendForRestart(int ms = 1200)
    {
        Interlocked.Exchange(ref suspendUntil, Environment.TickCount64 + Math.Clamp(ms, 200, 5000));
        Restart = true;
        Wake();
    }
    public volatile bool UseGameBarShortcut=GuideSwitch.SystemEnabled()==false;
    public long GuideUntil;
    public long PulseUntil;
    int pulseMotors=0x6565;
    public void TestRumble(int motors){
        Interlocked.Exchange(ref pulseMotors,motors & 0xffff);
        Interlocked.Exchange(ref PulseUntil,Environment.TickCount64+350);
    }

    public bool ConfirmRadialOpen(long epoch, OutputMode[] modes, OutputMode currentMode, int intensity, bool allowIntensity)
    {
        lock (radialGate)
        {
            if (epoch != activeRadialEpoch || !radialOpening) return false;
            radialOpening = false;
            radialOpen = true;
            Radial.Begin(epoch, modes, currentMode, intensity, allowIntensity, Volatile.Read(ref lastObservedBits), Environment.TickCount64);
            return true;
        }
    }

    public void RejectRadialOpen(long epoch)
    {
        lock (radialGate)
        {
            if (epoch != activeRadialEpoch) return;
            radialOpening = false;
            radialOpen = false;
            Radial.Stop(epoch);
        }
    }

    public long BeginUiRadial(OutputMode[] modes, OutputMode currentMode, int intensity, bool allowIntensity)
    {
        lock (radialGate)
        {
            long epoch = Interlocked.Increment(ref radialEpochCounter);
            Interlocked.Exchange(ref activeRadialEpoch, epoch);
            radialOpening = false;
            radialOpen = true;
            Radial.Begin(epoch, modes, currentMode, intensity, allowIntensity, Volatile.Read(ref lastObservedBits), Environment.TickCount64);
            return epoch;
        }
    }

    public void EndRadial(long epoch)
    {
        lock (radialGate)
        {
            if (epoch != 0 && epoch != activeRadialEpoch) return;
            int held = Radial.HeldBits | Volatile.Read(ref lastObservedBits);
            chordGuard.SuppressUntilRelease(held);
            radialOpening = false;
            radialOpen = false;
            Radial.Stop();
        }
    }

    string error="";
    Profile? failedExclusive;
    WiredSonyFailureLatch wiredSonyLatch;
    volatile bool gipFailedPersistent;

    // Device-, generation-, and arrival-timestamp-scoped latch preventing infinite HidHide cloak/cycle loops
    // when wired USB DS5/DSE repeatedly fails after prerequisites pass (VirtualSense creation, persistent
    // pre-session InputStream errors, or post-cloak re-acquisition timeouts), while immediately invalidating
    // on controller swap, unplug/replug (including quick same-port replug via DEVPKEY_Device_LastArrivalDate),
    // transport switch to BT, profile change, or explicit Restart.
    internal struct WiredSonyFailureLatch
    {
        public const long SelfCycleGraceMs = 1_500;
        public const int PersistentPreSessionThreshold = 2;

        Profile? rawProfile;
        string devicePath;
        long deviceGeneration;
        string error;
        long armedArrivalFileTime;
        int armedDeviceChangeEpoch;
        int selfCycleEpochBudget;
        long selfCycleGraceUntilMs;
        int preSessionFailCount;
        Profile? preSessionFailProfile;
        string preSessionFailPath;
        long preSessionFailGen;

        public readonly bool IsLatched => rawProfile != null;
        public readonly string Error => error ?? "";
        public readonly bool HasArrivalEvidence => armedArrivalFileTime != 0;
        public readonly long SelfCycleGraceUntilMs => selfCycleGraceUntilMs;

        public void Clear() => this = default;

        public void ClearPreSessionFailures()
        {
            preSessionFailCount = 0;
            preSessionFailProfile = null;
            preSessionFailPath = "";
            preSessionFailGen = 0;
        }

        public void Arm(
            Profile? raw,
            string normalizedPath,
            long devGen,
            string err,
            long arrivalFileTime,
            int deviceChangeEpoch,
            long nowMs,
            bool actuallyCycled)
        {
            rawProfile = raw;
            devicePath = normalizedPath ?? "";
            deviceGeneration = devGen;
            error = err ?? "";
            armedArrivalFileTime = arrivalFileTime;
            armedDeviceChangeEpoch = deviceChangeEpoch;
            selfCycleEpochBudget = actuallyCycled ? 1 : 0;
            selfCycleGraceUntilMs = actuallyCycled ? nowMs + SelfCycleGraceMs : 0;
            ClearPreSessionFailures();
        }

        public bool MatchesOrInvalidate(
            bool isBluetooth,
            Profile raw,
            string normalizedPath,
            long devGen,
            long currentArrivalFileTime,
            int currentEpoch,
            long nowMs)
        {
            if (rawProfile == null) return false;
            if (isBluetooth ||
                !ReferenceEquals(rawProfile, raw) ||
                devGen != deviceGeneration ||
                !string.Equals(devicePath, normalizedPath, StringComparison.OrdinalIgnoreCase))
            {
                Clear();
                return false;
            }
            // Primary ground truth: DEVPKEY_Device_LastArrivalDate advances on any genuine physical
            // disconnect/reconnect (even a quick same-port replug inside the grace window) while staying
            // unchanged across delayed self-cycle notifications and unrelated USB device events.
            if (armedArrivalFileTime != 0 && currentArrivalFileTime != 0)
            {
                if (currentArrivalFileTime != armedArrivalFileTime)
                {
                    Clear();
                    return false;
                }
                armedDeviceChangeEpoch = currentEpoch;
                return true;
            }
            // Fallback when LastArrivalDate is unavailable: absorb at most ONE single-step (+1) trailing
            // self-cycle epoch bump during the grace window; delta >= 2 (unplug+replug) or any second/post-grace
            // epoch change immediately invalidates the latch. (Note: on systems without LastArrivalDate, if Windows
            // coalesces a physical removal+arrival into a single WM_DEVICECHANGE inside the 1500 ms grace window,
            // it cannot be distinguished from a self-cycle without a subsequent notification or Restart.)
            if (currentEpoch != armedDeviceChangeEpoch)
            {
                int delta = unchecked(currentEpoch - armedDeviceChangeEpoch);
                if (selfCycleEpochBudget > 0 && selfCycleGraceUntilMs != 0 && nowMs < selfCycleGraceUntilMs && delta == 1)
                {
                    selfCycleEpochBudget--;
                    armedDeviceChangeEpoch = currentEpoch;
                    return true;
                }
                Clear();
                return false;
            }
            return true;
        }

        public bool RecordPreSessionFailure(Profile raw, string normalizedPath, long devGen, bool deviceStillPresent)
        {
            if (!deviceStillPresent)
            {
                Clear();
                return false;
            }
            if (ReferenceEquals(preSessionFailProfile, raw) &&
                preSessionFailGen == devGen &&
                string.Equals(preSessionFailPath, normalizedPath, StringComparison.OrdinalIgnoreCase))
            {
                preSessionFailCount++;
            }
            else
            {
                preSessionFailProfile = raw;
                preSessionFailPath = normalizedPath ?? "";
                preSessionFailGen = devGen;
                preSessionFailCount = 1;
            }
            return preSessionFailCount >= PersistentPreSessionThreshold;
        }

        public readonly bool IsWithinSelfCycleGrace(long nowMs) =>
            rawProfile != null && selfCycleGraceUntilMs != 0 && nowMs < selfCycleGraceUntilMs;
    }

    // Pure fallback policy for virtual Sony (DS5/DSE/DS4) startup/prerequisite failure:
    // - Wired USB DS5/DSE NEVER falls back to XInput (the physical USB DualSense already provides full native
    //   gyro, touchpad, adaptive triggers, and 4ch acoustic haptics in Direct mode; cloaking it to emulate Xbox 360
    //   destroys native DualSense support in Steam and native games).
    // - Bluetooth DS5/DSE and DS4 retain existing HidHide+ViGEmBus XInput safety fallback.
    internal static bool ShouldFallbackSonyToXInput(
        OutputMode mode,
        bool isBluetooth,
        bool managed,
        bool vigemAvailable,
        bool filterActive = true)
    {
        if (!managed || !vigemAvailable || !filterActive) return false;
        return mode switch
        {
            OutputMode.DS5 or OutputMode.DSE => isBluetooth,
            OutputMode.DS4 => true,
            _ => false
        };
    }

    // Thread-safe per-device-path unsettled handle cleanup tracker (B1-R3 / B1-R4 / M5):
    // Retains independent cleanup records keyed by normalized device path so switching between Controller A and B
    // never drops A's outstanding handle closure, invokes isDevicePresent (CM_Locate_DevNodeW) strictly OUTSIDE
    // lock(gate) with entry-version revalidation before removal, re-evaluates late close failures BOTH before and
    // after observing pending task completion, prunes abandoned paths, and restores cycling once settled.
    internal sealed class UnsettledCleanupTracker
    {
        sealed class Entry
        {
            public long Version;
            public readonly List<Func<bool>> PendingChecks = new();
            public readonly List<Func<bool>> FailureChecks = new();
        }

        readonly object gate = new();
        readonly Dictionary<string, Entry> byPath = new(StringComparer.OrdinalIgnoreCase);
        long nextVersion;

        internal int TrackedPathCount { get { lock (gate) return byPath.Count; } }

        public void Record(string normalizedPath, Func<bool>? isSettled, Func<bool>? hasFailure = null)
        {
            if (string.IsNullOrEmpty(normalizedPath)) return;
            lock (gate)
            {
                if (!byPath.TryGetValue(normalizedPath, out var entry))
                {
                    entry = new Entry();
                    byPath[normalizedPath] = entry;
                }
                entry.Version = ++nextVersion;
                if (isSettled != null) entry.PendingChecks.Add(isSettled);
                if (hasFailure != null) entry.FailureChecks.Add(hasFailure);
            }
        }

        public void RemoveSettled(string normalizedPath, Func<bool> isSettled, Func<bool>? hasFailure = null)
        {
            if (string.IsNullOrEmpty(normalizedPath)) return;
            lock (gate)
            {
                if (!byPath.TryGetValue(normalizedPath, out var entry)) return;
                entry.PendingChecks.Remove(isSettled);
                if (hasFailure != null) entry.FailureChecks.Remove(hasFailure);
                if (entry.PendingChecks.Count == 0 && entry.FailureChecks.Count == 0)
                    byPath.Remove(normalizedPath);
            }
        }

        public void RecordStream(string normalizedPath, InputStream stream)
        {
            var task = stream.UnsettledCleanupTask;
            bool missingTaskUnsettled = task == null && !stream.DisposeHandlesSettled;
            Record(
                normalizedPath,
                isSettled: missingTaskUnsettled ? static () => false : () => task == null || task.IsCompleted,
                hasFailure: () => missingTaskUnsettled || stream.HasDisposeCloseFailure);
        }

        public void RecordUnjoinedPacer(string normalizedPath, BluetoothPacer pacer) =>
            Record(normalizedPath, isSettled: () => pacer.IsWorkerExited);

        static bool IsEntryStillUnsettledLocked(Entry entry)
        {
            for (int i = 0; i < entry.FailureChecks.Count; i++)
            {
                if (entry.FailureChecks[i]())
                    return true;
            }
            for (int i = entry.PendingChecks.Count - 1; i >= 0; i--)
            {
                if (entry.PendingChecks[i]())
                    entry.PendingChecks.RemoveAt(i);
            }
            if (entry.PendingChecks.Count > 0)
                return true;
            // B1-R4: Re-check failure indicators AFTER observing every pending task completed.
            // Cleanup workers publish disposeCloseFailed BEFORE completing the task, so this post-completion
            // pass strictly closes the interleaving window where a close throws after the initial check above.
            for (int i = 0; i < entry.FailureChecks.Count; i++)
            {
                if (entry.FailureChecks[i]())
                    return true;
            }
            return false;
        }

        public bool HasUnsettled(string normalizedPath, Func<string, bool> isDevicePresent)
        {
            if (string.IsNullOrEmpty(normalizedPath)) return false;
            Entry snapEntry;
            long snapVer;
            lock (gate)
            {
                if (!byPath.TryGetValue(normalizedPath, out var existing))
                    return false;
                snapEntry = existing;
                snapVer = existing.Version;
            }
            // M5-R3: Invoke CM_Locate_DevNodeW strictly outside lock(gate), then re-validate BOTH object identity
            // and globally monotonic version under lock so delete+recreate ABA cannot delete a brand-new Entry.
            bool present = isDevicePresent(normalizedPath);
            lock (gate)
            {
                if (!byPath.TryGetValue(normalizedPath, out var entry))
                    return false;
                if (!present)
                {
                    if (!ReferenceEquals(entry, snapEntry) || entry.Version != snapVer) return true;
                    byPath.Remove(normalizedPath);
                    return false;
                }
                if (IsEntryStillUnsettledLocked(entry))
                    return true;
                byPath.Remove(normalizedPath);
                return false;
            }
        }

        public void Prune(Func<string, bool> isDevicePresent, string? skipPath = null)
        {
            List<(string Path, Entry SnapEntry, long Version)>? snapshot = null;
            lock (gate)
            {
                if (byPath.Count == 0) return;
                foreach (var kv in byPath)
                {
                    if (!string.IsNullOrEmpty(skipPath) && kv.Key.Equals(skipPath, StringComparison.OrdinalIgnoreCase))
                        continue;
                    (snapshot ??= new List<(string, Entry, long)>(byPath.Count)).Add((kv.Key, kv.Value, kv.Value.Version));
                }
            }
            if (snapshot == null) return;

            // M5-R3: Query device presence strictly outside lock(gate).
            var presentFlags = new bool[snapshot.Count];
            for (int i = 0; i < snapshot.Count; i++)
                presentFlags[i] = isDevicePresent(snapshot[i].Path);

            lock (gate)
            {
                for (int i = 0; i < snapshot.Count; i++)
                {
                    var (path, snapEntry, snapVer) = snapshot[i];
                    if (!byPath.TryGetValue(path, out var entry)) continue;
                    if (!presentFlags[i])
                    {
                        if (ReferenceEquals(entry, snapEntry) && entry.Version == snapVer)
                            byPath.Remove(path);
                        continue;
                    }
                    if (!IsEntryStillUnsettledLocked(entry))
                        byPath.Remove(path);
                }
            }
        }
    }

    // Pure policy deciding whether HidHide Release should hot-reload (CM_Disable_DevNode/CM_Enable_DevNode)
    // the physical HID collection AFTER InputStream/BluetoothPacer/PassiveHidReader have all confirmed handle closure.
    // Never cycles when handle closure is unconfirmed (avoids CR_REMOVE_VETOED = 0x17 self-veto), or during
    // BT->USB preemption, BT idle disconnect, unplug, or shutdown.
    internal static bool ShouldCycleHidOnRelease(
        bool isBluetooth,
        OutputMode nextModeForTransport,
        bool btIdleDisconnectRequested,
        bool hasPhysicalUsb,
        bool devicePresent,
        bool stopping,
        bool wiredSonyRelease = false,
        bool handlesSettled = true)
    {
        if (stopping || btIdleDisconnectRequested || !devicePresent || !handlesSettled) return false;
        if (isBluetooth && hasPhysicalUsb) return false;
        if (nextModeForTransport == OutputMode.Direct) return true;
        return wiredSonyRelease && !isBluetooth;
    }
    readonly Takeover filter=new();
    readonly UnsettledCleanupTracker unsettledCleanups=new();
    readonly object danglingInputGate=new();
    readonly HashSet<int> danglingKeys=new();
    byte danglingMouseButtons;
    int hasDanglingInputs;
    int pendingRecoverySuppress;
    long nextDanglingRetryMs;

    internal bool HasDanglingInputs => Volatile.Read(ref hasDanglingInputs) != 0;
    internal bool HasPendingRecoverySuppress => Volatile.Read(ref pendingRecoverySuppress) != 0;
    internal bool ConsumePendingRecoverySuppress() => Interlocked.Exchange(ref pendingRecoverySuppress, 0) != 0;

    static int keyboardCaptureDepth;
    internal static bool IsKeyboardCaptureActive => Volatile.Read(ref keyboardCaptureDepth) > 0;
    internal static IDisposable EnterKeyboardCapture()
    {
        Interlocked.Increment(ref keyboardCaptureDepth);
        return new KeyboardCaptureScope();
    }
    sealed class KeyboardCaptureScope : IDisposable
    {
        int disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
                Interlocked.Decrement(ref keyboardCaptureDepth);
        }
    }

    internal static bool TryResetPendingKey(
        KeyboardOutput keys,
        long nowMs,
        ref long nextRetryMs,
        bool preserveMouseArm = false)
    {
        // Always disarm logical state & combo latches immediately even while physical SendInput release is backed off.
        if (preserveMouseArm) keys.DisarmKeysOnly();
        else keys.Disarm();
        if (!keys.HasHeldKeys)
        {
            nextRetryMs = 0;
            return true;
        }
        if (nowMs < nextRetryMs) return false;
        bool clear = (preserveMouseArm ? keys.ResetKeysOnly() : keys.Reset()) && !keys.HasHeldKeys;
        nextRetryMs = clear ? 0 : nowMs + 100;
        return clear;
    }

    internal static bool TryResetPendingMouse(
        MouseOutput mouse,
        long nowMs,
        ref long nextRetryMs)
    {
        if (!mouse.HasButtons)
        {
            nextRetryMs = 0;
            return true;
        }
        if (nowMs < nextRetryMs) return false;
        bool clear = mouse.Reset() && !mouse.HasButtons;
        nextRetryMs = clear ? 0 : nowMs + 100;
        return clear;
    }

    internal static bool ShouldSuppressSelfKeyboard(
        bool captureActive,
        bool diagnosticsRequested,
        bool isSelfForeground)
        => captureActive || (diagnosticsRequested && isSelfForeground);

    internal static bool ShouldSuppressSelfKeyboard(
        bool captureActive,
        bool diagnosticsRequested,
        Func<bool> isSelfForeground)
        => captureActive || (diagnosticsRequested && isSelfForeground());

    bool IsSelfKeyboardSuppressed() =>
        ShouldSuppressSelfKeyboard(
            IsKeyboardCaptureActive,
            DiagnosticsRequested,
            static () => Native.RawForegroundPid() == Environment.ProcessId);

    internal static bool IsKeyboardForegroundMatched(
        string exeFilter,
        int foregroundPid,
        int selfPid,
        Func<int, string> resolveImagePath)
    {
        if (foregroundPid <= 0) return false;
        if (exeFilter.Length == 0) return true;
        if (foregroundPid == selfPid) return false;
        return exeFilter.Equals(resolveImagePath(foregroundPid), StringComparison.OrdinalIgnoreCase);
    }

    internal static (bool allowKb, bool allowMouse) KeyboardWatchdogEligibility(
        string exeFilter,
        bool matched,
        bool suppressed,
        bool hasDangling,
        bool suppressSelfKeys = false)
    {
        bool allowKb = matched && !suppressed && !hasDangling && !suppressSelfKeys;
        bool allowMouse = !suppressed && !hasDangling && (exeFilter.Length == 0 || matched);
        return (allowKb, allowMouse);
    }

    // Atomically injects a player LED restore (to lastGamePlayerLeds or 0x00) into direct02Pending
    // under direct02Gate ONLY if the game has not already queued a newer player LED command (0x10).
    // When allowNonZeroRestore is false (Bluetooth startup LIGHT_OUT incomplete) and the actual selected
    // mask under the lock is non-zero, returns false without mutating pending47 so caller defers handoff.
    internal static bool TryQueueDirect02PlayerLedRestoreLocked(
        Span<byte> pending47,
        ref bool hasPending,
        int lastGamePlayerLeds,
        bool allowNonZeroRestore,
        out int restoredMask,
        out bool injected)
    {
        if (hasPending && (pending47[1] & 0x10) != 0)
        {
            int pendingMask = pending47[43] & 0x1F;
            if (!allowNonZeroRestore && pendingMask > 0)
            {
                restoredMask = pendingMask;
                injected = false;
                return false;
            }
            restoredMask = pendingMask;
            injected = false;
            return true;
        }
        int candidate = lastGamePlayerLeds >= 0 ? (lastGamePlayerLeds & 0x1F) : 0;
        if (!allowNonZeroRestore && candidate > 0)
        {
            restoredMask = candidate;
            injected = false;
            return false;
        }
        Span<byte> restoreBody = stackalloc byte[47];
        restoreBody.Clear();
        restoreBody[1] = 0x10;
        restoreBody[43] = (byte)candidate;
        if (!hasPending) pending47.Clear();
        BluetoothPacer.MergeStateBody47(pending47, restoreBody);
        hasPending = true;
        restoredMask = candidate;
        injected = true;
        return true;
    }

    // Prepares a coalesced Direct02 body for wire delivery and splits any combined RELEASE_LEDS (0x08) +
    // non-zero player LEDs (0x10) into ordered packets (0x08 first, then deferred 0x10) per AGENTS.md §4.3.
    internal static bool PrepareDirect02PacketForSend(
        Span<byte> prepared47,
        Span<byte> deferredPlayer47,
        ReadOnlySpan<byte> scratch47,
        int rumblePct,
        bool overrideTriggers,
        bool overrideLight,
        bool suppressGameRumble,
        bool suppressGameMicLed,
        bool voiceCoilActive,
        bool allowMotorStop,
        bool overridePlayerLeds,
        out bool hasDeferredPlayerLed)
    {
        deferredPlayer47.Clear();
        hasDeferredPlayerLed = false;
        if (!Reports.TryPrepareUsbPassthroughBody47(
                prepared47, scratch47, rumblePct,
                overrideTriggers: overrideTriggers,
                overrideLight: overrideLight,
                suppressGameRumble: suppressGameRumble,
                suppressGameMicLed: suppressGameMicLed,
                voiceCoilActive: voiceCoilActive,
                allowMotorStop: allowMotorStop,
                overridePlayerLeds: overridePlayerLeds))
            return false;
        hasDeferredPlayerLed = BluetoothPacer.SplitReleaseLedsAndNonZeroPlayerLed(prepared47, deferredPlayer47);
        return prepared47[0] != 0 || prepared47[1] != 0 || prepared47[38] != 0;
    }

    // Pure zero-alloc decision for standalone Bluetooth startup LIGHT_OUT gate (independent of
    // shared feedbackError/feedback so an LED init failure never suppresses motor stops or trigger restore).
    internal static bool ShouldAttemptBtStartupLightbarInit(
        bool btLightbarInitDone,
        bool wantCustomLightbar,
        bool wantPlayerLedEnable,
        bool startupReady,
        long nowMs,
        long nextRetryMs) =>
        !btLightbarInitDone && (wantCustomLightbar || wantPlayerLedEnable) && startupReady && (nextRetryMs == 0 || nowMs >= nextRetryMs);

    // Defer disable handoff until BOTH:
    // (1) any pending Light -> Default RELEASE_LEDS write completes (lit && lightSetting == 0), AND
    // (2) Bluetooth startup LIGHT_OUT initialization has completed before restoring a non-zero game mask.
    internal static bool ShouldDeferPlayerLedDisableHandoff(
        bool lit,
        int lightSetting,
        bool btLightbarInitDone = true,
        bool hasPendingNonZeroRestore = false) =>
        (lit && lightSetting == 0) || (!btLightbarInitDone && hasPendingNonZeroRestore);

    internal static bool NeedsPlayerLedDisableHandoff(bool enabled, bool ownsHardware, bool suppressedGamePlayerLed) =>
        !enabled && (ownsHardware || suppressedGamePlayerLed);

    internal static bool NeedsLightbarReleaseForHandoff(
        bool lit,
        int lightSetting,
        bool enabled,
        bool ownsHardware,
        bool suppressedGamePlayerLed) =>
        lit && lightSetting == 0 && NeedsPlayerLedDisableHandoff(enabled, ownsHardware, suppressedGamePlayerLed);

    internal static bool ShouldRefreshBtPacerConfig(
        bool pendingMicLed,
        bool change,
        bool loadChanged,
        bool holdPlayerLedOverride,
        bool prevPlayerLedOverrideActive) =>
        pendingMicLed || change || loadChanged || holdPlayerLedOverride != prevPlayerLedOverrideActive;

    internal static int ResolveResetPlayerLeds(
        bool ownsPlayerLed,
        bool playerLedTouched,
        bool direct02TouchedLight,
        bool btHadTouchedLight) =>
        (ownsPlayerLed || playerLedTouched || direct02TouchedLight || btHadTouchedLight) ? 0 : -1;

    internal void CaptureDanglingInputs(KeyboardOutput? ko, MouseOutput? mo)
    {
        if (ko != null && ko.HasHeldKeys)
        {
            for (int i = 0; i < 3 && ko.HasHeldKeys; i++)
                if (ko.Reset()) break;
            if (ko.HasHeldKeys)
            {
                bool added;
                lock (danglingInputGate)
                {
                    int before = danglingKeys.Count;
                    ko.DrainHeldKeys(danglingKeys);
                    added = danglingKeys.Count > before;
                    Volatile.Write(ref hasDanglingInputs, (danglingKeys.Count > 0 || danglingMouseButtons != 0) ? 1 : 0);
                    Volatile.Write(ref pendingRecoverySuppress, 1);
                    Interlocked.Exchange(ref nextDanglingRetryMs, 0);
                }
                if (added)
                    Log.Write(L.T("Windows 暂未接受键盘松开事件，已转入后台持续重试", "Windows temporarily rejected key-up; queued for background retry"));
            }
        }
        if (mo != null && mo.HasButtons)
        {
            for (int i = 0; i < 3 && mo.HasButtons; i++)
                if (mo.Reset()) break;
            if (mo.HasButtons)
            {
                byte rem = mo.DrainHeldButtons();
                if (rem != 0)
                {
                    bool added;
                    lock (danglingInputGate)
                    {
                        byte before = danglingMouseButtons;
                        danglingMouseButtons |= rem;
                        added = danglingMouseButtons != before;
                        Volatile.Write(ref hasDanglingInputs, 1);
                        Volatile.Write(ref pendingRecoverySuppress, 1);
                        Interlocked.Exchange(ref nextDanglingRetryMs, 0);
                    }
                    if (added)
                        Log.Write(L.T("Windows 暂未接受鼠标松开事件，已转入后台持续重试", "Windows temporarily rejected mouse button-up; queued for background retry"));
                }
            }
        }
    }

    internal bool RetryDanglingInputs(
        long nowMs,
        KeyboardOutput? activeKeys = null,
        MouseOutput? activeMouse = null,
        Func<int, bool, bool>? keyWriter = null,
        Func<MouseOutput.MouseInput[], int, uint>? mouseWriter = null)
    {
        if (Volatile.Read(ref hasDanglingInputs) == 0) return true;

        // Reconcile active-session ownership BEFORE backoff check so a short-lived press+release
        // inside the 150 ms backoff window can never leave a stale release queued.
        if (activeKeys != null || activeMouse != null)
        {
            lock (danglingInputGate)
            {
                if (activeKeys != null && danglingKeys.Count > 0)
                    danglingKeys.RemoveWhere(activeKeys.IsKeyHeld);
                if (activeMouse != null && danglingMouseButtons != 0)
                    danglingMouseButtons &= (byte)~activeMouse.HeldMask;
                if (danglingKeys.Count == 0 && danglingMouseButtons == 0)
                {
                    Volatile.Write(ref hasDanglingInputs, 0);
                    Interlocked.Exchange(ref nextDanglingRetryMs, 0);
                    return true;
                }
            }
        }

        if (nowMs < Interlocked.Read(ref nextDanglingRetryMs)) return false;

        int[]? pendingKeys = null;
        byte pendingMouse;
        lock (danglingInputGate)
        {
            if (danglingKeys.Count > 0)
            {
                pendingKeys = new int[danglingKeys.Count];
                danglingKeys.CopyTo(pendingKeys);
            }
            pendingMouse = danglingMouseButtons;
            if (pendingKeys == null && pendingMouse == 0)
            {
                Volatile.Write(ref hasDanglingInputs, 0);
                Interlocked.Exchange(ref nextDanglingRetryMs, 0);
                return true;
            }
        }

        List<int>? releasedKeys = null;
        if (pendingKeys != null)
        {
            for (int i = 0; i < pendingKeys.Length; i++)
            {
                if (KeyboardOutput.TryReleaseKey(pendingKeys[i], keyWriter))
                {
                    releasedKeys ??= new List<int>(pendingKeys.Length);
                    releasedKeys.Add(pendingKeys[i]);
                }
            }
        }
        bool mouseReleased = pendingMouse != 0 && MouseOutput.TryReleaseButtons(pendingMouse, mouseWriter);

        lock (danglingInputGate)
        {
            if (releasedKeys != null)
            {
                for (int i = 0; i < releasedKeys.Count; i++)
                    danglingKeys.Remove(releasedKeys[i]);
            }
            if (mouseReleased)
                danglingMouseButtons &= (byte)~pendingMouse;
            bool stillPending = danglingKeys.Count > 0 || danglingMouseButtons != 0;
            Volatile.Write(ref hasDanglingInputs, stillPending ? 1 : 0);
            Interlocked.Exchange(ref nextDanglingRetryMs, stillPending && nowMs != long.MaxValue ? nowMs + 150 : 0);
            return !stillPending;
        }
    }

    public Engine(bool autoStart = true){
        worker=new Thread(Run){IsBackground=true,Name="DualSense input"};
        if (autoStart) Start();
    }
    public void Start(){
        lock (hardwareOpGate)
        {
            if (disposing || workerStarted) return;
            workerStarted = true;
            started = true;
        }
        RefreshNonDualSenseDefaultsAsync();
        worker.Start();
    }
    public void Dispose(){
        try{stopCts.Cancel();}catch{}
        stop.Set();
        lock (hardwareOpGate)
        {
            disposing = true;
            reclaimQuiesceRequested = false;
            reclaimQuiesced = false;
            Volatile.Write(ref reclaimQuiescePendingFlag, 0);
            Monitor.PulseAll(hardwareOpGate);
        }
        Wake();
        if(!started || worker.Join(2500))
        {
            RetryDanglingInputs(long.MaxValue);
            stop.Dispose();
            engineWake.Dispose();
        }
    }

    bool HandleRadialFrame(Frame f, long nowMs, out bool suppressed, out Frame guardedFrame, out bool psSuppressed, out bool touchSuppressed)
    {
        Volatile.Write(ref lastObservedBits, f.Bits);
        psSuppressed = false;
        touchSuppressed = false;
        guardedFrame = f;

        // Release stuck opening suppression if the UI failed to acknowledge within 750 ms.
        if (radialOpening && !radialOpen && nowMs - Interlocked.Read(ref radialOpeningAtMs) >= RadialOpenAckTimeoutMs)
        {
            long staleEpoch;
            lock (radialGate)
            {
                staleEpoch = activeRadialEpoch;
                radialOpening = false;
            }
            Log.Write($"轮盘打开确认超时 (epoch={staleEpoch})，已恢复正常输出");
        }

        if (radialDetector.Update(f, RadialMode, nowMs))
        {
            long nextOrClosedEpoch = 0;
            bool shouldOpen = false;
            bool shouldClose = false;
            lock (radialGate)
            {
                chordGuard.SuppressUntilRelease(f.Bits);
                if (radialOpen || radialOpening)
                {
                    nextOrClosedEpoch = activeRadialEpoch;
                    radialOpen = false;
                    radialOpening = false;
                    Radial.Stop();
                    shouldClose = true;
                }
                else
                {
                    nextOrClosedEpoch = Interlocked.Increment(ref radialEpochCounter);
                    Interlocked.Exchange(ref activeRadialEpoch, nextOrClosedEpoch);
                    Interlocked.Exchange(ref radialOpeningAtMs, nowMs);
                    radialOpening = true;
                    shouldOpen = true;
                }
            }
            if (shouldOpen)
            {
                Log.Write($"组合键触发轮盘 (trigger={RadialMode}, epoch={nextOrClosedEpoch})");
                RadialOpenRequested?.Invoke(nextOrClosedEpoch);
                suppressed = true;
                return true;
            }
            if (shouldClose)
            {
                Log.Write($"组合键关闭轮盘 (epoch={nextOrClosedEpoch})");
                RadialCloseRequested?.Invoke(nextOrClosedEpoch);
                suppressed = true;
                return true;
            }
        }

        if (radialOpen)
        {
            Radial.Feed(f, nowMs, out bool wake);
            if (wake) RadialWakeUi?.Invoke();
            suppressed = true;
            return false;
        }
        if (radialOpening)
        {
            suppressed = true;
            return false;
        }

        guardedFrame = chordGuard.Filter(f, RadialMode, nowMs, out psSuppressed, out touchSuppressed);
        suppressed = false;
        return false;
    }

    void NotifyRadialDisconnect()
    {
        radialDetector.Reset(requireRelease: false);
        muteTap.Reset();
        chordGuard.Reset();
        long closingEpoch = 0;
        lock (radialGate)
        {
            if (radialOpen || radialOpening)
            {
                closingEpoch = activeRadialEpoch;
                radialOpen = false;
                radialOpening = false;
                Radial.Stop();
            }
        }
        if (closingEpoch != 0) RadialCloseRequested?.Invoke(closingEpoch);
    }

    readonly record struct BtIdleDisconnectRequest(bool Requested, ulong Mac, string Source, int Minutes, string Model, string DevicePath, bool OpGateHeld = false);

    void Run()
    {
        // Single process-wide Raw Input receiver owned by the engine thread.
        // Shared cleanly between Direct/Paused passive combo + telemetry sampling and Xbox Game Bar fallback.
        using var rawReceiver = new GameBarInput();
        using var passiveHid = new PassiveHidReader();
        var passiveBatch = new List<GameBarInput.RawFrame>(32);
        var rateMeter = new PassiveRateMeter();
        var btIdle = new BtIdleTracker();
        ApplyPendingBtIdleSeed(btIdle);
        SyncBtIdleSnapshot(btIdle);
        string lastSelectedPath = "";

        bool HasUnsettledCleanupFor(string devPath)
        {
            bool devUnsettled = unsettledCleanups.HasUnsettled(devPath, Reports.IsDevicePresent);
            unsettledCleanups.Prune(Reports.IsDevicePresent, skipPath: devPath);
            return !passiveHid.LastStopSettled || devUnsettled;
        }

        void ExecuteBtIdleDisconnect(string model, string devicePath, ulong preResolvedMac, string preResolvedSource, int timeoutMinutes, bool callerHoldsOpGate = false)
        {
            if (!callerHoldsOpGate && !TryBeginBtIdleDisconnectOp())
                return;
            try
            {
                ulong mac = preResolvedMac;
                string source = preResolvedSource;
                if (mac == 0 && !BluetoothDisconnect.TryResolveBluetoothAddress(devicePath, null, out mac, out source))
                {
                    btIdle.NoteDisconnectFailed(Environment.TickCount64);
                    SyncBtIdleSnapshot(btIdle);
                    Log.Write($"蓝牙空闲自动断连跳过：未能解析手柄蓝牙地址 ({model})");
                    return;
                }
                if (BluetoothDisconnect.DisconnectByAddress(mac, out int win32Err))
                {
                    Log.Write($"蓝牙空闲 {timeoutMinutes} 分钟，已发送断连关机指令 ({model}, MAC={BluetoothDisconnect.FormatMacMasked(mac)}, src={source})");
                    btIdle.Reset();
                    SyncBtIdleSnapshot(btIdle);
                    BtIdleDisconnected?.Invoke(string.IsNullOrWhiteSpace(model) ? "DualSense" : model, timeoutMinutes);
                    // Wait briefly for Windows PnP to tear down the disconnecting BT HID interface before re-scanning.
                    if (!string.IsNullOrEmpty(devicePath))
                    {
                        for (int i = 0; i < 16 && !stop.WaitOne(0); i++)
                        {
                            if (!Reports.IsDevicePresent(devicePath)) break;
                            if (stop.WaitOne(50)) break;
                        }
                    }
                }
                else
                {
                    btIdle.NoteDisconnectFailed(Environment.TickCount64);
                    SyncBtIdleSnapshot(btIdle);
                    Log.Write($"蓝牙空闲自动断连失败：系统或蓝牙驱动拒绝断连 (Win32={win32Err}, MAC={BluetoothDisconnect.FormatMacMasked(mac)}, src={source})");
                }
            }
            finally
            {
                if (!callerHoldsOpGate) EndBtIdleDisconnectOp();
            }
        }

        void PauseIfReclaimQuiescing()
        {
            if (!IsReclaimQuiescePending || stop.WaitOne(0)) return;
            WaitAtReclaimBarrier(() =>
            {
                rawReceiver.Stop();
                passiveHid.Stop();
                SyncBtIdleSnapshot(btIdle);
            });
        }

        while(!stop.WaitOne(0)){
            try{
                PauseIfReclaimQuiescing();
                if (stop.WaitOne(0)) break;
                RetryDanglingInputs(Environment.TickCount64);
                long waitMs = Interlocked.Read(ref suspendUntil) - Environment.TickCount64;
                if (waitMs > 0)
                {
                    rawReceiver.Stop();
                    passiveHid.Stop();
                    if (stop.WaitOne((int)Math.Min(waitMs, HasDanglingInputs ? 100 : 200))) break;
                    continue;
                }
                if(Restart){failedExclusive=null;wiredSonyLatch.Clear();gipFailedPersistent=false;}
                Restart=false;
                var rawInitial=Desired;
                var probe=Reports.ProbePhysical(lastSelectedPath);
                var initial=rawInitial.ForTransport(probe.Bluetooth);
                // Defensive cleanup of any stale HidHide lease on outer loop entry (non-cycling; intentional
                // Direct/wired-Sony devnode cycling runs in the session outer finally after all handles close).
                if(filter.Active)filter.Release(cycleOnRelease: false);
                // Safe serialized boundary: no active HidHide lease, no open physical HID handles, outside quiescence/shutdown.
                TryServiceTakeoverRecovery(
                    ref takeoverRecoveryRequested,
                    ref takeoverRecoveredByEngine,
                    filterActive: filter.Active,
                    stopping: stop.WaitOne(0),
                    quiescing: IsReclaimQuiescePending,
                    recover: () => Takeover.Recover());
                if(initial.Mode==OutputMode.Direct){
                    wiredSonyLatch.Clear();
                    using var directAudio=new AudioGuard();
                    using var directKeys=new KeyboardOutput();
                    using var directMouse=new MouseOutput();
                    var directMapper=new Mapper();
                    long directPrevTicks=0;
                    long lastDirectRealFrameTick=0;
                    long lastDirectIdleTick=0;
                    long lastDirectKeyFailLog=0;
                    bool directKeyReleasePending=false;
                    bool directMouseReleasePending=false;
                    long nextDirectKeyRetry=0;
                    long nextDirectMouseRetry=0;
                    bool pendingDirectShortcutSuppress = HasDanglingInputs || ConsumePendingRecoverySuppress();
                    void ResetDirectInputs(bool preserveFingerLock, bool resetMapper = false, long nowTick = 0, bool forceImmediate = false, bool suppressHeldOnResume = false)
                    {
                        long now = nowTick > 0 ? nowTick : Environment.TickCount64;
                        if (suppressHeldOnResume || directMapper.HasSuppressedShortcuts)
                            pendingDirectShortcutSuppress = true;
                        if (resetMapper)
                        {
                            directMapper = new Mapper();
                            if (pendingDirectShortcutSuppress)
                                directMapper.ResetTransientState(preserveFingerLock: true, suppressHeldOnResume: true);
                        }
                        else directMapper.ResetTransientState(preserveFingerLock: preserveFingerLock, suppressHeldOnResume: suppressHeldOnResume || pendingDirectShortcutSuppress);
                        directPrevTicks = 0;
                        lastDirectRealFrameTick = 0;
                        lastDirectIdleTick = 0;
                        if (forceImmediate)
                        {
                            nextDirectKeyRetry = 0;
                            nextDirectMouseRetry = 0;
                        }
                        if (directKeys.HasHeldKeys)
                            directKeyReleasePending = !TryResetPendingKey(directKeys, now, ref nextDirectKeyRetry);
                        else
                        {
                            directKeys.Reset();
                            directKeyReleasePending = false;
                            nextDirectKeyRetry = 0;
                        }
                        if (directMouse.HasButtons)
                            directMouseReleasePending = !TryResetPendingMouse(directMouse, now, ref nextDirectMouseRetry);
                        else
                        {
                            directMouseReleasePending = false;
                            nextDirectMouseRetry = 0;
                        }
                    }
                    long seenMicGen = Interlocked.Read(ref manualMicGen);
                    long seenBaselineGen;
                    lock (renderBaselineGate) seenBaselineGen = renderBaselineGen;
                    long seenDirectLedGen = Interlocked.Read(ref directMicLedGen);
                    int lastSpeaker = initial.Speaker;
                    bool lastMuteMic = initial.MuteMic;
                    string directWarning="";
                    int directAudioRetryStep = 0;
                    long nextDirectAudioRetry = 0;
                    void ApplyDirectAudio(Profile prof){
                        if(probe.Bluetooth || (prof.Speaker<0 && !prof.MuteMic)){
                            directAudio.Dispose();
                            directWarning="";
                            directAudioRetryStep=0;
                            nextDirectAudioRetry=0;
                            return;
                        }
                        try{
                            directAudio.Apply(prof);
                            directWarning="";
                            directAudioRetryStep=0;
                            nextDirectAudioRetry=0;
                        }
                        catch(Exception e){
                            int delayMs = directAudioRetryStep switch { 0 => 600, 1 => 1200, 2 => 2500, _ => 5000 };
                            // Windows USB Audio mounts ~1-2s after USB HID on fresh cable plug-in; suppress transient
                            // "not found" warnings during the first two retries so plugging in USB never flashes false alarms.
                            bool transientMount = directAudioRetryStep < 2 &&
                                (e.Message.Contains("未找到") || e.Message.Contains("not found", StringComparison.OrdinalIgnoreCase));
                            directWarning = transientMount ? "" : L.T("音频：","Audio: ")+e.Message;
                            directAudioRetryStep = Math.Min(directAudioRetryStep + 1, 3);
                            nextDirectAudioRetry = Environment.TickCount64 + delayMs;
                            if(!transientMount)Log.Write(e.Message);
                        }
                    }
                    if (probe.Path != lastSelectedPath)
                    {
                        lastSelectedPath = probe.Path;
                        AdvanceDeviceGeneration();
                    }
                    long devGen = Interlocked.Read(ref deviceGenCounter);
                    if (probe.Connected)
                    {
                        Telemetry.BindDeviceGeneration(devGen);
                        ApplyDirectAudio(initial);
                    }
                    else
                    {
                        Telemetry.Reset();
                    }

                    rateMeter.Reset();
                    int passiveBat = -1;
                    bool passiveChg = false, passiveBatFull = false, passiveFull = false;
                    bool? passiveReportFull = null;
                    long lastPassiveReportTick = -1;
                    bool? passiveHeadphone = null;
                    long lastPassiveBatTick = -1;
                    ChargeEtaEstimate passiveEta = ChargeEtaEstimate.None;
                    int retryStep = 0;
                    int probeBurstStep = 0;
                    long nextRetryAt = 0;
                    bool passiveUnavailable = false;
                    bool loggedRegisterFail = false;
                    bool loggedFallback = false;
                    long lastRawFrameTick = Environment.TickCount64;

                    var lastRawProfile = rawInitial;
                    var currentProfile = initial;

                    bool WantRadial() => RadialMode != RadialTrigger.Disabled || radialOpen || radialOpening;
                    bool WantTelemetry() => !IsPaused && (TelemetryRequested || DiagnosticsRequested) && probe.Connected;
                    bool WantMuteButton() => !IsPaused && probe.Connected && !probe.Bluetooth;
                    bool WantShortcuts() => !IsPaused && probe.Connected && currentProfile.HasHybridKeys;
                    bool WantBtIdle() => BtIdleDisconnectMinutes > 0 && probe.Connected && probe.Bluetooth;
                    bool directLoadActive = false;

                    void SyncReceiver(long nowTick)
                    {
                        bool need = WantRadial() || WantTelemetry() || WantMuteButton() || WantShortcuts() || WantBtIdle();
                        if (need && !rawReceiver.IsActive)
                        {
                            if (nowTick < nextRetryAt) return;
                            rawReceiver.SetTargetPath("");
                            if (rawReceiver.Start())
                            {
                                retryStep = 0;
                                nextRetryAt = 0;
                                passiveUnavailable = false;
                                loggedRegisterFail = false;
                                lastRawFrameTick = nowTick;
                            }
                            else
                            {
                                passiveUnavailable = true;
                                int delayMs = retryStep == 0 ? 1000 : retryStep == 1 ? 2000 : 5000;
                                retryStep = Math.Min(retryStep + 1, 2);
                                nextRetryAt = nowTick + delayMs;
                                if (!loggedRegisterFail)
                                {
                                    loggedRegisterFail = true;
                                    Log.Write($"直连被动监听注册失败: Win32={rawReceiver.LastError}");
                                }
                            }
                        }
                        else if (!need && (rawReceiver.IsActive || passiveHid.IsActive))
                        {
                            rawReceiver.Stop();
                            passiveHid.Stop();
                            ResetDirectInputs(preserveFingerLock: false, nowTick: nowTick);
                            rateMeter.Reset();
                            batteryStabilizer.Reset();
                            chargeEta.Reset();
                            passiveBat = -1;
                            passiveChg = false;
                            passiveBatFull = false;
                            passiveFull = false;
                            passiveReportFull = null;
                            lastPassiveReportTick = -1;
                            passiveHeadphone = null;
                            lastPassiveBatTick = -1;
                            passiveEta = ChargeEtaEstimate.None;
                            passiveUnavailable = false;
                            retryStep = 0;
                            nextRetryAt = 0;
                        }
                    }

                    void ConsumePassiveBatch(bool wantRadial, bool wantTelem, bool wantMute, bool wantShortcuts, bool wantBtIdle, Stopwatch mono, out bool sawMatchedDevice, out bool headphoneChanged, out bool headphonePlugEdge, out bool btIdleTriggered)
                    {
                        sawMatchedDevice = false;
                        headphoneChanged = false;
                        headphonePlugEdge = false;
                        btIdleTriggered = false;
                        long frameWall = Environment.TickCount64;
                        long frameMono = mono.ElapsedMilliseconds;
                        long curTicks = mono.ElapsedTicks;

                        int matchedShortcutCount = 0;
                        if (wantShortcuts)
                        {
                            for (int i = 0; i < passiveBatch.Count; i++)
                            {
                                bool pm = probe.Path.Length > 0 &&
                                    passiveBatch[i].DevicePath.Equals(probe.Path, StringComparison.OrdinalIgnoreCase);
                                if (probe.Path.Length == 0 || pm) matchedShortcutCount++;
                            }
                        }

                        double realGapSec = directPrevTicks == 0
                            ? 0.016
                            : Math.Max(0.0005, (curTicks - directPrevTicks) / (double)Stopwatch.Frequency);
                        double batchSpanSec = Math.Clamp(realGapSec, 0.0005, 0.05);
                        double perFrameDt = matchedShortcutCount > 0 ? batchSpanSec / matchedShortcutCount : 0.016;
                        if (matchedShortcutCount > 0) directPrevTicks = curTicks;

                        int matchedCount = 0;
                        bool recordDiagNow = wantTelem && DiagnosticsRequested;
                        long directBatchQpc = recordDiagNow ? Stopwatch.GetTimestamp() : 0;
                        int matchedTelemIdx = 0;
                        bool firstShortcutInBatch = true;
                        int btIdleMins = wantBtIdle ? BtIdleDisconnectMinutes : 0;
                        for (int i = 0; i < passiveBatch.Count; i++)
                        {
                            var item = passiveBatch[i];
                            bool pathMatch = probe.Path.Length > 0 &&
                                item.DevicePath.Equals(probe.Path, StringComparison.OrdinalIgnoreCase);
                            if (probe.Path.Length > 0 && !pathMatch) continue;
                            sawMatchedDevice = true;
                            if (wantBtIdle && btIdleMins > 0)
                                btIdle.ObserveBatchFrame(item.Frame, probe.Path, probe.Bluetooth, btIdleMins, frameWall);

                            bool radialSup = false;
                            bool touchSup = false;
                            Frame guardedFrame = item.Frame;
                            if (wantRadial)
                                HandleRadialFrame(item.Frame, frameWall, out radialSup, out guardedFrame, out _, out touchSup);
                            if (wantMute && muteTap.Update(item.Frame, RadialMode, !radialSup && !radialOpen && !radialOpening, frameWall))
                                PhysicalMicTapRequested?.Invoke();
                            if (item.Frame.Full)
                            {
                                if (!probe.Bluetooth) AudioGuard.SetPhysicalHeadphoneSafetyState(item.Frame.HeadphonePlugged ? 1 : 0);
                                if (passiveHeadphone != item.Frame.HeadphonePlugged)
                                {
                                    passiveHeadphone = item.Frame.HeadphonePlugged;
                                    headphoneChanged = true;
                                }
                                if (!probe.Bluetooth && !IsPaused && headphoneDetector.Update(item.Frame, devGen))
                                    headphonePlugEdge = true;
                            }
                            else if (passiveHeadphone != null)
                            {
                                passiveHeadphone = null;
                                headphoneChanged = true;
                            }
                            if (wantShortcuts)
                            {
                                bool batchDanglingClear = RetryDanglingInputs(frameWall, directKeys, directMouse);
                                double frameDt = firstShortcutInBatch && realGapSec > 0.1 ? realGapSec : perFrameDt;
                                firstShortcutInBatch = false;
                                if (radialSup || radialOpen || radialOpening || GameBarFocused || !batchDanglingClear || IsSelfKeyboardSuppressed())
                                {
                                    ResetDirectInputs(preserveFingerLock: true, nowTick: frameWall, suppressHeldOnResume: true);
                                }
                                else
                                {
                                    if (pendingDirectShortcutSuppress)
                                    {
                                        directMapper.ResetTransientState(preserveFingerLock: true, suppressHeldOnResume: true);
                                        pendingDirectShortcutSuppress = false;
                                    }
                                    lastDirectRealFrameTick = frameWall;
                                    lastDirectIdleTick = frameWall;
                                    directKeyReleasePending = false;
                                    directMouseReleasePending = false;
                                    nextDirectKeyRetry = 0;
                                    nextDirectMouseRetry = 0;
                                    var codes = directMapper.EvaluateShortcutsOnly(guardedFrame, currentProfile, frameDt, touchSup);
                                    bool keyOk = directKeys.SubmitCodes(codes, true, out byte mb);
                                    if (!keyOk && frameWall - lastDirectKeyFailLog >= 5000)
                                    {
                                        lastDirectKeyFailLog = frameWall;
                                        Log.Write("直连快捷键发送被系统拦截（目标窗口可能高于当前权限）");
                                    }
                                    directMouse.Submit(0, 0, 0, 0, mb);
                                }
                            }
                            if (pathMatch && (wantTelem || wantRadial || wantMute || wantShortcuts || wantBtIdle))
                            {
                                passiveReportFull = item.Frame.Full;
                                lastPassiveReportTick = frameWall;
                                if (wantTelem)
                                {
                                    matchedCount++;
                                    if (recordDiagNow)
                                    {
                                        Telemetry.Record(item.Frame, directBatchQpc, 0, isBatchInterior: matchedTelemIdx++ > 0, deviceGeneration: devGen);
                                    }
                                }
                                if (item.Frame.Full)
                                {
                                    var (sBat, sChg) = batteryStabilizer.Observe(devGen, true, item.Frame.Battery, item.Frame.Charging, frameWall);
                                    passiveBat = sBat;
                                    passiveChg = sChg;
                                    passiveBatFull = item.Frame.BatteryFull;
                                    passiveFull = sBat >= 0;
                                    lastPassiveBatTick = frameWall;
                                    passiveEta = chargeEta.Observe(devGen, probe.Model, probe.Connected, sBat >= 0,
                                        sBat, sChg, item.Frame.BatteryFull, frameWall);
                                }
                                else
                                {
                                    // Brief BT report has no battery bytes: never inherit stale full battery.
                                    batteryStabilizer.Reset();
                                    passiveBat = -1;
                                    passiveChg = false;
                                    passiveBatFull = false;
                                    passiveFull = false;
                                    lastPassiveBatTick = -1;
                                    passiveEta = chargeEta.Observe(devGen, probe.Model, probe.Connected, false, -1, false, false, frameWall);
                                }
                            }
                        }
                        if (sawMatchedDevice && wantBtIdle && btIdleMins > 0)
                        {
                            btIdleTriggered = btIdle.CompleteBatch(probe.Path, probe.Bluetooth, btIdleMins, frameWall);
                            SyncBtIdleSnapshot(btIdle);
                        }
                        if (wantTelem)
                        {
                            if (matchedCount > 0)
                                rateMeter.Record(matchedCount, frameMono);
                            else
                                rateMeter.Tick(frameMono);
                        }
                        else if (rateMeter.Fresh || rateMeter.Measuring)
                        {
                            rateMeter.Reset();
                        }
                    }

                    long startTick = Environment.TickCount64;
                    SyncReceiver(startTick);

                    Status BuildDirectStatus(Profile prof)
                    {
                        long nowTick = Environment.TickCount64;
                        bool batFresh = probe.Connected && passiveFull && lastPassiveBatTick >= 0 && nowTick - lastPassiveBatTick <= 5000;
                        bool activeBat = probe.Connected && passiveFull && (rateMeter.Fresh || radialOpen || radialOpening || batFresh);
                        bool reportFresh = probe.Connected && passiveReportFull.HasValue && lastPassiveReportTick >= 0 && nowTick - lastPassiveReportTick <= 5000;
                        if (activeBat)
                            passiveEta = chargeEta.Observe(devGen, probe.Model, probe.Connected, true, passiveBat, passiveChg, passiveBatFull, nowTick);
                        return new(
                            Model: probe.Model,
                            Note: probe.Connected ? L.T("直连", "Direct") : L.T("等待 DualSense 接入", "Waiting for DualSense"),
                            Rate: rateMeter.Fresh ? rateMeter.RateHz : 0,
                            Name: prof.Title,
                            Warning: directWarning,
                            Mode: OutputMode.Direct)
                        {
                            Authoritative = true,
                            Released = true,
                            ProbedConnected = probe.Connected,
                            ProbedBluetooth = probe.Bluetooth,
                            PassiveRadialReady = WantRadial() && (rawReceiver.IsActive || passiveHid.IsActive),
                            PassiveBattery = activeBat ? passiveBat : -1,
                            PassiveCharging = activeBat && passiveChg,
                            PassiveBatteryFull = activeBat && passiveBatFull,
                            PassiveBatteryFresh = batFresh,
                            PassiveFull = reportFresh && passiveReportFull == true,
                            PassiveReportKnown = reportFresh,
                            PassiveFresh = rateMeter.Fresh || radialOpen || radialOpening,
                            PassiveMeasuring = probe.Connected && (rawReceiver.IsActive || passiveHid.IsActive) && rateMeter.Measuring,
                            PassiveUnavailable = probe.Connected && passiveUnavailable && !passiveHid.IsActive,
                            PassiveHeadphoneState = probe.Connected ? passiveHeadphone : null,
                            DeviceGeneration = devGen,
                            DevicePath = probe.Path,
                            ChargeEta = activeBat ? passiveEta : ChargeEtaEstimate.None
                        };
                    }

                    Current = BuildDirectStatus(currentProfile);
                    var monoClock = Stopwatch.StartNew();
                    long nextProbe = startTick + 10_000;
                    long nextUiPublish = startTick + 250;
                    int seenDevEpoch = Volatile.Read(ref deviceChangeEpoch);
                    WaitHandle[] directWaits = [stop, engineWake];

                    try{
                    while(!Restart && !stop.WaitOne(0)){
                        PauseIfReclaimQuiescing();
                        if (stop.WaitOne(0) || IsTakeoverRecoveryPending) break;
                        var rawDesired = Desired;
                        Profile desired = ReferenceEquals(rawDesired, lastRawProfile)
                            ? currentProfile
                            : rawDesired.ForTransport(probe.Bluetooth);
                        if (desired.Mode != OutputMode.Direct) break;

                        // Apply live C-tier audio updates in place without restarting Direct loop or Raw Input receiver.
                        long curMicGen = Interlocked.Read(ref manualMicGen);
                        if (curMicGen != seenMicGen)
                        {
                            seenMicGen = curMicGen;
                            directAudio.NoteManualMicOverride();
                        }
                        SyncRenderBaseline(directAudio, ref seenBaselineGen);
                        long curDirectLedGen = Interlocked.Read(ref directMicLedGen);
                        if (curDirectLedGen != seenDirectLedGen)
                        {
                            seenDirectLedGen = curDirectLedGen;
                            if (probe.Connected && !probe.Bluetooth && Volatile.Read(ref desiredMicLed) is int ledVal and >= 0)
                                Reports.TryWriteMicLed(probe.Path, ledVal == 1, probe.Bluetooth);
                        }
                        bool wantDirectLoad = probe.Connected && !probe.Bluetooth && Environment.TickCount64 < Interlocked.Read(ref TriggerLoadTestUntil);
                        if (wantDirectLoad != directLoadActive)
                        {
                            directLoadActive = wantDirectLoad;
                            Reports.TryWriteTriggerLoad(probe.Path, directLoadActive, probe.Bluetooth);
                        }
                        if (!ReferenceEquals(rawDesired, lastRawProfile))
                        {
                            bool audioChanged = desired.Speaker != lastSpeaker || desired.MuteMic != lastMuteMic;
                            bool mappingChanged = !desired.SameMappingAs(currentProfile);
                            if (desired.MuteMic != lastMuteMic) directAudio.ClearManualMicOverride();
                            if (mappingChanged)
                            {
                                ResetDirectInputs(preserveFingerLock: false, resetMapper: true, forceImmediate: true);
                            }
                            lastRawProfile = rawDesired;
                            currentProfile = desired;
                            lastSpeaker = desired.Speaker;
                            lastMuteMic = desired.MuteMic;
                            if (audioChanged && probe.Connected)
                            {
                                directAudioRetryStep = 0;
                                ApplyDirectAudio(currentProfile);
                            }
                        }
                        else if (probe.Connected && !probe.Bluetooth && nextDirectAudioRetry > 0 && Environment.TickCount64 >= nextDirectAudioRetry)
                        {
                            ApplyDirectAudio(currentProfile);
                        }

                        long tick = Environment.TickCount64;
                        bool danglingClear = RetryDanglingInputs(tick, directKeys, directMouse);
                        SyncReceiver(tick);

                        bool deviceChanged = false;
                        bool wantRadial = WantRadial();
                        bool wantTelem = WantTelemetry();
                        bool wantMute = WantMuteButton();
                        bool wantShortcuts = WantShortcuts();
                        bool wantBtIdle = WantBtIdle();
                        bool needPassive = wantRadial || wantTelem || wantMute || wantShortcuts || wantBtIdle;
                        bool suppressDirect = !wantShortcuts || radialOpen || radialOpening || GameBarFocused || !danglingClear || IsSelfKeyboardSuppressed();
                        bool directSilent = (directKeys.HasHeldKeys || directMouse.HasButtons || directMapper.HasActiveTransientPulse) &&
                                            lastDirectRealFrameTick > 0 && tick - lastDirectRealFrameTick >= 250;
                        if (suppressDirect || directSilent)
                        {
                            ResetDirectInputs(preserveFingerLock: wantShortcuts, nowTick: tick, forceImmediate: directSilent, suppressHeldOnResume: suppressDirect);
                        }
                        else if (lastDirectRealFrameTick == 0 && (directKeyReleasePending || directMouseReleasePending))
                        {
                            if (directKeyReleasePending && TryResetPendingKey(directKeys, tick, ref nextDirectKeyRetry))
                                directKeyReleasePending = false;
                            if (directMouseReleasePending && TryResetPendingMouse(directMouse, tick, ref nextDirectMouseRetry))
                                directMouseReleasePending = false;
                        }
                        else if (directMapper.HasActiveTransientPulse && lastDirectIdleTick > 0 && tick - lastDirectIdleTick >= 55)
                        {
                            // Expire ONLY timed swipe/tap pulses on wall-clock while preserving held continuous shortcuts/combos.
                            var idleCodes = directMapper.AdvanceIdleShortcuts((tick - lastDirectIdleTick) * 0.001);
                            bool idleKeyOk = directKeys.SubmitCodes(idleCodes, true, out byte idleMb);
                            if (!idleKeyOk && tick - lastDirectKeyFailLog >= 5000)
                            {
                                lastDirectKeyFailLog = tick;
                                Log.Write("直连快捷键发送被系统拦截（目标窗口可能高于当前权限）");
                            }
                            bool idleMouseOk = directMouse.Submit(0, 0, 0, 0, idleMb);
                            if (idleCodes.Count == 0)
                            {
                                bool kPending = !idleKeyOk || directKeys.HasHeldKeys;
                                bool mPending = !idleMouseOk || directMouse.HasButtons;
                                if (kPending || mPending)
                                {
                                    lastDirectRealFrameTick = 0;
                                    if (kPending) { directKeyReleasePending = true; nextDirectKeyRetry = tick + 100; }
                                    if (mPending) { directMouseReleasePending = true; nextDirectMouseRetry = tick + 100; }
                                }
                            }
                            lastDirectIdleTick = tick;
                        }
                        if (!wantTelem && (rateMeter.Fresh || rateMeter.Measuring))
                            rateMeter.Reset();

                        // Adaptive cadence: 16 ms batched drain (~60 Hz) when idle in Direct mode (cuts idle CPU >20x),
                        // immediately switching to 0 ms instant drain whenever Radial Wheel, Hardware Test, or Mute/chord press is active!
                        bool wantFast = radialOpen || radialOpening || radialDetector.IsHolding || muteTap.IsHolding || DiagnosticsRequested || directLoadActive;

                        int rawCount = 0;
                        if (rawReceiver.IsActive)
                            rawCount = rawReceiver.DrainFrames(passiveHid.IsActive || !wantFast ? 0 : 12, passiveBatch, out deviceChanged);

                        bool sawMatched = false;
                        bool hpChanged = false;
                        bool hpPlugEdge = false;
                        bool directBtIdleTriggered = false;
                        if (rawCount > 0)
                        {
                            ConsumePassiveBatch(wantRadial, wantTelem, wantMute, wantShortcuts, wantBtIdle, monoClock, out sawMatched, out hpChanged, out hpPlugEdge, out directBtIdleTriggered);
                            if (sawMatched)
                            {
                                lastRawFrameTick = Environment.TickCount64;
                                if (passiveHid.IsActive)
                                    passiveHid.Stop();
                            }
                        }
                        if (!sawMatched && needPassive && probe.Connected && (!probe.Bluetooth || wantTelem) && (!rawReceiver.IsActive || tick - lastRawFrameTick >= 550))
                        {
                            if (passiveHid.TryEnsure(probe.Path, probe.Bluetooth, tick))
                            {
                                if (!loggedFallback)
                                {
                                    loggedFallback = true;
                                    Log.Write("直连模式启用只读共享监听兜底（Raw Input 静默或受 UIPI 拦截）");
                                }
                                if (passiveHid.DrainFrames(wantFast ? 12 : 0, passiveBatch) > 0)
                                    ConsumePassiveBatch(wantRadial, wantTelem, wantMute, wantShortcuts, wantBtIdle, monoClock, out _, out hpChanged, out hpPlugEdge, out directBtIdleTriggered);
                                else if (wantTelem)
                                    rateMeter.Tick(monoClock.ElapsedMilliseconds);
                            }
                            else if (wantTelem)
                            {
                                rateMeter.Tick(monoClock.ElapsedMilliseconds);
                            }
                        }
                        else if (!sawMatched)
                        {
                            if (!needPassive || !probe.Connected || (probe.Bluetooth && !wantTelem)) passiveHid.Stop();
                            if (wantTelem) rateMeter.Tick(monoClock.ElapsedMilliseconds);
                        }
                        if (hpChanged || hpPlugEdge)
                        {
                            Current = BuildDirectStatus(currentProfile);
                            nextUiPublish = Environment.TickCount64 + (TelemetryRequested || DiagnosticsRequested ? 64 : 250);
                            if (hpPlugEdge) RaisePhysicalHeadphonePlugged();
                        }

                        tick = Environment.TickCount64;
                        bool uipiBlockedDirect = wantBtIdle && !passiveHid.IsActive && !VirtualSense.Elevated && Native.IsForegroundElevated();
                        bool canObserveDirectBt = wantBtIdle && (rawReceiver.IsActive || passiveHid.IsActive) && !uipiBlockedDirect;
                        if (!directBtIdleTriggered)
                        {
                            directBtIdleTriggered = btIdle.OnTick(probe.Connected, probe.Bluetooth, probe.Path, canObserveDirectBt, BtIdleDisconnectMinutes, tick);
                            SyncBtIdleSnapshot(btIdle);
                        }
                        if (directBtIdleTriggered)
                        {
                            if (TryBeginBtIdleDisconnectOp())
                            {
                                try
                                {
                                    int idleMins = BtIdleDisconnectMinutes;
                                    string idleModel = probe.Model;
                                    string idlePath = probe.Path;
                                    BluetoothDisconnect.TryResolveBluetoothAddress(idlePath, null, out ulong idleMac, out string idleSrc);
                                    ResetDirectInputs(preserveFingerLock: false, resetMapper: true, nowTick: tick, forceImmediate: true);
                                    rawReceiver.Stop();
                                    passiveHid.Stop();
                                    ExecuteBtIdleDisconnect(idleModel, idlePath, idleMac, idleSrc, idleMins, callerHoldsOpGate: true);
                                }
                                finally
                                {
                                    EndBtIdleDisconnectOp();
                                }
                                // Route post-disconnect through the normal probe & transport reconciliation path below
                                // so btFlipped / Desired.ForTransport() / Direct audio / battery state stay completely consistent.
                                deviceChanged = true;
                                nextProbe = 0;
                                tick = Environment.TickCount64;
                            }
                            else
                            {
                                btIdle.DeferTriggerOnContention(BtIdleDisconnectMinutes, tick);
                                SyncBtIdleSnapshot(btIdle);
                            }
                        }
                        if (radialOpening && !radialOpen && tick - Interlocked.Read(ref radialOpeningAtMs) >= RadialOpenAckTimeoutMs)
                        {
                            lock (radialGate) radialOpening = false;
                        }

                        int curDevEpoch = Volatile.Read(ref deviceChangeEpoch);
                        bool externalDevChange = curDevEpoch != seenDevEpoch;
                        if (externalDevChange) seenDevEpoch = curDevEpoch;

                        bool forcePublish = false;
                        if (deviceChanged || externalDevChange || tick >= nextProbe)
                        {
                            if (deviceChanged || externalDevChange)
                            {
                                retryStep = 0;
                                nextRetryAt = 0;
                            }
                            var prevProbe = probe;
                            var updated = Reports.ProbePhysical(prevProbe.Path);
                            bool pathSwapped = !updated.Path.Equals(prevProbe.Path, StringComparison.OrdinalIgnoreCase);
                            bool btFlipped = updated.Bluetooth != prevProbe.Bluetooth;
                            // After WM_DEVICECHANGE, USB MI_03 HID can finish enumerating 300-1500ms later
                            // (often passing through a transient disconnected probe state first); keep the
                            // 3-step burst alive until a connected device actually arrives/swaps!
                            bool settledConnectedChange = updated.Connected && (pathSwapped || !prevProbe.Connected);
                            if (deviceChanged || externalDevChange)
                            {
                                probeBurstStep = settledConnectedChange ? 0 : 1;
                                nextProbe = probeBurstStep > 0 ? tick + 400 : tick + 10_000;
                            }
                            else if (probeBurstStep > 0 && !settledConnectedChange)
                            {
                                probeBurstStep++;
                                if (probeBurstStep == 2) nextProbe = tick + 500;
                                else if (probeBurstStep == 3) nextProbe = tick + 750;
                                else { probeBurstStep = 0; nextProbe = tick + 10_000; }
                            }
                            else
                            {
                                probeBurstStep = 0;
                                nextProbe = tick + 10_000;
                            }
                            if (pathSwapped || updated.Connected != prevProbe.Connected)
                            {
                                passiveHid.Stop();
                                rateMeter.Reset();
                                Telemetry.Reset();
                                batteryStabilizer.Reset();
                                chargeEta.Reset();
                                ResetDirectInputs(preserveFingerLock: false, nowTick: tick);
                                passiveBat = -1;
                                passiveChg = false;
                                passiveBatFull = false;
                                passiveFull = false;
                                passiveReportFull = null;
                                lastPassiveReportTick = -1;
                                passiveHeadphone = null;
                                AudioGuard.SetPhysicalHeadphoneSafetyState(-1);
                                lastPassiveBatTick = -1;
                                passiveEta = ChargeEtaEstimate.None;
                                lastRawFrameTick = tick;
                                lastSelectedPath = updated.Path;
                                devGen = AdvanceDeviceGeneration();
                                if (updated.Connected) Telemetry.BindDeviceGeneration(devGen);
                                forcePublish = true;
                            }
                            if (updated != prevProbe)
                            {
                                probe = updated;
                                forcePublish = true;
                            }
                            if (btFlipped)
                            {
                                var rawNext = Desired;
                                var nextForTransport = rawNext.ForTransport(probe.Bluetooth);
                                if (nextForTransport.Mode != OutputMode.Direct)
                                {
                                    directAudio.Dispose();
                                    break;
                                }
                                lastRawProfile = rawNext;
                                currentProfile = nextForTransport;
                                lastSpeaker = currentProfile.Speaker;
                                lastMuteMic = currentProfile.MuteMic;
                                forcePublish = true;
                            }
                            if (updated.Connected && (!prevProbe.Connected || pathSwapped || (prevProbe.Bluetooth && !updated.Bluetooth)))
                            {
                                directAudio.ClearManualMicOverride();
                                ApplyDirectAudio(currentProfile);
                                forcePublish = true;
                            }
                            else if (!updated.Connected && prevProbe.Connected)
                            {
                                passiveHid.Stop();
                                ResetDirectInputs(preserveFingerLock: false, resetMapper: true, nowTick: tick);
                                directAudio.Dispose();
                                directWarning = "";
                                rawReceiver.InvalidateDevices();
                                NotifyRadialDisconnect();
                                forcePublish = true;
                            }
                        }

                        if (forcePublish || tick >= nextUiPublish)
                        {
                            nextUiPublish = tick + (wantTelem || radialOpen ? 250 : 500);
                            Current = BuildDirectStatus(currentProfile);
                        }

                        // Coalesce idle Direct-mode polling cleanly in the kernel (wakes immediately on stop/Desired/WM_DEVICECHANGE).
                        bool wantFastAfter = radialOpen || radialOpening || radialDetector.IsHolding || muteTap.IsHolding || DiagnosticsRequested || directLoadActive;
                        if (!wantFastAfter && !Restart && !IsTakeoverRecoveryPending)
                        {
                            int sleepMs = directMapper.HasActiveTransientPulse ? 12 : !needPassive ? 100 : !probe.Connected ? 60 : wantShortcuts ? 12 : wantTelem ? 16 : 24;
                            if (directKeyReleasePending || directMouseReleasePending || HasDanglingInputs) sleepMs = Math.Min(sleepMs, 50);
                            if (WaitHandle.WaitAny(directWaits, sleepMs) == 0) break;
                        }
                        else if (wantFastAfter && !Restart && !passiveHid.IsActive && !(DiagnosticsRequested && rawReceiver.IsActive))
                        {
                            if (WaitHandle.WaitAny(directWaits, 4) == 0) break;
                        }
                    }
                    }finally{
                        if (pendingDirectShortcutSuppress || directMapper.HasSuppressedShortcuts)
                            Volatile.Write(ref pendingRecoverySuppress, 1);
                        directKeys.Reset();
                        directMouse.Reset();
                        CaptureDanglingInputs(directKeys, directMouse);
                        passiveHid.Stop();
                    }
                    continue;
                }
                rawReceiver.Stop();
                passiveHid.Stop();
                var d=Reports.Find();
                if(!ReferenceEquals(rawInitial,Desired))continue;
                bool devBt = d.GetMaxInputReportLength() > 64;
                initial = rawInitial.ForTransport(devBt);
                if(initial.Mode == OutputMode.Direct) continue;
                // Pre-check DS5/DSE prerequisites BEFORE HidHide cloaking or opening physical HID / sending BT EnableMotion(0x05).
                // When prerequisites are missing and HidHide+ViGEmBus XInput fallback isn't viable, never hold the physical
                // controller handle idle or force BT into 0x31 report mode (which breaks native games like Genshin).
                // Returns true when the wait ended because the physical controller was unplugged.
                bool WaitPrerequisiteNotReady(
                    HidDevice dev,
                    bool isDevBt,
                    Profile rawRef,
                    Profile resolved,
                    string? preErr,
                    bool periodicRecheck = true,
                    int? initialSeenEpoch = null,
                    long? wakeAtTickMs = null)
                {
                    btIdle.Reset();
                    SyncBtIdleSnapshot(btIdle);
                    if (filter.Active) filter.Release(cycleOnRelease: false);
                    string preModel = dev.ProductID == 0x0df2 ? "DualSense Edge" : "DualSense";
                    string prePath = Reports.NormalizeDevicePath(dev.DevicePath);
                    string msg = preErr ?? L.T("DS5 / DSE 驱动未就绪", "DS5 / DSE driver not ready");
                    if (error != msg) { error = msg; Log.Write(msg); }
                    Current = new(preModel, L.T("未就绪", "Not ready"), null, default, 0, false, resolved.Title, msg, OutputMode.Direct, false, false)
                    {
                        Authoritative = true,
                        Released = true,
                        ProbedConnected = true,
                        ProbedBluetooth = isDevBt,
                        DevicePath = prePath
                    };
                    int seenEpoch = initialSeenEpoch ?? Volatile.Read(ref deviceChangeEpoch);
                    long recheckAt = periodicRecheck ? Environment.TickCount64 + 2500 : (wakeAtTickMs ?? long.MaxValue);
                    WaitHandle[] waitHandles = [stop, engineWake];
                    while (!Restart && !stop.WaitOne(0) && ReferenceEquals(Desired, rawRef))
                    {
                        if (IsReclaimQuiescePending || IsTakeoverRecoveryPending) break;
                        if (!Reports.IsDevicePresent(dev.DevicePath)) return true;
                        if (Volatile.Read(ref deviceChangeEpoch) != seenEpoch) break;
                        if (isDevBt && Reports.HasPhysicalUsb()) break;
                        long nowWait = Environment.TickCount64;
                        if (nowWait >= recheckAt) break;
                        RetryDanglingInputs(nowWait);
                        int sleepCap = HasDanglingInputs ? 100 : 500;
                        if (recheckAt != long.MaxValue)
                            sleepCap = (int)Math.Clamp(recheckAt - nowWait, 1, sleepCap);
                        if (WaitHandle.WaitAny(waitHandles, sleepCap) == 0) break;
                    }
                    return false;
                }
                bool isSonyPre = initial.Mode is OutputMode.DS5 or OutputMode.DSE;
                bool ds5PrereqOk = true;
                string? ds5PreErr = null;
                if (isSonyPre)
                {
                    bool wantCompPre = VirtualSense.IsUsbipAvailable();
                    ds5PrereqOk = VirtualSense.CheckPrerequisites(wantCompPre, out ds5PreErr, isBluetooth: devBt, isStoreBuild: StoreEnv.IsStoreBuild);
                }
                bool canFallbackXbox = isSonyPre && !ds5PrereqOk
                    && ShouldFallbackSonyToXInput(
                        initial.Mode,
                        isBluetooth: devBt,
                        managed: initial.Managed,
                        vigemAvailable: devBt && initial.Managed && VirtualSense.IsVigemAvailable());
                if (isSonyPre && !ds5PrereqOk && !canFallbackXbox)
                {
                    WaitPrerequisiteNotReady(d, devBt, rawInitial, initial, ds5PreErr);
                    continue;
                }
                string preActivePath = Reports.NormalizeDevicePath(d.DevicePath);
                if (!preActivePath.Equals(lastSelectedPath, StringComparison.OrdinalIgnoreCase))
                {
                    lastSelectedPath = preActivePath;
                    AdvanceDeviceGeneration();
                }
                long preDevGen = Interlocked.Read(ref deviceGenCounter);
                if (isSonyPre && wiredSonyLatch.IsLatched)
                {
                    int observedEpoch = Volatile.Read(ref deviceChangeEpoch);
                    long nowCheckMs = Environment.TickCount64;
                    long curArrivalFt = Reports.TryGetDeviceLastArrivalFileTime(d.DevicePath);
                    if (wiredSonyLatch.MatchesOrInvalidate(
                            isBluetooth: devBt,
                            raw: rawInitial,
                            normalizedPath: preActivePath,
                            devGen: preDevGen,
                            currentArrivalFileTime: curArrivalFt,
                            currentEpoch: observedEpoch,
                            nowMs: nowCheckMs))
                    {
                        long? graceWake = !wiredSonyLatch.HasArrivalEvidence && wiredSonyLatch.IsWithinSelfCycleGrace(nowCheckMs)
                            ? wiredSonyLatch.SelfCycleGraceUntilMs
                            : null;
                        if (WaitPrerequisiteNotReady(d, devBt, rawInitial, initial, wiredSonyLatch.Error,
                                periodicRecheck: false, initialSeenEpoch: observedEpoch, wakeAtTickMs: graceWake))
                        {
                            AdvanceDeviceGeneration();
                            wiredSonyLatch.Clear();
                        }
                        continue;
                    }
                }
                if (!isSonyPre || devBt)
                    wiredSonyLatch.Clear();
                string preFilterWarning = "";
                bool transportSwitchedDuringCycle = false;
                if(initial.Virtual && initial.Managed){
                    try{
                        string initialDevId = Takeover.DeviceId(d.DevicePath);
                        bool allowAcquireCycle = !HasUnsettledCleanupFor(preActivePath);
                        if (!allowAcquireCycle)
                            Log.Write("检测到同一设备仍有未完全释放的 HID 句柄，本次接管跳过物理热重载以避免自否决");
                        if(!filter.Active)filter.Start(d.DevicePath, cycleHandle: allowAcquireCycle);
                        if(filter.SteamAllowlisted)preFilterWarning=L.T("HidHide 白名单包含 Steam，请在 HidHide 中移除 Steam 避免双输入。","Steam is allowlisted in HidHide. Remove Steam in HidHide Client to prevent double input.");
                        // Re-acquire HidDevice after HID devnode hot-reload so InputStream binds to the fresh interface.
                        // Generous 1200 ms window covers slower Bluetooth HID re-enumeration as well as USB.
                        HidDevice? refreshed = null;
                        for(int attempt=0;attempt<24 && !stop.WaitOne(0);attempt++){
                            try{ refreshed = Reports.Find(); break; }
                            catch(IOException){ Thread.Sleep(50); }
                        }
                        if(refreshed == null)
                        {
                            // Never record startup failures or physically cycle the devnode during shutdown (B6-R3).
                            if (stop.WaitOne(0))
                            {
                                filter.Release(cycleOnRelease: false);
                                transportSwitchedDuringCycle = true;
                            }
                            else
                            {
                                // Failed to re-acquire the cycled HID interface: distinguish genuine unplug from persistent
                                // wired USB post-cloak re-enumeration timeout so we never infinite-cloak/cycle.
                                bool stillPresent = Reports.IsDevicePresent(d.DevicePath);
                                if (isSonyPre && !devBt && stillPresent &&
                                    wiredSonyLatch.RecordPreSessionFailure(rawInitial, preActivePath, preDevGen, deviceStillPresent: true))
                                {
                                    bool releaseCycleAllowed = ShouldCycleHidOnRelease(
                                        isBluetooth: false,
                                        nextModeForTransport: initial.Mode,
                                        btIdleDisconnectRequested: false,
                                        hasPhysicalUsb: true,
                                        devicePresent: stillPresent,
                                        stopping: stop.WaitOne(0),
                                        wiredSonyRelease: true,
                                        handlesSettled: !HasUnsettledCleanupFor(preActivePath));
                                    bool actuallyCycled = filter.Release(cycleOnRelease: releaseCycleAllowed);
                                    if (actuallyCycled && !stop.WaitOne(0))
                                    {
                                        for (int attempt = 0; attempt < 10 && !stop.WaitOne(0); attempt++)
                                        {
                                            if (Reports.ProbePhysical().Connected) break;
                                            if (stop.WaitOne(50)) break;
                                        }
                                    }
                                    string reEnumMsg = L.F(
                                        "{0} 接管后重新枚举超时，已释放实体手柄保持原生直连，请检查 HidHide 或驱动状态。",
                                        "{0} HID re-enumeration timed out after cloaking; released physical controller for native Direct mode.",
                                        initial.ModeName);
                                    Log.Write("有线 USB " + reEnumMsg);
                                    wiredSonyLatch.Arm(
                                        rawInitial,
                                        preActivePath,
                                        preDevGen,
                                        reEnumMsg,
                                        Reports.TryGetDeviceLastArrivalFileTime(d.DevicePath),
                                        Volatile.Read(ref deviceChangeEpoch),
                                        Environment.TickCount64,
                                        actuallyCycled);
                                }
                                else
                                {
                                    if (!stillPresent) wiredSonyLatch.ClearPreSessionFailures();
                                    filter.Release(cycleOnRelease: false);
                                }
                                transportSwitchedDuringCycle = true;
                            }
                        }
                        else
                        {
                            bool refreshedBt = refreshed.GetMaxInputReportLength() > 64;
                            string refreshedDevId = "";
                            try { refreshedDevId = Takeover.DeviceId(refreshed.DevicePath); } catch { }
                            if (refreshedBt != devBt || string.IsNullOrEmpty(refreshedDevId) || !refreshedDevId.Equals(initialDevId, StringComparison.OrdinalIgnoreCase))
                            {
                                // Transport or physical device identity changed/unverified mid-HidHide cycle (e.g., USB plugged in during BT cycle):
                                // release the stale lease without cycling and restart device selection cleanly!
                                wiredSonyLatch.ClearPreSessionFailures();
                                filter.Release(cycleOnRelease: false);
                                transportSwitchedDuringCycle = true;
                            }
                            else
                            {
                                d = refreshed;
                            }
                        }
                    }catch(Exception ex){
                        filter.Release(cycleOnRelease: false);
                        preFilterWarning=L.T("未接管 · ","Not cloaked · ")+ex.Message;
                    }
                }
                if (transportSwitchedDuringCycle) continue;
                // After attempting HidHide, re-verify fallback viability before constructing enhanced InputStream
                // (prevents BT EnableMotion(0x05) when DS5 prereqs failed and HidHide failed to activate).
                if (isSonyPre && !ds5PrereqOk && !filter.Active)
                {
                    WaitPrerequisiteNotReady(d, devBt, rawInitial, initial, ds5PreErr);
                    continue;
                }
                string activePath = Reports.NormalizeDevicePath(d.DevicePath);
                if (!activePath.Equals(lastSelectedPath, StringComparison.OrdinalIgnoreCase))
                {
                    lastSelectedPath = activePath;
                    AdvanceDeviceGeneration();
                }
                long activeDevGen = Interlocked.Read(ref deviceGenCounter);
                bool request=initial.Virtual && initial.Exclusive && !ReferenceEquals(rawInitial, failedExclusive);
                BtIdleDisconnectRequest btIdleReq = default;
                InputStream? activeStream = null;
                List<BluetoothPacer>? unjoinedPacers = null;
                bool wiredSonyRelease = false;
                bool wiredSonyEstablished = false;
                Profile? wiredSonyFailProfile = null;
                string? wiredSonyFailError = null;
                bool actuallyCycledOnRelease = false;
                try
                {
                    try
                    {
                        using (var s=new InputStream(d,request,true))
                        {
                            activeStream = s;
                            if(initial.Mode==OutputMode.Keyboard)
                            {
                                activeKeyboardSession = true;
                                try { btIdleReq = KeyboardSession(d,s,rawInitial,initial,rawReceiver,btIdle); }
                                finally { activeKeyboardSession = false; }
                            }
                            else
                            {
                                activeVirtualSession = true;
                                try
                                {
                                    Session(d, s, request, rawReceiver, btIdle,
                                        out btIdleReq, out wiredSonyRelease, out wiredSonyEstablished,
                                        out wiredSonyFailProfile, out wiredSonyFailError, out unjoinedPacers,
                                        preFilterWarning);
                                }
                                finally { activeVirtualSession = false; }
                            }
                        }
                    }
                    catch (Exception startEx) when (isSonyPre && !devBt && !wiredSonyEstablished && !wiredSonyRelease && !stop.WaitOne(0))
                    {
                        bool stillPresent = Reports.IsDevicePresent(d.DevicePath);
                        if (wiredSonyLatch.RecordPreSessionFailure(rawInitial, activePath, activeDevGen, stillPresent))
                        {
                            wiredSonyRelease = true;
                            wiredSonyFailProfile = rawInitial;
                            wiredSonyFailError = startEx is IOException && !string.IsNullOrWhiteSpace(startEx.Message)
                                ? startEx.Message
                                : L.F("{0} 启动失败，已释放实体手柄保持原生直连 · {1}",
                                      "{0} failed to start; released physical controller for native Direct mode · {1}",
                                      initial.ModeName, startEx.GetType().Name);
                            Log.Write($"有线 USB {initial.ModeName} 连续启动失败，释放实体手柄保持原生直连：{startEx.Message}");
                        }
                        else
                        {
                            throw;
                        }
                    }
                    finally
                    {
                        // All physical HID handles (InputStream + retiring BT async close + detached feature ioctls,
                        // BluetoothPacer, RawInput, PassiveHidReader) MUST be confirmed closed BEFORE
                        // filter.Release(cycleOnRelease: true) calls CM_Disable_DevNode, otherwise DualFusion.exe
                        // self-vetoes PnP (CR_REMOVE_VETOED = 0x17 / Event 225).
                        rawReceiver.Stop();
                        passiveHid.Stop();
                        if (activeStream != null && !activeStream.DisposeHandlesSettled)
                            unsettledCleanups.RecordStream(activePath, activeStream);
                        if (unjoinedPacers != null)
                        {
                            for (int i = 0; i < unjoinedPacers.Count; i++)
                                unsettledCleanups.RecordUnjoinedPacer(activePath, unjoinedPacers[i]);
                        }
                        bool allHandlesSettled = !HasUnsettledCleanupFor(activePath);
                        bool cycleOnRelease = false;
                        if (filter.Active && !stop.WaitOne(0) && !btIdleReq.Requested)
                        {
                            var nextMode = Desired.ForTransport(devBt).Mode;
                            if (nextMode == OutputMode.Direct || (wiredSonyRelease && !devBt))
                            {
                                bool hasPhysicalUsb = devBt && Reports.HasPhysicalUsb();
                                bool devicePresent = Reports.IsDevicePresent(d.DevicePath);
                                if (!allHandlesSettled && ShouldCycleHidOnRelease(devBt, nextMode, btIdleReq.Requested, hasPhysicalUsb, devicePresent, stopping: false, wiredSonyRelease: wiredSonyRelease, handlesSettled: true))
                                    Log.Write("检测到未完全释放的 HID 句柄，已恢复 HidHide 规则并跳过物理热重载以避免自否决");
                                cycleOnRelease = ShouldCycleHidOnRelease(
                                    isBluetooth: devBt,
                                    nextModeForTransport: nextMode,
                                    btIdleDisconnectRequested: btIdleReq.Requested,
                                    hasPhysicalUsb: hasPhysicalUsb,
                                    devicePresent: devicePresent,
                                    stopping: false,
                                    wiredSonyRelease: wiredSonyRelease,
                                    handlesSettled: allHandlesSettled);
                            }
                        }
                        try { ObserveInput?.Invoke(new(null)); }
                        finally { actuallyCycledOnRelease = filter.Release(cycleOnRelease: cycleOnRelease); }
                    }
                    if (wiredSonyRelease && actuallyCycledOnRelease && !stop.WaitOne(0))
                    {
                        // Wait briefly for Windows PnP to recreate the cycled USB HID interface so the next iteration
                        // enters WaitPrerequisiteNotReady cleanly instead of briefly flashing "Waiting for DualSense".
                        for (int attempt = 0; attempt < 10 && !stop.WaitOne(0); attempt++)
                        {
                            if (Reports.ProbePhysical().Connected) break;
                            if (stop.WaitOne(50)) break;
                        }
                    }
                    if (wiredSonyFailProfile != null)
                    {
                        wiredSonyLatch.Arm(
                            wiredSonyFailProfile,
                            activePath,
                            activeDevGen,
                            wiredSonyFailError ?? "",
                            Reports.TryGetDeviceLastArrivalFileTime(d.DevicePath),
                            Volatile.Read(ref deviceChangeEpoch),
                            Environment.TickCount64,
                            actuallyCycledOnRelease);
                    }
                    if (btIdleReq.Requested)
                    {
                        ExecuteBtIdleDisconnect(btIdleReq.Model, btIdleReq.DevicePath, btIdleReq.Mac, btIdleReq.Source, btIdleReq.Minutes, callerHoldsOpGate: btIdleReq.OpGateHeld);
                    }
                }
                finally
                {
                    if (btIdleReq.OpGateHeld) EndBtIdleDisconnectOp();
                }
            }catch(Exception e){
                rawReceiver.Stop();
                passiveHid.Stop();
                batteryStabilizer.Reset();
                chargeEta.Reset();
                btIdle.Reset();
                SyncBtIdleSnapshot(btIdle);
                NotifyRadialDisconnect();
                if (wiredSonyLatch.IsLatched && !wiredSonyLatch.IsWithinSelfCycleGrace(Environment.TickCount64) && !Reports.ProbePhysical().Connected)
                {
                    AdvanceDeviceGeneration();
                    wiredSonyLatch.Clear();
                }
                if(error!=e.Message){error=e.Message;Log.Write(error);}
                Current=new(Note:e.Message){Authoritative=true};
                var failed=Desired;
                for(int retry=0;retry<26 && !Restart && ReferenceEquals(Desired,failed);retry++)
                {
                    if (IsReclaimQuiescePending || IsTakeoverRecoveryPending) break;
                    RetryDanglingInputs(Environment.TickCount64);
                    if(stop.WaitOne(50))break;
                }
            }
        }
        RetryDanglingInputs(long.MaxValue);
        try{filter.Dispose();}catch(Exception e){Log.Write(e.Message);}
    }

    BtIdleDisconnectRequest KeyboardSession(HidDevice d,InputStream stream,Profile rawInitialProfile,Profile initialProfile,GameBarInput rawReceiver,BtIdleTracker btIdle){
        BtIdleDisconnectRequest btIdleReq = default;
        using var keys=new KeyboardOutput();
        using var mouse=new MouseOutput();
        using var audio=new AudioGuard();
        var touchMapper=new Mapper();
        var stickMouse=new StickMouseMapper();
        var rawBatch=new List<GameBarInput.RawFrame>(32);
        var kbClock=Stopwatch.StartNew();
        long kbPrevTicks=0;
        var lastRawDesired = rawInitialProfile;
        var p = initialProfile;
        long nextUsbPreemptCheck = Environment.TickCount64 + 10_000;
        int kbPreemptBurst = 0;
        int kbSeenDevEpoch = Volatile.Read(ref deviceChangeEpoch);
        long seenMicGen = Interlocked.Read(ref manualMicGen);
        long seenBaselineGen;
        lock (renderBaselineGate) seenBaselineGen = renderBaselineGen;
        long seenLedGen = -1;
        long devGen = Interlocked.Read(ref deviceGenCounter);
        Telemetry.BindDeviceGeneration(devGen);
        string devPath = Reports.NormalizeDevicePath(d.DevicePath);
        string audioWarning="";
        bool bt = d.GetMaxInputReportLength() > 64;
        if (!bt) btIdle.Reset();
        else stream.PrewarmBtAsyncPool();
        bool btIdleExit = false;
        int kbSeq = 0;
        var kbOutBuf = new byte[bt ? 78 : 48];
        var kbKaBuf = bt ? new byte[78] : Array.Empty<byte>();
        var kbPlayerLed = new PlayerLedBatteryController();
        bool kbBtLightbarInitDone = !bt;
        BtEnhancedReportRetry kbEnhancedRetry = default;
        BtAntiSniffPolicy kbAntiSniff = default;
        void DrainKbKeepAliveCompletions(long nowMs)
        {
            if (stream.TryDrainBtStreamingCompletions(out var comp, out _))
            {
                kbAntiSniff.ApplyCompletions(in comp, nowMs, out int okCnt, out _);
                if (okCnt > 0) Interlocked.Add(ref btKeepAliveSent, okCnt);
            }
        }
        // Unified sync write helper: drains & attributes prior async keepalive completions in finally
        // BEFORE applying the newer sync write outcome (AGENTS.md §4.2), using post-write monotonic time.
        void WriteKbSync(byte[] data, int count)
        {
            InputStream.BtStreamCompletionBatch drained = default;
            try
            {
                stream.Write(data, count, out drained);
            }
            finally
            {
                if (bt && drained.HasAny)
                {
                    long drainedMs = Environment.TickCount64;
                    kbAntiSniff.ApplyCompletions(in drained, drainedMs, out int okCnt, out _);
                    if (okCnt > 0) Interlocked.Add(ref btKeepAliveSent, okCnt);
                }
            }
            if (bt) kbAntiSniff.RecordOutboundWrite(Environment.TickCount64);
        }
        void UpdateKeyboardPlayerLed(bool full, uint sensorTimestamp, int stableBat, bool stableChg, bool batFull, long wallNow)
        {
            int desired = kbPlayerLed.Evaluate(p.PlayerLedBattery, devGen, stableBat, stableChg, batFull, wallNow);
            if (desired < 0) return;
            if (!kbBtLightbarInitDone && p.PlayerLedBattery)
            {
                bool startupReady = !full || sensorTimestamp >= 10_200_000u || kbClock.ElapsedMilliseconds >= 3500;
                if (!startupReady) return;
                try
                {
                    int initLen = Reports.WriteTo(kbOutBuf, bt: true, kbSeq++, p, 0, light: false, triggers: false, vibration: false, lightbarSetupOut: true);
                    WriteKbSync(kbOutBuf, initLen);
                    kbBtLightbarInitDone = true;
                }
                catch
                {
                    kbPlayerLed.MarkWriteFailed(wallNow);
                    return;
                }
            }
            try
            {
                int n = Reports.WriteTo(kbOutBuf, bt, kbSeq++, p, 0, light: false, triggers: false, vibration: false, playerLeds: desired);
                WriteKbSync(kbOutBuf, n);
                kbPlayerLed.MarkWritten(desired, p.PlayerLedBattery);
            }
            catch
            {
                kbPlayerLed.MarkWriteFailed(wallNow);
            }
        }
        rawReceiver.SetTargetPath(d.DevicePath);
        bool useRawInput=false,loggedRawSwitch=false;
        long lastRawRxTick=0,lastPresentCheck=0;
        if (!bt && p.MuteMic)
        {
            try { audio.Apply(-1, true); }
            catch (Exception e) { audioWarning = L.T("音频：", "Audio: ") + e.Message; Log.Write(e.Message); }
        }
        string? changes=null;
        keys.Accepted=(key,down)=>{
            if(ObserveInput==null)return;
            var label=L.T("键盘 ","Key ")+KeyboardOutput.Label(key)+(down?L.T(" 按下"," down"):L.T(" 松开"," up"));
            changes=changes==null?label:changes+L.T("、",", ")+label;
        };
        void Report(Frame? input,bool waiting=false,DateTimeOffset received=default){
            if(input!=null || changes!=null)ObserveInput?.Invoke(new(input,OutputMode.Keyboard,Keys:changes,Waiting:waiting,
                Received:received,Submitted:changes==null?default:DateTimeOffset.UtcNow));
            changes=null;
        }
        var raw=new byte[d.GetMaxInputReportLength()];
        string model=d.ProductID==0x0df2?"DualSense Edge":"DualSense";
        long start=Environment.TickCount64,ui=start-40;
        int selfPid=Environment.ProcessId;
        int pid=-1,count=0,rate=0;
        bool matched=false;
        bool wasRadialSuppressed=false;
        long lastKbValidFrameTick=Environment.TickCount64;
        long kbQuietSince=-1;
        bool kbKeySilentZeroed=false;
        bool kbMouseSilentZeroed=false;
        long nextKbKeyRetry=0;
        long nextKbMouseRetry=0;
        void CheckKeyboardIdleOrFocusLoss(long tickNow){
            int foreground=Native.RawForegroundPid();
            bool focusChanged=pid!=foreground;
            if(focusChanged){
                pid=foreground;
                matched=IsKeyboardForegroundMatched(p.Exe,pid,selfPid,Native.ImagePath);
            }
            bool suppressAll=GameBarFocused || radialOpen || radialOpening;
            bool suppressSelfKb=ShouldSuppressSelfKeyboard(IsKeyboardCaptureActive,DiagnosticsRequested,pid!=0 && pid==selfPid);
            var (kbAllowedNow,mouseAllowedNow)=KeyboardWatchdogEligibility(p.Exe,matched,suppressAll,HasDanglingInputs,suppressSelfKb);
            bool silent=tickNow-lastKbValidFrameTick>=(bt?220:120);
            bool preserveMouseArm=!focusChanged && !silent && mouseAllowedNow;
            if(focusChanged || !kbAllowedNow || silent){
                if(!kbKeySilentZeroed || focusChanged){
                    kbKeySilentZeroed=true;
                    nextKbKeyRetry=0;
                    if(keys.HasHeldKeys)TryResetPendingKey(keys,tickNow,ref nextKbKeyRetry,preserveMouseArm);
                    else if(preserveMouseArm)keys.DisarmKeysOnly();
                    else keys.Reset();
                    Report(null);
                }else if(keys.HasHeldKeys){
                    TryResetPendingKey(keys,tickNow,ref nextKbKeyRetry,preserveMouseArm);
                }
            }else if(kbKeySilentZeroed && keys.HasHeldKeys){
                TryResetPendingKey(keys,tickNow,ref nextKbKeyRetry,preserveMouseArm);
            }
            if(focusChanged || !mouseAllowedNow || silent){
                if(!kbMouseSilentZeroed || focusChanged){
                    kbMouseSilentZeroed=true;
                    nextKbMouseRetry=0;
                    keys.DisarmMouseOnly();
                    if(mouse.HasButtons)TryResetPendingMouse(mouse,tickNow,ref nextKbMouseRetry);
                    stickMouse.Reset();
                    touchMapper.ResetTransientState(preserveFingerLock: false, suppressHeldOnResume: true);
                }else if(mouse.HasButtons){
                    TryResetPendingMouse(mouse,tickNow,ref nextKbMouseRetry);
                }
            }else if(kbMouseSilentZeroed && mouse.HasButtons){
                TryResetPendingMouse(mouse,tickNow,ref nextKbMouseRetry);
            }
        }
        bool RequestKeyboardBtIdleDisconnect(long nowMs)
        {
            if (!TryBeginBtIdleDisconnectOp())
            {
                btIdle.DeferTriggerOnContention(BtIdleDisconnectMinutes, nowMs);
                SyncBtIdleSnapshot(btIdle);
                return false;
            }
            try
            {
                int idleMins = BtIdleDisconnectMinutes;
                BluetoothDisconnect.TryResolveBluetoothAddress(d.DevicePath, stream.TryGetFeature09, out ulong mac, out string src);
                btIdleReq = new BtIdleDisconnectRequest(true, mac, src, idleMins, model, d.DevicePath, OpGateHeld: true);
                btIdleExit = true;
                return true;
            }
            catch
            {
                EndBtIdleDisconnectOp();
                throw;
            }
        }
        void ProcessFrame(Frame frame,double kbElapsed,DateTimeOffset received,bool evaluateBtIdleNow=true,long batchQpc=0,bool isBatchInterior=false){
            long rxQpc=DiagnosticsRequested?(batchQpc!=0?batchQpc:Stopwatch.GetTimestamp()):0;
            long workStartQpc=DiagnosticsRequested?Stopwatch.GetTimestamp():0;
            long now=Environment.TickCount64;
            var (kbStableBat,kbStableChg)=batteryStabilizer.Observe(devGen,frame.Full,frame.Battery,frame.Charging,now);
            var kbEta=chargeEta.Observe(devGen,model,true,frame.Full && kbStableBat>=0,kbStableBat,kbStableChg,frame.BatteryFull,now);
            UpdateKeyboardPlayerLed(frame.Full,frame.SensorTimestamp,kbStableBat,kbStableChg,frame.BatteryFull,now);
            lastKbValidFrameTick=now;
            kbKeySilentZeroed=false;
            kbMouseSilentZeroed=false;
            if (bt)
            {
                if (BtIdleTracker.HasUserActivity(frame)) kbAntiSniff.RecordUserActivity(now);
                if (frame.Full) kbEnhancedRetry.OnFullReportObserved();
                else if (kbEnhancedRetry.IsRetryDue(true, false, now) && stream.TryStartEnableMotionAsync())
                {
                    kbEnhancedRetry.RecordRetryStarted(now);
                    Interlocked.Increment(ref btEnhancedRetries);
                }
                if (evaluateBtIdleNow)
                {
                    bool kbIdleFired = btIdle.OnFrameObserved(frame, devPath, true, BtIdleDisconnectMinutes, now);
                    SyncBtIdleSnapshot(btIdle);
                    if (kbIdleFired && RequestKeyboardBtIdleDisconnect(now))
                        return;
                }
                else
                {
                    btIdle.ObserveBatchFrame(frame, devPath, true, BtIdleDisconnectMinutes, now);
                }
            }
            HandleRadialFrame(frame,now,out bool radialSuppressed,out var guarded,out _,out _);
            if(!radialSuppressed && !bt && muteTap.Update(frame,RadialMode,!IsPaused && p.KeyboardKeys[18]==0,now))
                PhysicalMicTapRequested?.Invoke();
            if(!bt && frame.Full) AudioGuard.SetPhysicalHeadphoneSafetyState(frame.HeadphonePlugged ? 1 : 0);
            if(!bt && !IsPaused && headphoneDetector.Update(frame,devGen))
                RaisePhysicalHeadphonePlugged();
            if(radialSuppressed){
                if(!wasRadialSuppressed){
                    wasRadialSuppressed=true;
                    if(!keys.Reset())throw new IOException(L.T("键盘松开失败","Failed to release keys"));
                    nextKbMouseRetry=0;
                    if(mouse.HasButtons)TryResetPendingMouse(mouse,now,ref nextKbMouseRetry);
                    stickMouse.Reset();
                    Report(null);
                }else if(mouse.HasButtons){
                    TryResetPendingMouse(mouse,now,ref nextKbMouseRetry);
                }
                count++;
                if(now-start>=1000){rate=(int)(count*1000L/(now-start));start=now;count=0;}
                if(now-ui>=32){
                    Current=new(model,L.T("键盘 · 轮盘菜单","Keyboard · Radial Menu"),frame,Rate:rate,Name:p.Title,Warning:audioWarning,Mode:OutputMode.Keyboard){DeviceGeneration=devGen,DevicePath=devPath,StabilizedBattery=kbStableBat,StabilizedCharging=kbStableChg,ChargeEta=kbEta};
                    ui=now;
                }
                return;
            }
            if(wasRadialSuppressed){
                wasRadialSuppressed=false;
                if(!keys.Reset())throw new IOException(L.T("键盘松开失败","Failed to release keys"));
                mouse.Reset();
                stickMouse.Reset();
                touchMapper.ResetTransientState(preserveFingerLock: false, suppressHeldOnResume: true);
            }
            int foreground=Native.RawForegroundPid();
            if(pid!=foreground){
                if(!keys.Reset())throw new IOException(L.T("键盘松开失败","Failed to release keys"));
                mouse.Reset();
                stickMouse.Reset();
                touchMapper.ResetTransientState(preserveFingerLock: false, suppressHeldOnResume: true);
                pid=foreground;
                matched=IsKeyboardForegroundMatched(p.Exe,pid,selfPid,Native.ImagePath);
            }
            bool danglingClear=RetryDanglingInputs(now,keys,mouse);
            bool isSelfFg=pid!=0 && pid==selfPid;
            bool capturingSelf=IsKeyboardCaptureActive;
            bool testingSelf=isSelfFg && DiagnosticsRequested;
            bool suppressSelfKb=ShouldSuppressSelfKeyboard(capturingSelf,DiagnosticsRequested,isSelfFg);
            var (allowKb,mouseAllowed)=KeyboardWatchdogEligibility(p.Exe,matched,GameBarFocused,!danglingClear,suppressSelfKb);
            bool focusReady=matched && !GameBarFocused && danglingClear;
            bool ok=keys.Submit(guarded,p,allowKb,mouseAllowed,out byte kbMouseButtons);
            if(ok && mouseAllowed){
                nextKbMouseRetry=0;
                var ptr=p.TouchMouse?touchMapper.ApplyPointerOnly(guarded,p,kbElapsed):default;
                stickMouse.Apply(guarded,p,kbElapsed,out int sdx,out int sdy,out int swy,out int swx);
                mouse.Submit(ptr.DX+sdx,ptr.DY+sdy,ptr.WheelY+swy,ptr.WheelX+swx,(byte)(ptr.MouseButtons|kbMouseButtons));
            }else if(!mouseAllowed){
                if(mouse.HasButtons)TryResetPendingMouse(mouse,now,ref nextKbMouseRetry);
                stickMouse.Reset();
                touchMapper.ResetTransientState(preserveFingerLock: false, suppressHeldOnResume: true);
            }
            if(rxQpc!=0){
                double us=(Stopwatch.GetTimestamp()-workStartQpc)*1_000_000.0/Stopwatch.Frequency;
                Telemetry.Record(frame,rxQpc,us,isBatchInterior:isBatchInterior,deviceGeneration:devGen);
            }
            Report(guarded,!focusReady,received);
            if(!ok)throw new IOException(L.T("Windows 未接受键盘输入，请检查目标程序","Windows rejected keyboard input; check the target window"));
            if (bt && !isBatchInterior)
            {
                long kaNowMs = Environment.TickCount64;
                DrainKbKeepAliveCompletions(kaNowMs);
                kbAntiSniff.UpdateTelemetryProbe(TelemetryRequested, rate > 0 && rate < BtAntiSniffPolicy.SniffWakeThresholdHz, kaNowMs);
                long kbUntilMs = kbAntiSniff.ComputeActiveUntilMs(BtAntiSniffEnabled, DiagnosticsRequested, kaNowMs);
                bool kbKaStartup = kbBtLightbarInitDone || kbClock.ElapsedMilliseconds >= 3500;
                if (kbAntiSniff.ShouldSend(BtAntiSniffEnabled, true, frame.Full, kbKaStartup, classicRumbleActive: false, kbUntilMs, rate, kaNowMs))
                {
                    int kaLen = Reports.WriteBtKeepAlive31(kbKaBuf, kbSeq);
                    var kaRes = stream.TryWriteBtKeepAliveNonBlocking(kbKaBuf, kaLen, out var kaComp);
                    long afterKaMs = Environment.TickCount64;
                    if (kaComp.HasAny)
                    {
                        kbAntiSniff.ApplyCompletions(in kaComp, afterKaMs, out int okCnt, out _);
                        if (okCnt > 0) Interlocked.Add(ref btKeepAliveSent, okCnt);
                    }
                    if (kaRes == InputStream.BtStreamWriteResult.Queued)
                    {
                        kbSeq++;
                        kbAntiSniff.RecordOutboundWrite(afterKaMs);
                    }
                    else if (kaRes == InputStream.BtStreamWriteResult.PoolFull)
                    {
                        kbAntiSniff.RecordOutboundWrite(afterKaMs);
                    }
                    else if (kaRes == InputStream.BtStreamWriteResult.FallbackSync)
                    {
                        stream.TryScheduleBtAsyncPoolRecovery();
                        kbAntiSniff.RecordKeepAliveFailure(afterKaMs);
                    }
                    else if (kaRes == InputStream.BtStreamWriteResult.Failed)
                    {
                        kbAntiSniff.RecordKeepAliveFailure(afterKaMs);
                    }
                }
            }
            if (TelemetryRequested || DiagnosticsRequested)
            {
                count++;
                if (now - start >= 1000) { rate = (int)(count * 1000L / (now - start)); start = now; count = 0; }
            }
            else if (count != 0 || rate != 0)
            {
                count = 0; rate = 0; start = now;
            }
            int uiStep = TelemetryRequested || DiagnosticsRequested ? 32 : 500;
            if (now - ui >= uiStep)
            {
                string kbNote = !focusReady
                    ? L.T("键盘 · 等待前台", "Keyboard · Waiting for focus")
                    : capturingSelf
                        ? L.T("键盘 · 录入中", "Keyboard · Capturing")
                        : testingSelf
                            ? L.T("键盘 · 测试中", "Keyboard · Testing")
                            : L.T("键盘", "Keyboard");
                Current = new(model, kbNote, guarded, Rate: rate, Name: p.Title, Warning: audioWarning, Mode: OutputMode.Keyboard) { WaitingForeground = !focusReady, DeviceGeneration = devGen, DevicePath = devPath, StabilizedBattery = kbStableBat, StabilizedCharging = kbStableChg, ChargeEta = kbEta };
                ui = now;
            }
        }
        try{
        while(!Restart && !btIdleExit && !stop.WaitOne(0)){
            if (IsTakeoverRecoveryPending) break;
            if (bt && stream.IsBtWriteTransportFaulted)
                throw new IOException(L.T("蓝牙输出句柄已失效，正在自动重连", "Bluetooth output handle stalled; reconnecting"));
            RetryDanglingInputs(Environment.TickCount64, keys, mouse);
            var rawDesired = Desired;
            Profile desired = ReferenceEquals(rawDesired, lastRawDesired) ? p : rawDesired.ForTransport(bt);
            if (desired.Mode != OutputMode.Keyboard) break;
            if (bt)
            {
                int curEpoch = Volatile.Read(ref deviceChangeEpoch);
                long nowPreempt = Environment.TickCount64;
                if (curEpoch != kbSeenDevEpoch || nowPreempt >= nextUsbPreemptCheck)
                {
                    if (curEpoch != kbSeenDevEpoch)
                    {
                        kbSeenDevEpoch = curEpoch;
                        kbPreemptBurst = 3;
                    }
                    if (Reports.HasPhysicalUsb())
                    {
                        Log.Write("键盘模式（蓝牙）· 检测到 USB 有线接入，立即切换至有线模式");
                        break;
                    }
                    nextUsbPreemptCheck = kbPreemptBurst > 0
                        ? nowPreempt + (kbPreemptBurst-- == 3 ? 350 : kbPreemptBurst == 1 ? 500 : 750)
                        : nowPreempt + 10_000;
                }
            }
            long curMicGen = Interlocked.Read(ref manualMicGen);
            if (curMicGen != seenMicGen)
            {
                seenMicGen = curMicGen;
                audio.NoteManualMicOverride();
            }
            SyncRenderBaseline(audio, ref seenBaselineGen);
            long curLedGen = Interlocked.Read(ref micLedGen);
            if (curLedGen != seenLedGen)
            {
                seenLedGen = curLedGen;
                if (!bt && Volatile.Read(ref desiredMicLed) is int ledVal and >= 0)
                {
                    try { stream.Write(Reports.MakeMicLed(bt, kbSeq++, ledVal == 1)); }
                    catch { }
                }
            }
            if (!ReferenceEquals(rawDesired, lastRawDesired))
            {
                bool keysChanged = !desired.SameMappingAs(p) || desired.Exe != p.Exe;
                if (keysChanged)
                {
                    long chTick = Environment.TickCount64;
                    bool kOk = keys.Reset();
                    bool mOk = mouse.Reset();
                    touchMapper.ResetTransientState(preserveFingerLock: false, suppressHeldOnResume: true);
                    stickMouse.Reset();
                    if (!kOk || keys.HasHeldKeys)
                    {
                        kbKeySilentZeroed = true;
                        nextKbKeyRetry = chTick + 100;
                    }
                    if (!mOk || mouse.HasButtons)
                    {
                        kbMouseSilentZeroed = true;
                        nextKbMouseRetry = chTick + 100;
                    }
                }
                if (desired.MuteMic != p.MuteMic)
                {
                    audio.ClearManualMicOverride();
                    if (!bt)
                    {
                        try { audio.Apply(-1, desired.MuteMic); audioWarning = ""; }
                        catch (Exception e) { audioWarning = L.T("音频：", "Audio: ") + e.Message; Log.Write(e.Message); }
                    }
                }
                lastRawDesired = rawDesired;
                p = desired;
                pid = -1;
            }
            if(useRawInput){
                int got=rawReceiver.DrainFrames(16,rawBatch,out bool devChanged);
                var received=ObserveInput==null?default:DateTimeOffset.UtcNow;
                if(Restart || stop.WaitOne(0) || Desired.ForTransport(bt).Mode != OutputMode.Keyboard)break;
                long tick=Environment.TickCount64;
                if(got>0){
                    lastRawRxTick=tick;
                    kbQuietSince=-1;
                    error="";
                    long kbTicks=kbClock.ElapsedTicks;
                    double totalElapsed=kbPrevTicks==0?0.004*got:Math.Clamp((kbTicks-kbPrevTicks)/(double)Stopwatch.Frequency,0.0005,0.05);
                    kbPrevTicks=kbTicks;
                    double perFrame=totalElapsed/rawBatch.Count;
                    long batchNowQpc = DiagnosticsRequested ? Stopwatch.GetTimestamp() : 0;
                    var kbBatchCal = stream.Calibration;
                    for(int i=0;i<rawBatch.Count;i++){
                        if(Restart || btIdleExit || stop.WaitOne(0) || Desired.ForTransport(bt).Mode != OutputMode.Keyboard)break;
                        var kbF = kbBatchCal.Valid ? kbBatchCal.Apply(rawBatch[i].Frame) : rawBatch[i].Frame;
                        ProcessFrame(kbF,perFrame,received,evaluateBtIdleNow:false,batchQpc:batchNowQpc,isBatchInterior:i>0);
                        if(btIdleExit)break;
                    }
                    if (bt && !btIdleExit && rawBatch.Count > 0)
                    {
                        long batchNow = Environment.TickCount64;
                        bool batchIdleFired = btIdle.CompleteBatch(devPath, true, BtIdleDisconnectMinutes, batchNow);
                        SyncBtIdleSnapshot(btIdle);
                        if (batchIdleFired)
                            RequestKeyboardBtIdleDisconnect(batchNow);
                    }
                    if(btIdleExit)break;
                }else{
                    if (bt && stream.IsBtWriteTransportFaulted)
                        throw new IOException(L.T("蓝牙输出句柄已失效，正在自动重连", "Bluetooth output handle stalled; reconnecting"));
                    if(kbQuietSince<0) kbQuietSince=tick;
                    bool kbCanObserve = !(!VirtualSense.Elevated && Native.IsForegroundElevated());
                    bool kbTickFired = btIdle.OnTick(true, bt, devPath, kbCanObserve, BtIdleDisconnectMinutes, tick);
                    SyncBtIdleSnapshot(btIdle);
                    if (kbTickFired && RequestKeyboardBtIdleDisconnect(tick)) break;
                    RetryDanglingInputs(tick, keys, mouse);
                    CheckKeyboardIdleOrFocusLoss(tick);
                    if(devChanged || tick-lastPresentCheck>=400){
                        lastPresentCheck=tick;
                        if(!Reports.IsDevicePresent(d.DevicePath))throw new IOException(L.T("连接已断开","Controller disconnected"));
                    }
                    if(tick-kbQuietSince>=(bt?1800:1500)){
                        rawReceiver.Stop();
                        useRawInput=false;
                        throw new TimeoutException(L.T("手柄输入超时","Controller input timed out"));
                    }
                    // If Raw Input is blocked (e.g., standard-user UIPI behind an elevated window), probe HidStream back.
                    if(tick-lastRawRxTick>=650){
                        rawReceiver.Stop();
                        useRawInput=false;
                        kbPrevTicks=kbClock.ElapsedTicks;
                    }
                }
                continue;
            }
            int len;
            try{len=stream.Read(raw,bt?120:80);}
            catch(TimeoutException){
                if (bt && stream.IsBtWriteTransportFaulted)
                    throw new IOException(L.T("蓝牙输出句柄已失效，正在自动重连", "Bluetooth output handle stalled; reconnecting"));
                long tick=Environment.TickCount64;
                if(kbQuietSince<0) kbQuietSince=tick;
                bool kbTimeoutFired = btIdle.OnTick(true, bt, devPath, true, BtIdleDisconnectMinutes, tick);
                SyncBtIdleSnapshot(btIdle);
                if (kbTimeoutFired && RequestKeyboardBtIdleDisconnect(tick)) break;
                RetryDanglingInputs(tick, keys, mouse);
                CheckKeyboardIdleOrFocusLoss(tick);
                if(!Reports.IsDevicePresent(d.DevicePath))throw new IOException(L.T("连接已断开","Controller disconnected"));
                if(tick-kbQuietSince>=(bt?1800:1500))throw;
                // Windows 11 GameInput / foreground HID arbitration suspends background HidStream reads when
                // DualFusion's window hides; seamlessly fail over to RIDEV_INPUTSINK Raw Input without disconnecting!
                if(rawReceiver.Start()){
                    useRawInput=true;
                    lastRawRxTick=tick;
                    lastPresentCheck=tick;
                    kbPrevTicks=kbClock.ElapsedTicks;
                    if(!loggedRawSwitch){
                        loggedRawSwitch=true;
                        Log.Write("键盘模式 · 切换至 Raw Input（后台防超时）");
                    }
                }
                continue;
            }
            var rxAt=ObserveInput==null?default:DateTimeOffset.UtcNow;
            if(len==0)throw new IOException(L.T("连接已断开","Controller disconnected"));
            if(Restart || stop.WaitOne(0) || Desired.ForTransport(bt).Mode != OutputMode.Keyboard)break;
            // Silently ignore Bluetooth 0xD4 wireless mic uplink & non-gamepad 0x31 sub-frames (byte 1 low-nibble tag != 0x01,
            // per Linux HID 0x31 tag 1=gamepad / tag 2=mic spec) without resetting held keys, while still advancing
            // silence/focus-loss checks so held keys/mouse cannot stick if gamepad frames cease.
            if(bt && (BluetoothPacer.TryExtractBtMicPacket(raw.AsSpan(0,len),out _) || Frame.IsNonGamepadBt31(raw.AsSpan(0,len)))){
                if (stream.IsBtWriteTransportFaulted)
                    throw new IOException(L.T("蓝牙输出句柄已失效，正在自动重连", "Bluetooth output handle stalled; reconnecting"));
                long nonGameTick = Environment.TickCount64;
                if(kbQuietSince<0) kbQuietSince=nonGameTick;
                RetryDanglingInputs(nonGameTick, keys, mouse);
                CheckKeyboardIdleOrFocusLoss(nonGameTick);
                if(nonGameTick - kbQuietSince >= (bt ? 2500 : 1500))
                    throw new TimeoutException(L.T("手柄输入超时","Controller input timed out"));
                continue;
            }
            if(!Frame.Parse(raw.AsSpan(0,len),out var frame)){
                if(!keys.Reset())throw new IOException(L.T("键盘松开失败","Failed to release keys"));
                mouse.Reset();
                stickMouse.Reset();
                Report(null);continue;
            }
            kbQuietSince=-1;
            var kbDirectCal = stream.Calibration;
            if (kbDirectCal.Valid) frame = kbDirectCal.Apply(frame);
            error="";
            long ticks=kbClock.ElapsedTicks;
            double elapsed=kbPrevTicks==0?0.004:(ticks-kbPrevTicks)/(double)Stopwatch.Frequency;
            kbPrevTicks=ticks;
            ProcessFrame(frame,elapsed,rxAt);
        }
        }finally{
            if (DiagnosticsRequested) Telemetry.Reset();
            keys.Reset();
            mouse.Reset();
            CaptureDanglingInputs(keys, mouse);
            Report(null);
            if (kbPlayerLed.OwnsHardware && !btIdleExit && !stream.IsBtWriteTransportFaulted && Reports.IsDevicePresent(d.DevicePath))
            {
                try
                {
                    int n = Reports.WriteTo(kbOutBuf, bt, kbSeq++, new(), 0, light: false, triggers: false, vibration: false, playerLeds: 0);
                    WriteKbSync(kbOutBuf, n);
                }
                catch { }
            }
        }
        return btIdleReq;
    }

    void Session(
        HidDevice d,
        InputStream stream,
        bool request,
        GameBarInput rawReceiver,
        BtIdleTracker btIdle,
        out BtIdleDisconnectRequest btIdleReq,
        out bool wiredSonyRelease,
        out bool wiredSonyEstablished,
        out Profile? wiredSonyFailProfile,
        out string? wiredSonyFailError,
        out List<BluetoothPacer>? unjoinedPacers,
        string initialFilterWarning="")
    {
        btIdleReq = default;
        wiredSonyRelease = false;
        wiredSonyEstablished = false;
        wiredSonyFailProfile = null;
        wiredSonyFailError = null;
        unjoinedPacers = null;
        List<BluetoothPacer>? sessionUnjoinedPacers = null;
        var model=d.ProductID==0x0df2?"DualSense Edge":"DualSense";
        int size=d.GetMaxInputReportLength();
        var raw=new byte[size];
        var sanitizedRaw=new byte[size];
        bool bt=size>64;
        if (!bt) btIdle.Reset();
        Profile? last=null;
        Profile? lastRawDesired=null;
        Profile cachedDesired=new();
        Profile ResolveDesired(){
            var rawD=Desired;
            if(!ReferenceEquals(rawD,lastRawDesired)){
                lastRawDesired=rawD;
                cachedDesired=rawD.ForTransport(bt);
            }
            return cachedDesired;
        }
        long nextUsbPreemptCheck=Environment.TickCount64+10_000;
        int seenDevEpoch=Volatile.Read(ref deviceChangeEpoch);
        var outBuf=new byte[bt?78:48];
        var kaBuf=bt?new byte[78]:Array.Empty<byte>();
        Profile effective=new();
        long checkFilter=0;
        string filterWarning=initialFilterWarning;
        ITarget? target=null;
        BluetoothPacer? btPacer=null;
        UsbAudioBridge? usbBridge=null;
        CancellationTokenSource? compositeAudioCts=null;
        Task? compositeAudioTask=null;
        var direct02Gate = new object();
        var direct02Pending = new byte[47];
        var direct02Scratch = new byte[47];
        var direct02Prepared = new byte[47];
        bool direct02Active = false;
        bool direct02HasPending = false;
        bool direct02RestoreHapticsRequested = false;
        long direct02RestoreGen = 0;
        long direct02RumbleGen = 0;
        int direct02Retries = 0;
        bool direct02RetryExhaustedLogged = false;
        bool direct02TouchedTriggers = false, direct02TouchedLight = false, direct02TouchedMotors = false;
        int direct02LastGamePlayerLeds = -1;
        bool direct02SuppressedGamePlayerLed = false;
        bool direct02PlayerLedDropped = false;
        bool usbLegacyRumbleLatched = false;
        bool btDirectRumbleLatched = false;
        bool skipResetDeviceWrites = false;
        bool resetOnlyIfActiveCleanup = false;
        int direct02LoggedFirst = 0;
        long lastDirect02Write = -100;
        void EnqueueDirect02(ReadOnlySpan<byte> body47)
        {
            if (body47.Length < 4) return;
            if (Interlocked.Exchange(ref direct02LoggedFirst, 1) == 0)
            {
                byte rTrig = body47.Length > 10 ? body47[10] : (byte)0;
                byte lTrig = body47.Length > 21 ? body47[21] : (byte)0;
                Log.Write($"{(bt ? "蓝牙" : "有线")}虚拟 DS5 收到首帧游戏 0x02 输出 (f0=0x{body47[0]:X2} f1=0x{body47[1]:X2} R={rTrig:X2} L={lTrig:X2} m={body47[2]},{body47[3]})");
            }
            bool isZeroFlagRestore = body47[0] == 0 && body47[1] == 0 && (body47.Length <= 38 || body47[38] == 0);
            bool isExplicitAudioRestore = Reports.IsAudioHapticsRestore(body47);
            bool isClassicRumble = Reports.IsClassicRumbleCommand(body47);
            lock (direct02Gate)
            {
                if (isZeroFlagRestore)
                {
                    direct02RestoreGen++;
                    if (direct02HasPending)
                    {
                        direct02Pending[0] = (byte)(direct02Pending[0] & ~0x03);
                        direct02Pending[38] = (byte)(direct02Pending[38] & ~0x0C);
                        direct02Pending[2] = 0;
                        direct02Pending[3] = 0;
                        if (direct02Pending[0] == 0 && direct02Pending[1] == 0 && direct02Pending[38] == 0)
                            direct02HasPending = false;
                    }
                    direct02RestoreHapticsRequested = true;
                    return;
                }
                if (!direct02HasPending) Array.Clear(direct02Pending);
                if ((body47[1] & 0x10) != 0 && body47.Length > 43)
                    Volatile.Write(ref direct02LastGamePlayerLeds, body47[43] & 0x1F);
                else if ((body47[1] & 0x08) != 0)
                    Volatile.Write(ref direct02LastGamePlayerLeds, -1);
                BluetoothPacer.MergeStateBody47(direct02Pending, body47);
                direct02HasPending = true;
                if (isExplicitAudioRestore)
                {
                    direct02RestoreGen++;
                    direct02RestoreHapticsRequested = false;
                }
                else if (isClassicRumble)
                {
                    direct02RumbleGen++;
                    direct02RestoreHapticsRequested = false;
                }
                direct02Retries = 0;
                direct02RetryExhaustedLogged = false;
            }
        }
        using var audio=new AudioGuard();
        using var mouse=new MouseOutput();
        using var hybridKeys=new KeyboardOutput();
        long seenMicGen = Interlocked.Read(ref manualMicGen);
        long seenBaselineGen;
        lock (renderBaselineGate) seenBaselineGen = renderBaselineGen;
        long seenLedGen = -1;
        bool pendingMicLed = Volatile.Read(ref desiredMicLed) >= 0;
        long devGen = Interlocked.Read(ref deviceGenCounter);
        Telemetry.BindDeviceGeneration(devGen);
        if (bt) stream.PrewarmBtAsyncPool();
        string devPath = Reports.NormalizeDevicePath(d.DevicePath);
        var mapper=new Mapper();
        var guide=new GuideSwitch();
        var navigation=GuideSwitch.Navigation();
        var barMapper=new Mapper();
        rawReceiver.SetTargetPath(d.DevicePath);
        bool previousBar=false,rawInput=false,rawForHidStall=false,loggedStallFallback=false,wasRadialSuppressed=false,pendingFeedback=false,zeroedOnQuiet=false,exclusiveTargetLost=false;
        long quietSince=-1,lastPresentCheck=0,lastRawRxTick=0,lastValidFrameTick=Environment.TickCount64;
        Frame? lastFrame=null;
        int? lastStableBat=null;
        bool? lastStableChg=null;
        bool lastBatFull=false;
        ChargeEtaEstimate lastChargeEta=ChargeEtaEstimate.None;
        var playerLedCtrl=new PlayerLedBatteryController();
        bool playerLedTouched=false;
        bool btPlayerLedOverrideActive=false;
        int seenPlayerLedDropGen=0;
        BtEnhancedReportRetry btEnhancedRetry=default;
        BtAntiSniffPolicy btAntiSniff=default;
        // Unified non-pacer sync write helper: drains & attributes prior async keepalive completions
        // in finally BEFORE applying the newer sync write outcome (AGENTS.md §4.2).
        void WriteSessionSync(byte[] data, int count)
        {
            InputStream.BtStreamCompletionBatch drained = default;
            try
            {
                stream.Write(data, count, out drained);
            }
            finally
            {
                if (bt && drained.HasAny)
                {
                    long drainedMs = Environment.TickCount64;
                    btAntiSniff.ApplyCompletions(in drained, drainedMs, out int okCnt, out _);
                    if (okCnt > 0) Interlocked.Add(ref btKeepAliveSent, okCnt);
                }
            }
            if (bt) btAntiSniff.RecordOutboundWrite(Environment.TickCount64);
        }
        int seq=0,motors=0,rate=0,count=0,calN=0,invalid=0;
        double pitch=0,yaw=0;
        var clock=Stopwatch.StartNew();
        long start=0,ui=-100,feedback=-100,calEnd=0,prev=0;
        string warning="";
        string optionalAdvisory="";
        btAudioWarning="";
        string EffectiveWarning()=>FooterNoticeEvaluator.ResolveEffectiveWarning(warning,filterWarning,btAudioWarning,optionalAdvisory);
        bool lit=false,resist=false,feedbackError=false,loadTestActive=false,impulseTestActive=false;
        bool btLightbarInitDone=!bt;
        long btLightbarInitNextRetryMs=0;
        bool pendingImpulse=false,hwImpulseActive=false;
        int lastImpL=0,lastImpR=0;
        long lastImpulseTestRev=0;
        long currentXboxGen=0;
        long lastFailedRestoreMs=0;
        long lastHybridKeyFailLog=0;
        long nextVirtualKeyRetry=0;
        long nextVirtualMouseRetry=0;
        bool pendingVirtualShortcutSuppress = HasDanglingInputs || ConsumePendingRecoverySuppress();
        static bool IsXboxTarget(ITarget? t) => t is Xbox or XboxOneGip;
        void SyncActiveImpulseTarget(bool forceNewXboxGen = false)
        {
            activeImpulseTarget = target as IImpulseTarget;
            if (IsXboxTarget(target))
            {
                if (forceNewXboxGen || currentXboxGen == 0)
                {
                    currentXboxGen = Interlocked.Increment(ref nextXboxSessionGen);
                    Interlocked.Exchange(ref activeXboxSessionGen, currentXboxGen);
                    pendingImpulseTest = null;
                    impulseTestActive = false;
                    lastImpulseTestRev = 0;
                }
            }
            else
            {
                currentXboxGen = 0;
                Interlocked.Exchange(ref activeXboxSessionGen, 0);
                pendingImpulseTest = null;
                impulseTestActive = false;
                lastImpulseTestRev = 0;
            }
        }
        ITarget CreateXboxTarget(Profile prof)
        {
            if (!gipFailedPersistent && XboxOneGip.CanUse(prof))
            {
                try
                {
                    var gip = new XboxOneGip();
                    Log.Write("已启用原生 Xbox One GIP 模式（支持扳机震动）");
                    return gip;
                }
                catch (Exception ex)
                {
                    gipFailedPersistent = true;
                    Log.Write("Xbox One GIP 启动失败，自动回退 Xbox 360：" + ex.Message);
                    if (!VirtualSense.IsVigemAvailable())
                        throw new IOException(L.T(
                            "Xbox One GIP 启动失败且未安装 ViGEmBus 驱动，请在「设置 → 驱动」安装 ViGEmBus 或在「手感」关闭实验性 GIP。",
                            "Xbox One GIP failed to start and ViGEmBus is not installed. Install ViGEmBus in Settings → Drivers or disable experimental GIP in Feel."));
                }
            }
            return new Xbox();
        }
        bool SubmitTargetSafe(Output o, ReadOnlySpan<byte> submitRaw = default, bool touch = false)
        {
            if (target == null) return false;
            try
            {
                target.Submit(o, submitRaw, touch);
                return true;
            }
            catch (Exception ex) when (target is XboxOneGip)
            {
                gipFailedPersistent = true;
                Log.Write("Xbox One GIP 运行时异常，自动回退 Xbox 360：" + ex.Message);
                try { target.Dispose(); } catch { }
                target = null;
                SyncActiveImpulseTarget();
                if (hwImpulseActive || lastImpL > 0 || lastImpR > 0)
                {
                    lastImpL = 0; lastImpR = 0; pendingImpulse = true;
                }
                if (!VirtualSense.IsVigemAvailable())
                {
                    warning = L.T(
                        "Xbox One GIP 运行异常且未安装 ViGEmBus，无法自动回退 Xbox 360。请安装 ViGEmBus 或关闭实验性 GIP。",
                        "Xbox One GIP failed and ViGEmBus is missing for Xbox 360 fallback. Install ViGEmBus or disable experimental GIP.");
                    ReleaseOutputsOnTargetLoss();
                    return false;
                }
                try
                {
                    target = new Xbox();
                    SyncActiveImpulseTarget(forceNewXboxGen: true);
                    target.Submit(o, submitRaw, touch);
                    return true;
                }
                catch (Exception fbEx)
                {
                    try { target?.Dispose(); } catch { }
                    target = null;
                    SyncActiveImpulseTarget();
                    warning = L.T("Xbox One GIP 回退 Xbox 360 失败：", "Xbox One GIP fallback to Xbox 360 failed: ") + fbEx.Message;
                    ReleaseOutputsOnTargetLoss();
                    return false;
                }
            }
        }
        void ReleaseOutputsOnTargetLoss()
        {
            filter.Release(cycleOnRelease: false);
            long lossTick = Environment.TickCount64;
            nextVirtualKeyRetry = 0;
            nextVirtualMouseRetry = 0;
            pendingVirtualShortcutSuppress = true;
            if (mouse.HasButtons) TryResetPendingMouse(mouse, lossTick, ref nextVirtualMouseRetry);
            if (hybridKeys.HasHeldKeys) TryResetPendingKey(hybridKeys, lossTick, ref nextVirtualKeyRetry);
            else hybridKeys.Reset();
            mapper.ResetTransientState(preserveFingerLock: true, suppressHeldOnResume: true);
            lastImpL = 0;
            lastImpR = 0;
            pendingImpulseTest = null;
            Interlocked.Exchange(ref TriggerLoadTestUntil, 0);
            if (motors != 0 || hwImpulseActive || impulseTestActive || loadTestActive)
            {
                bool clearTrigNow = hwImpulseActive || impulseTestActive || loadTestActive;
                if (Write(effective, 0, false, clearTrigNow, motors != 0))
                {
                    hwImpulseActive = false;
                    impulseTestActive = false;
                    loadTestActive = false;
                    lastImpulseTestRev = 0;
                    pendingImpulse = false;
                }
                else
                {
                    pendingImpulse = clearTrigNow;
                }
            }
            if (stream.Locked)
            {
                failedExclusive = lastRawDesired;
                exclusiveTargetLost = true;
            }
            ui = -100;
        }
        void CheckVirtualSilenceZeroing(long tickNow)
        {
            if (!zeroedOnQuiet && tickNow - lastValidFrameTick >= (bt ? 220 : 120))
            {
                SubmitTargetSafe(default);
                nextVirtualKeyRetry = 0;
                nextVirtualMouseRetry = 0;
                pendingVirtualShortcutSuppress = true;
                if (hybridKeys.HasHeldKeys) TryResetPendingKey(hybridKeys, tickNow, ref nextVirtualKeyRetry);
                else hybridKeys.Reset();
                if (mouse.HasButtons) TryResetPendingMouse(mouse, tickNow, ref nextVirtualMouseRetry);
                mapper.ResetTransientState(preserveFingerLock: true, suppressHeldOnResume: true);
                zeroedOnQuiet = true;
            }
            else if (zeroedOnQuiet)
            {
                if (hybridKeys.HasHeldKeys) TryResetPendingKey(hybridKeys, tickNow, ref nextVirtualKeyRetry);
                if (mouse.HasButtons) TryResetPendingMouse(mouse, tickNow, ref nextVirtualMouseRetry);
            }
            else if (IsSelfKeyboardSuppressed())
            {
                mapper.ArmKeyboardShortcutSuppressionOnResume();
                if (hybridKeys.HasHeldKeys) TryResetPendingKey(hybridKeys, tickNow, ref nextVirtualKeyRetry, preserveMouseArm: true);
                else hybridKeys.DisarmKeysOnly();
            }
        }
        void FlushDirect02(long nowMs, Profile fbProfile, bool wantLoadTest, bool isTestPulse)
        {
            if(!direct02Active || (feedbackError && nowMs-lastDirect02Write<=1000) || nowMs-lastDirect02Write<(bt?14:4)) return;
            bool got02=false;
            bool wantExplicitRestore=false;
            long drainedDirect02RestoreGen;
            long drainedDirect02RumbleGen;
            bool needExplicitRestoreNow = !isTestPulse && motors == 0 && (bt
                ? (btDirectRumbleLatched || direct02TouchedMotors)
                : (usbLegacyRumbleLatched || direct02TouchedMotors));
            lock(direct02Gate){
                drainedDirect02RestoreGen=direct02RestoreGen;
                drainedDirect02RumbleGen=direct02RumbleGen;
                // Prioritize an explicit zero-flag audio-haptics restore ahead of continuous trigger/LED-only packets
                // so steady trigger/LED updates can never starve the restore; pending triggers/LEDs flush next tick.
                if(direct02RestoreHapticsRequested && !isTestPulse && motors==0){
                    direct02RestoreHapticsRequested=false;
                    if(needExplicitRestoreNow) wantExplicitRestore=true;
                }
                if(!wantExplicitRestore && direct02HasPending){
                    Buffer.BlockCopy(direct02Pending,0,direct02Scratch,0,47);
                    direct02HasPending=false;
                    got02=true;
                }
            }
            bool usbVoiceCoil = !bt && usbBridge?.IsHapticsActive == true;
            if(got02){
                bool overrideTrig=fbProfile.HasResistance || fbProfile.Adaptive!=null || wantLoadTest;
                bool overrideLed=fbProfile.Light!=0;
                bool overridePlayerLed=fbProfile.PlayerLedBattery || playerLedCtrl.OwnsHardware || direct02SuppressedGamePlayerLed;
                if (overridePlayerLed)
                {
                    if ((direct02Scratch[1] & 0x10) != 0) direct02SuppressedGamePlayerLed = true;
                    else if ((direct02Scratch[1] & 0x08) != 0) direct02SuppressedGamePlayerLed = false;
                }
                bool keepMicLed=Volatile.Read(ref desiredMicLed)>=0;
                bool hadGameRumble = Reports.IsClassicRumbleCommand(direct02Scratch);
                Span<byte> deferredPlayer47 = stackalloc byte[47];
                bool preparedOk = PrepareDirect02PacketForSend(
                    direct02Prepared, deferredPlayer47, direct02Scratch, fbProfile.Rumble,
                    overrideTriggers: overrideTrig, overrideLight: overrideLed,
                    suppressGameRumble: isTestPulse, suppressGameMicLed: keepMicLed,
                    voiceCoilActive: usbVoiceCoil, allowMotorStop: direct02TouchedMotors,
                    overridePlayerLeds: overridePlayerLed,
                    out bool hasDeferredPlayerLed);
                if(preparedOk){
                    bool sentRumbleFlag = Reports.IsClassicRumbleCommand(direct02Prepared);
                    bool sentAudioRestore = Reports.IsAudioHapticsRestore(direct02Prepared);
                    bool sendingNonZeroMotors = sentRumbleFlag && (direct02Prepared[2]!=0 || direct02Prepared[3]!=0);
                    // Conservatively latch motor-active BEFORE submitting a non-zero physical write so a late-completing
                    // timed-out exclusive write can never have its subsequent (0,0) stop stripped or skipped on Reset.
                    if(sendingNonZeroMotors){
                        direct02TouchedMotors=true;
                        if(!bt)usbLegacyRumbleLatched=true;
                        else btDirectRumbleLatched=true;
                    }
                    try{
                        int pktLen=bt?Reports.WriteBtState31(outBuf,seq++,direct02Prepared):Reports.WriteUsbState02(outBuf,direct02Prepared);
                        WriteSessionSync(outBuf,pktLen);
                        lastDirect02Write=nowMs;
                        feedbackError=false;
                        lock(direct02Gate){
                            direct02Retries=0;
                            direct02RetryExhaustedLogged=false;
                            if(hasDeferredPlayerLed)
                                BluetoothPacer.RequeueFailedState47(direct02Pending, ref direct02HasPending, deferredPlayer47);
                        }
                        if((direct02Prepared[0]&0x0C)!=0)direct02TouchedTriggers=true;
                        if((direct02Prepared[1]&0x1C)!=0)direct02TouchedLight=true;
                        if(sentAudioRestore){
                            direct02TouchedMotors=false;
                            usbLegacyRumbleLatched=false;
                            btDirectRumbleLatched=false;
                        }else if(sentRumbleFlag){
                            if(!sendingNonZeroMotors){
                                direct02TouchedMotors=false;
                                if(!bt)usbLegacyRumbleLatched=true;
                                else btDirectRumbleLatched=true;
                                if(!bt && usbVoiceCoil && !isTestPulse){
                                    try{
                                        stream.Write(Reports.MakeUsbRestoreAudioHaptics());
                                        usbLegacyRumbleLatched=false;
                                    }catch{}
                                }
                            }
                        }else if(!bt && usbVoiceCoil && usbLegacyRumbleLatched && !direct02TouchedMotors && !isTestPulse){
                            try{
                                stream.Write(Reports.MakeUsbRestoreAudioHaptics());
                                usbLegacyRumbleLatched=false;
                            }catch{}
                        }
                    }catch(WriteBusyException){
                        // Prior exclusive write still completing: preserve pending stop/state WITHOUT consuming retry budget,
                        // stripping stale classic/enhanced rumble if a newer restore arrived while in flight.
                        lastDirect02Write=nowMs;
                        lock(direct02Gate){
                            if(direct02RestoreGen!=drainedDirect02RestoreGen && Reports.IsClassicRumbleCommand(direct02Scratch)){
                                direct02Scratch[0]=(byte)(direct02Scratch[0]&~0x03);
                                direct02Scratch[38]=(byte)(direct02Scratch[38]&~0x0C);
                                direct02Scratch[2]=0;
                                direct02Scratch[3]=0;
                            }
                            if(direct02Scratch[0]!=0 || direct02Scratch[1]!=0 || direct02Scratch[38]!=0)
                                BluetoothPacer.RequeueFailedState47(direct02Pending,ref direct02HasPending,direct02Scratch);
                        }
                    }catch(Exception e){
                        if(!feedbackError)Log.Write(e.Message);
                        feedbackError=true;
                        lastDirect02Write=nowMs;
                        warning=L.T("手柄反馈写入失败：","Controller feedback write failed: ")+e.Message;
                        // Preserve failed stop/state packet underneath any newer incoming 0x02 so transient write errors never leave motors stuck.
                        bool logExhaust = false;
                        lock(direct02Gate){
                            if(direct02RestoreGen!=drainedDirect02RestoreGen && Reports.IsClassicRumbleCommand(direct02Scratch)){
                                direct02Scratch[0]=(byte)(direct02Scratch[0]&~0x03);
                                direct02Scratch[38]=(byte)(direct02Scratch[38]&~0x0C);
                                direct02Scratch[2]=0;
                                direct02Scratch[3]=0;
                            }
                            if(direct02Scratch[0]!=0 || direct02Scratch[1]!=0 || direct02Scratch[38]!=0){
                                if(direct02Retries<5){
                                    direct02Retries++;
                                    BluetoothPacer.RequeueFailedState47(direct02Pending,ref direct02HasPending,direct02Scratch);
                                }else{
                                    if((direct02Scratch[1]&0x10)!=0) direct02PlayerLedDropped=true;
                                    if(!direct02RetryExhaustedLogged){
                                        direct02RetryExhaustedLogged=true;
                                        logExhaust=true;
                                    }
                                }
                            }
                        }
                        if(logExhaust)Log.Write("有线 0x02 反馈连续写入失败已达重试上限（新指令到来时将自动重置重试）");
                    }
                }else if(!bt && usbVoiceCoil && usbLegacyRumbleLatched && hadGameRumble && !direct02TouchedMotors && !isTestPulse){
                    // Game sent a zero-motor rumble stop packet while 4ch PCM haptics are active;
                    // filtering stripped all flags, so explicitly restore USB audio-haptics mode!
                    try{
                        stream.Write(Reports.MakeUsbRestoreAudioHaptics());
                        usbLegacyRumbleLatched=false;
                        direct02TouchedMotors=false;
                        lastDirect02Write=nowMs;
                    }catch{}
                }
            }else if(!isTestPulse && motors==0){
                if(!bt && ((wantExplicitRestore && (usbLegacyRumbleLatched || direct02TouchedMotors)) || (usbVoiceCoil && usbLegacyRumbleLatched && !direct02TouchedMotors))){
                    try{
                        stream.Write(Reports.MakeUsbRestoreAudioHaptics());
                        usbLegacyRumbleLatched=false;
                        direct02TouchedMotors=false;
                        lastDirect02Write=nowMs;
                    }catch{
                        lastDirect02Write=nowMs;
                        if(wantExplicitRestore) lock(direct02Gate){ if(direct02RumbleGen==drainedDirect02RumbleGen) direct02RestoreHapticsRequested=true; }
                    }
                }else if(bt && wantExplicitRestore && (btDirectRumbleLatched || direct02TouchedMotors)){
                    try{
                        Span<byte> restore47=stackalloc byte[47];
                        restore47.Clear();
                        restore47[0]=0x01; // COMPATIBLE_VIBRATION (0x01) with HAPTICS_SELECT (0x02) clear -> explicit HD audio-haptics restore
                        restore47[1]=0x40; // motor_power_reduction = 0 (full audio-haptics power), classic/enhanced rumble bits clear
                        int pktLen=Reports.WriteBtState31(outBuf,seq++,restore47);
                        WriteSessionSync(outBuf,pktLen);
                        btDirectRumbleLatched=false;
                        direct02TouchedMotors=false;
                        lastDirect02Write=nowMs;
                    }catch{
                        lastDirect02Write=nowMs;
                        lock(direct02Gate){ if(direct02RumbleGen==drainedDirect02RumbleGen) direct02RestoreHapticsRequested=true; }
                    }
                }
            }
        }
        void ServiceExpiredPhysicalEffects(long wallNow)
        {
            if (btPacer != null || direct02Active)
            {
                bool isPulseNow = wallNow < Interlocked.Read(ref PulseUntil);
                // Even during HID input silence, ensure expired UI test pulses AND pending native USB 0x02 stops flush!
                if (motors != 0 && !isPulseNow)
                {
                    if (lastFailedRestoreMs == 0 || wallNow - lastFailedRestoreMs >= 100)
                    {
                        bool ok = Write(effective, 0, false, false, true);
                        lastFailedRestoreMs = ok ? 0 : wallNow;
                    }
                }
                if (direct02Active)
                {
                    bool wantLoadNow = wallNow < Interlocked.Read(ref TriggerLoadTestUntil);
                    var fbProf = wantLoadNow ? effective with { Adaptive = Reports.LoadTestTriggers } : effective;
                    FlushDirect02(clock.ElapsedMilliseconds, fbProf, wantLoadNow, isPulseNow);
                }
                return;
            }
            if (target == null)
            {
                if (!(hwImpulseActive || impulseTestActive || loadTestActive || pendingImpulse)) return;
                if (lastFailedRestoreMs != 0 && wallNow - lastFailedRestoreMs < 100) return;
                lastImpL = 0;
                lastImpR = 0;
                bool ok = TryClearExpiredPhysicalImpulse(
                    loadTestActive,
                    impulseTestActive,
                    hwImpulseActive,
                    pendingImpulse,
                    () => Write(effective, 0, false, true, motors != 0),
                    ref loadTestActive,
                    ref impulseTestActive,
                    ref lastImpulseTestRev,
                    ref hwImpulseActive,
                    ref pendingImpulse);
                lastFailedRestoreMs = ok ? 0 : wallNow;
                return;
            }
            bool wantLoad = wallNow < Interlocked.Read(ref TriggerLoadTestUntil);
            // Per P2-7: during HID input silence (including during trigger load test), service Xbox One GIP main-motor
            // expiration or single-channel / duty-cycle changes whenever liveGipMotors diverges from active motors.
            bool isPulseActive = wallNow < Interlocked.Read(ref PulseUntil);
            int liveGipMotors = target is IImpulseTarget ? (effective.Rumble == 0 ? 0 : target.Motors) : motors;
            bool changedMainRumble = !isPulseActive && target is IImpulseTarget && liveGipMotors != motors;
            if (wantLoad)
            {
                if (changedMainRumble && (lastFailedRestoreMs == 0 || wallNow - lastFailedRestoreMs >= 100))
                {
                    bool okMain = Write(effective, liveGipMotors, false, false, true);
                    lastFailedRestoreMs = okMain ? 0 : wallNow;
                }
                return;
            }
            var req = pendingImpulseTest;
            var (wantTest, _, _) = EvaluateImpulseRequest(req, effective.Xbox, false, currentXboxGen, wallNow, impulseTestActive, lastImpulseTestRev);
            if (req != null && (req.OwnerGeneration != currentXboxGen || wallNow >= req.UntilMs || !effective.Xbox))
                Interlocked.CompareExchange(ref pendingImpulseTest, null, req);

            bool expiredLoad = loadTestActive;
            bool expiredTest = impulseTestActive && !wantTest;
            bool expiredGip = false;
            if (!wantTest && target is IImpulseTarget impT && (hwImpulseActive || lastImpL > 0 || lastImpR > 0))
            {
                var (il, ir) = impT.GetImpulseTriggers(wallNow);
                if (il <= 2 && ir <= 2) expiredGip = true;
            }
            bool needZero = expiredLoad || expiredTest || expiredGip || (pendingImpulse && !wantTest && lastImpL == 0 && lastImpR == 0);
            if (!needZero && !changedMainRumble) return;
            if (lastFailedRestoreMs != 0 && wallNow - lastFailedRestoreMs < 100) return;
            if (expiredTest || expiredGip)
            {
                lastImpL = 0;
                lastImpR = 0;
            }
            if (needZero)
            {
                int targetMotors = changedMainRumble ? liveGipMotors : motors;
                bool cleared = TryClearExpiredPhysicalImpulse(
                    expiredLoad,
                    expiredTest,
                    expiredGip,
                    pendingImpulse && !wantTest && lastImpL == 0 && lastImpR == 0,
                    () => Write(effective, targetMotors, false, true, changedMainRumble),
                    ref loadTestActive,
                    ref impulseTestActive,
                    ref lastImpulseTestRev,
                    ref hwImpulseActive,
                    ref pendingImpulse);
                lastFailedRestoreMs = cleared ? 0 : wallNow;
            }
            else if (changedMainRumble)
            {
                bool okMain = Write(effective, liveGipMotors, false, false, true);
                lastFailedRestoreMs = okMain ? 0 : wallNow;
            }
        }
        bool Write(Profile p,int next,bool led,bool triggers,bool vib,bool micLed=false,bool micMuted=false,int playerLeds=-1)
        {
            try{
                int n=Reports.WriteTo(outBuf,bt,seq++,p,next,led,triggers,vib,micLed,micMuted,
                    useVibrationV2: stream.UseVibrationV2,
                    legacyHalfAmplitude: stream.UseLegacyHalfRumble,
                    playerLeds: playerLeds);
                if(btPacer!=null)btPacer.EnqueueCustomState31(outBuf.AsSpan(0,n));
                else WriteSessionSync(outBuf,n);
                if(vib){
                    motors=next;
                    if(!bt)usbLegacyRumbleLatched=true;
                    else btDirectRumbleLatched=next!=0 || direct02Active;
                }
                if(led)lit=p.Light!=0;
                if(triggers)resist=p.HasResistance;
                feedbackError=false;
                return true;
            }catch(Exception e){
                if(!feedbackError)Log.Write(e.Message);
                feedbackError=true;
                warning=L.T("手柄反馈写入失败：","Controller feedback write failed: ")+e.Message;
                return false;
            }
        }
        void Reset()
        {
            btAudioWarning = "";
            optionalAdvisory = "";
            direct02Active = false;
            lastImpL = 0;
            lastImpR = 0;
            bool clearTrig = resist || hwImpulseActive || impulseTestActive || loadTestActive || pendingImpulse || direct02TouchedTriggers;
            pendingImpulse = false;
            hwImpulseActive = false;
            impulseTestActive = false;
            loadTestActive = false;
            lastImpulseTestRev = 0;
            lastFailedRestoreMs = 0;
            pendingImpulseTest = null;
            currentXboxGen = 0;
            Interlocked.Exchange(ref activeXboxSessionGen, 0);
            lock (direct02Gate) { direct02HasPending = false; direct02RestoreHapticsRequested = false; Array.Clear(direct02Pending); }
            Interlocked.Increment(ref compositeSessionGen);
            if(compositeAudioCts!=null){
                var ctsToCancel=compositeAudioCts;
                var taskToWait=compositeAudioTask;
                compositeAudioCts=null;
                compositeAudioTask=null;
                try{ctsToCancel.Cancel();}catch{}
                SignalCompositeAudioWake();
                if(taskToWait!=null){
                    try{taskToWait.Wait(400);}catch{}
                }
                // Defer CTS disposal until worker exits so WaitHandle is never disposed while in use.
                if(taskToWait==null || taskToWait.IsCompleted){
                    try{ctsToCancel.Dispose();}catch{}
                }else{
                    _ = taskToWait.ContinueWith(_ => { try { ctsToCancel.Dispose(); } catch { } }, TaskScheduler.Default);
                }
            }
            if(target is VirtualSense vsOut){
                if(btPacer!=null)try{vsOut.FullOutputReceived-=btPacer.EnqueueStatePassthrough;}catch{}
                try{vsOut.FullOutputReceived-=EnqueueDirect02;}catch{}
            }
            if(usbBridge!=null){
                activeUsbBridge=false;
                try{usbBridge.Dispose();}catch(Exception e){Log.Write(e.Message);}
                usbBridge=null;
            }
            bool pacerTimedOut = false;
            bool btHadClassicRumble = false;
            bool btHadTouchedTriggers = false;
            bool btHadTouchedLight = false;
            if(btPacer!=null){
                activeBtPacer=null;
                try{btPacer.Dispose();}catch(Exception e){Log.Write(e.Message);}
                Interlocked.Add(ref btKeepAliveSent, btPacer.PacketsKeepAliveSent);
                pacerTimedOut = btPacer.DisposeJoinTimedOut;
                if(pacerTimedOut) (sessionUnjoinedPacers ??= new()).Add(btPacer);
                btHadClassicRumble = btPacer.HasActiveClassicRumble;
                btHadTouchedTriggers = btPacer.HasTouchedTriggers;
                btHadTouchedLight = btPacer.HasTouchedLight;
                btPacer=null;
            }
            bool clearLed = lit || direct02TouchedLight || btHadTouchedLight;
            int resetPlayerLeds = ResolveResetPlayerLeds(playerLedCtrl.OwnsHardware, playerLedTouched, direct02TouchedLight, btHadTouchedLight);
            bool clearPlayerLed = resetPlayerLeds >= 0;
            bool clearTrigNow = clearTrig || btHadTouchedTriggers;
            bool clearVib = motors!=0 || direct02TouchedMotors || btHadClassicRumble;
            bool needAnyCleanup = clearLed || clearPlayerLed || clearTrigNow || clearVib || (!bt && usbLegacyRumbleLatched);
            bool deviceStillPresent = !skipResetDeviceWrites && !pacerTimedOut && (!resetOnlyIfActiveCleanup || needAnyCleanup) && Reports.IsDevicePresent(d.DevicePath);
            if(deviceStillPresent){
                if(clearLed || clearPlayerLed || clearTrigNow || clearVib){
                    if(!Write(new(),0,clearLed,clearTrigNow,clearVib,playerLeds:resetPlayerLeds)){
                        Thread.Sleep(50);
                        Write(new(),0,clearLed,clearTrigNow,clearVib,playerLeds:resetPlayerLeds);
                    }
                }
                if(!bt && usbLegacyRumbleLatched){
                    try{
                        stream.Write(Reports.MakeUsbRestoreAudioHaptics());
                        usbLegacyRumbleLatched=false;
                    }catch{}
                }
            }else{
                usbLegacyRumbleLatched=false;
            }
            btDirectRumbleLatched=false;
            direct02TouchedLight = direct02TouchedTriggers = direct02TouchedMotors = false;
            direct02SuppressedGamePlayerLed = false;
            direct02PlayerLedDropped = false;
            lock (direct02Gate) { Volatile.Write(ref direct02LastGamePlayerLeds, -1); }
            playerLedTouched = false;
            btPlayerLedOverrideActive = false;
            seenPlayerLedDropGen = 0;
            playerLedCtrl.Reset();
            if(target!=null){
                try{target.Dispose();}catch(Exception e){Log.Write(e.Message);}
                target=null;
                SyncActiveImpulseTarget();
            }
        }
        int sessionPreemptBurst = 0;
        var overlayFrames = new List<Frame>(16);
        try{
            while(!Restart && !stop.WaitOne(0)){
                if (exclusiveTargetLost) return;
                if (stream.IsBtWriteTransportFaulted)
                {
                    skipResetDeviceWrites = true;
                    throw new IOException(L.T("蓝牙输出句柄已失效，正在自动重连", "Bluetooth output handle stalled; reconnecting"));
                }
                if (HasDanglingInputs && !RetryDanglingInputs(Environment.TickCount64, hybridKeys, mouse))
                    pendingVirtualShortcutSuppress = true;
                // A foreground change can interrupt a pending HID read before the UI
                // receives IsInputRedirectedChanged. Keep the virtual slot across it.
                var loopDesired=ResolveDesired();
                if(!loopDesired.Virtual)break;
                if(IsTakeoverRecoveryPending && !loopDesired.Managed)break;
                if(bt){
                    int curEpoch=Volatile.Read(ref deviceChangeEpoch);
                    long nowPreempt=Environment.TickCount64;
                    if(curEpoch!=seenDevEpoch || nowPreempt>=nextUsbPreemptCheck){
                        if(curEpoch!=seenDevEpoch){
                            seenDevEpoch=curEpoch;
                            sessionPreemptBurst=3;
                        }
                        if(Reports.HasPhysicalUsb()){
                            Log.Write("蓝牙虚拟模式 · 检测到 USB 有线接入，立即切换至有线模式");
                            skipResetDeviceWrites=true;
                            break;
                        }
                        nextUsbPreemptCheck=sessionPreemptBurst>0
                            ? nowPreempt+(sessionPreemptBurst--==3?350:sessionPreemptBurst==1?500:750)
                            : nowPreempt+10_000;
                    }
                }
                // If user turns HidHide ON mid-session (rising edge from !last.Managed) while not yet cloaked,
                // restart session cleanly so Run() engages HidHide and cycles the HID node; never loop when target init failed.
                if(loopDesired.Managed && !filter.Active && last!=null && !last.Managed && string.IsNullOrEmpty(filterWarning))break;
                bool xbox=IsXboxTarget(target) || loopDesired.Xbox;
                if(rawInput && !rawForHidStall && (!xbox || !GameBarFocused)){
                    rawReceiver.Stop();
                    rawInput=false;
                    Log.Write("Game Bar · 恢复 HID 输入");
                }
                int len=0;
                bool fromOverlay=rawInput;
                overlayFrames.Clear();
                if(fromOverlay){
                    len=rawReceiver.Read(raw, overlayFrames);
                    if(len>0)lastRawRxTick=Environment.TickCount64;
                }
                if(len==0){
                    if(fromOverlay){
                        long tickRaw=Environment.TickCount64;
                        bool overlayCanObserve = !(!VirtualSense.Elevated && Native.IsForegroundElevated());
                        bool overlayIdleFired = btIdle.OnTick(true, bt, devPath, overlayCanObserve, BtIdleDisconnectMinutes, tickRaw);
                        SyncBtIdleSnapshot(btIdle);
                        if (overlayIdleFired)
                        {
                            if (TryBeginBtIdleDisconnectOp())
                            {
                                try
                                {
                                    int idleMins = BtIdleDisconnectMinutes;
                                    BluetoothDisconnect.TryResolveBluetoothAddress(d.DevicePath, stream.TryGetFeature09, out ulong mac, out string src);
                                    btIdleReq = new BtIdleDisconnectRequest(true, mac, src, idleMins, model, d.DevicePath, OpGateHeld: true);
                                }
                                catch
                                {
                                    EndBtIdleDisconnectOp();
                                    throw;
                                }
                                break;
                            }
                            btIdle.DeferTriggerOnContention(BtIdleDisconnectMinutes, tickRaw);
                            SyncBtIdleSnapshot(btIdle);
                        }
                        CheckVirtualSilenceZeroing(tickRaw);
                        if (exclusiveTargetLost) return;
                        ServiceExpiredPhysicalEffects(tickRaw);
                        if(!rawForHidStall && !GameBarFocused)continue;
                        if(tickRaw-lastPresentCheck>=400){
                            lastPresentCheck=tickRaw;
                            if(!Reports.IsDevicePresent(d.DevicePath)){skipResetDeviceWrites=true;throw new IOException(L.T("连接已断开","Controller disconnected"));}
                        }
                        if(rawForHidStall && !GameBarFocused && quietSince>=0 && tickRaw-quietSince>=(bt?1800:1500)){
                            rawReceiver.Stop();
                            rawInput=false;
                            rawForHidStall=false;
                            // Evaluate cleanup eligibility inside Reset() AFTER unsubscribing and joining btPacer.
                            resetOnlyIfActiveCleanup=true;
                            throw new TimeoutException(L.T("手柄输入超时","Controller input timed out"));
                        }
                        if(rawForHidStall && !GameBarFocused && tickRaw-lastRawRxTick>=650){
                            rawReceiver.Stop();
                            rawInput=false;
                            rawForHidStall=false;
                            continue;
                        }
                        if(clock.ElapsedMilliseconds-ui>=120 && target!=null){
                            ui=clock.ElapsedMilliseconds;
                            string idleNote=GameBarFocused?effective.ModeName+" · Game Bar":effective.ModeName+L.T(" · 已连接"," · Connected");
                            Current=new(model,idleNote,lastFrame,default,rate,effective.Xbox,effective.Title,EffectiveWarning(),effective.Mode,filter.Active,false){OverlayInput=GameBarFocused,ProbedConnected=true,ProbedBluetooth=bt,DeviceGeneration=devGen,DevicePath=devPath,FilterWarning=filterWarning,XboxOneGipActive=target is XboxOneGip,XboxOneGipFallback=effective.Xbox && effective.XboxImpulseTriggers && gipFailedPersistent && target is Xbox,ActiveImpulseStrength=effective.ImpulseStrength,ActiveHasCustomResistance=effective.HasResistance,ActiveProfileKey=effective.RuntimeKey,StabilizedBattery=lastStableBat,StabilizedCharging=lastStableChg,ChargeEta=lastChargeEta};
                        }
                        continue;
                    }
                    try{len=stream.Read(raw,xbox?(bt?96:48):(bt?140:96));}
                    catch(TimeoutException){
                        long tick=Environment.TickCount64;
                        bool timeoutIdleFired = btIdle.OnTick(true, bt, devPath, true, BtIdleDisconnectMinutes, tick);
                        SyncBtIdleSnapshot(btIdle);
                        if (timeoutIdleFired)
                        {
                            if (TryBeginBtIdleDisconnectOp())
                            {
                                try
                                {
                                    int idleMins = BtIdleDisconnectMinutes;
                                    BluetoothDisconnect.TryResolveBluetoothAddress(d.DevicePath, stream.TryGetFeature09, out ulong mac, out string src);
                                    btIdleReq = new BtIdleDisconnectRequest(true, mac, src, idleMins, model, d.DevicePath, OpGateHeld: true);
                                }
                                catch
                                {
                                    EndBtIdleDisconnectOp();
                                    throw;
                                }
                                break;
                            }
                            btIdle.DeferTriggerOnContention(BtIdleDisconnectMinutes, tick);
                            SyncBtIdleSnapshot(btIdle);
                        }
                        if(!Reports.IsDevicePresent(d.DevicePath)){skipResetDeviceWrites=true;throw new IOException(L.T("连接已断开","Controller disconnected"));}
                        if(quietSince<0) quietSince=tick;
                        if(xbox && GameBarFocused){
                            if(!zeroedOnQuiet){
                                SubmitTargetSafe(default);
                                if (exclusiveTargetLost) return;
                                nextVirtualKeyRetry = 0;
                                nextVirtualMouseRetry = 0;
                                pendingVirtualShortcutSuppress = true;
                                if (hybridKeys.HasHeldKeys) TryResetPendingKey(hybridKeys, tick, ref nextVirtualKeyRetry);
                                else hybridKeys.Reset();
                                if (mouse.HasButtons) TryResetPendingMouse(mouse, tick, ref nextVirtualMouseRetry);
                                mapper.ResetTransientState(preserveFingerLock: true, suppressHeldOnResume: true);
                                zeroedOnQuiet=true;
                            }
                            else
                            {
                                if (hybridKeys.HasHeldKeys) TryResetPendingKey(hybridKeys, tick, ref nextVirtualKeyRetry);
                                if (mouse.HasButtons) TryResetPendingMouse(mouse, tick, ref nextVirtualMouseRetry);
                            }
                            ServiceExpiredPhysicalEffects(tick);
                            if(!rawInput && rawReceiver.Start()){
                                rawInput=true;
                                rawForHidStall=false;
                                lastRawRxTick=tick;
                                Log.Write("Game Bar · 切换至 Raw Input");
                            }
                            if(tick-lastPresentCheck>=400){
                                lastPresentCheck=tick;
                                if(!Reports.IsDevicePresent(d.DevicePath)){skipResetDeviceWrites=true;throw new IOException(L.T("连接已断开","Controller disconnected"));}
                            }
                            if(clock.ElapsedMilliseconds-ui>=120 && target!=null){
                                ui=clock.ElapsedMilliseconds;
                                Current=new(model,effective.ModeName+" · Game Bar",lastFrame,default,rate,effective.Xbox,effective.Title,EffectiveWarning(),effective.Mode,filter.Active,false){OverlayInput=true,ProbedConnected=true,ProbedBluetooth=bt,DeviceGeneration=devGen,DevicePath=devPath,FilterWarning=filterWarning,XboxOneGipActive=target is XboxOneGip,XboxOneGipFallback=effective.Xbox && effective.XboxImpulseTriggers && gipFailedPersistent && target is Xbox,ActiveImpulseStrength=effective.ImpulseStrength,ActiveHasCustomResistance=effective.HasResistance,ActiveProfileKey=effective.RuntimeKey,StabilizedBattery=lastStableBat,StabilizedCharging=lastStableChg,ChargeEta=lastChargeEta};
                            }
                            continue;
                        }
                        // Zero virtual outputs cleanly based on last valid parsed gamepad report BEFORE any Raw Input failover continue.
                        CheckVirtualSilenceZeroing(tick);
                        if (exclusiveTargetLost) return;
                        ServiceExpiredPhysicalEffects(tick);
                        // Enforce absolute silence deadline BEFORE re-entering Raw Input failover so a wedged
                        // HID handle can never ping-pong endlessly between HidStream timeout and 650ms Raw Input.
                        if(tick-quietSince>=(bt?1800:1500)){
                            resetOnlyIfActiveCleanup=true;
                            throw;
                        }
                        // Outside Game Bar: if Windows GameInput / focus arbitration pauses background HidStream reads
                        // (typical when HidHide is off), seamlessly fail over to Raw Input without dropping the virtual pad!
                        if(tick-quietSince>=(bt?180:90) && !rawInput && rawReceiver.Start()){
                            rawInput=true;
                            rawForHidStall=true;
                            lastRawRxTick=tick;
                            lastPresentCheck=tick;
                            if(!loggedStallFallback){
                                loggedStallFallback=true;
                                Log.Write("虚拟模式 · 切换至 Raw Input（后台防超时）");
                            }
                            continue;
                        }
                        if(tick-quietSince>=400 && tick-lastPresentCheck>=350){
                            lastPresentCheck=tick;
                            if(!Reports.IsDevicePresent(d.DevicePath)){skipResetDeviceWrites=true;throw new IOException(L.T("连接已断开","Controller disconnected"));}
                        }
                        continue;
                    }
                    catch(Exception ex) when (ex is IOException or ObjectDisposedException)
                    {
                        skipResetDeviceWrites=true;
                        throw;
                    }
                    fromOverlay=false;
                }
                var received=ObserveInput==null?default:DateTimeOffset.UtcNow;
                if(!ResolveDesired().Virtual || Restart || stop.WaitOne(0))break;
                if(fromOverlay && !rawForHidStall && !GameBarFocused)continue;
                if(len==0){skipResetDeviceWrites=true;throw new IOException(L.T("连接已断开","Controller disconnected"));}
                // M3d: Strip 0xD4 wireless microphone Opus uplink frames BEFORE Frame.Parse so sticks/buttons are never corrupted
                // (even when btPacer == null, valid 0x31 0x10 0x47 0xD4 mic sub-frames must never leak into gamepad parsing!).
                if(bt && BluetoothPacer.TryExtractBtMicPacket(raw.AsSpan(0,len),out var micPayload)){
                    btPacer?.FeedMicPayload(micPayload, raw.AsSpan(0,len));
                    long nonGameTick = Environment.TickCount64;
                    CheckVirtualSilenceZeroing(nonGameTick);
                    if (exclusiveTargetLost) return;
                    ServiceExpiredPhysicalEffects(nonGameTick);
                    if (nonGameTick - lastValidFrameTick >= 2500)
                    {
                        resetOnlyIfActiveCleanup = true;
                        throw new TimeoutException(L.T("手柄输入超时","Controller input timed out"));
                    }
                    continue;
                }
                // Silently drop other non-gamepad BT 0x31 DSP/audio sub-frames (byte 1 low-nibble tag != 0x01,
                // per Linux HID 0x31 tag 1=gamepad / tag 2=mic spec) without counting as parse errors!
                if(bt && Frame.IsNonGamepadBt31(raw.AsSpan(0,len))){
                    btPacer?.ObserveNonGamepad31(raw.AsSpan(0,len));
                    long nonGameTick = Environment.TickCount64;
                    CheckVirtualSilenceZeroing(nonGameTick);
                    if (exclusiveTargetLost) return;
                    ServiceExpiredPhysicalEffects(nonGameTick);
                    if (nonGameTick - lastValidFrameTick >= 2500)
                    {
                        resetOnlyIfActiveCleanup = true;
                        throw new TimeoutException(L.T("手柄输入超时","Controller input timed out"));
                    }
                    continue;
                }
                if(!Frame.Parse(raw.AsSpan(0,len),out var f)){
                    long nonGameTick = Environment.TickCount64;
                    CheckVirtualSilenceZeroing(nonGameTick);
                    if (exclusiveTargetLost) return;
                    ServiceExpiredPhysicalEffects(nonGameTick);
                    if(++invalid>=3 && target!=null && !SubmitTargetSafe(default) && exclusiveTargetLost) return;
                    if(invalid>45)throw new IOException(L.T("无法解析手柄报告","Unable to parse controller report"));
                    continue;
                }
                var sessionCal = stream.Calibration;
                if (sessionCal.Valid) f = sessionCal.Apply(f);
                quietSince=-1;
                zeroedOnQuiet=false;
                lastValidFrameTick=Environment.TickCount64;
                long rxQpc=DiagnosticsRequested?Stopwatch.GetTimestamp():0;
                lastFrame=f;
                invalid=0;error="";
                var now=clock.ElapsedMilliseconds;
                var wallNow=Environment.TickCount64;
                var (sBat, sChg) = batteryStabilizer.Observe(devGen, f.Full, f.Battery, f.Charging, wallNow);
                lastStableBat = sBat;
                lastStableChg = sChg;
                lastBatFull = f.Full && f.BatteryFull;
                lastChargeEta = chargeEta.Observe(devGen, model, true, f.Full && sBat >= 0, sBat, sChg, f.BatteryFull, wallNow);
                if (bt)
                {
                    if (BtIdleTracker.HasUserActivity(f)) btAntiSniff.RecordUserActivity(wallNow);
                    if (f.Full) btEnhancedRetry.OnFullReportObserved();
                    else if (target != null && btEnhancedRetry.IsRetryDue(true, false, wallNow) && stream.TryStartEnableMotionAsync())
                    {
                        btEnhancedRetry.RecordRetryStarted(wallNow);
                        Interlocked.Increment(ref btEnhancedRetries);
                    }
                    bool sessionIdleFired;
                    if (fromOverlay && overlayFrames.Count > 0)
                    {
                        for (int oi = 0; oi < overlayFrames.Count; oi++)
                        {
                            var of = sessionCal.Valid ? sessionCal.Apply(overlayFrames[oi]) : overlayFrames[oi];
                            btIdle.ObserveBatchFrame(of, devPath, true, BtIdleDisconnectMinutes, wallNow);
                        }
                        sessionIdleFired = btIdle.CompleteBatch(devPath, true, BtIdleDisconnectMinutes, wallNow);
                    }
                    else
                    {
                        sessionIdleFired = btIdle.OnFrameObserved(f, devPath, true, BtIdleDisconnectMinutes, wallNow);
                    }
                    SyncBtIdleSnapshot(btIdle);
                    if (sessionIdleFired)
                    {
                        if (TryBeginBtIdleDisconnectOp())
                        {
                            try
                            {
                                int idleMins = BtIdleDisconnectMinutes;
                                BluetoothDisconnect.TryResolveBluetoothAddress(d.DevicePath, stream.TryGetFeature09, out ulong mac, out string src);
                                btIdleReq = new BtIdleDisconnectRequest(true, mac, src, idleMins, model, d.DevicePath, OpGateHeld: true);
                            }
                            catch
                            {
                                EndBtIdleDisconnectOp();
                                throw;
                            }
                            break;
                        }
                        btIdle.DeferTriggerOnContention(BtIdleDisconnectMinutes, wallNow);
                        SyncBtIdleSnapshot(btIdle);
                    }
                }
                var desired=ResolveDesired();
                if(!desired.Virtual || request!=(desired.Exclusive && !ReferenceEquals(lastRawDesired, failedExclusive)))break;
                long curMicGen = Interlocked.Read(ref manualMicGen);
                if (curMicGen != seenMicGen)
                {
                    seenMicGen = curMicGen;
                    audio.NoteManualMicOverride();
                }
                SyncRenderBaseline(audio, ref seenBaselineGen);
                long curLedGen = Interlocked.Read(ref micLedGen);
                if (curLedGen != seenLedGen)
                {
                    seenLedGen = curLedGen;
                    if (Volatile.Read(ref desiredMicLed) >= 0)
                    {
                        pendingMicLed = true;
                        pendingFeedback = true;
                    }
                }
                bool change=!ReferenceEquals(desired, last);
                bool liveOnlyDelta = false;
                if(change){
                    bool sameSession = last != null
                        && desired.Mode == last.Mode
                        && desired.Managed == last.Managed
                        && desired.Exclusive == last.Exclusive
                        && target != null;
                    liveOnlyDelta = sameSession && desired.SameMappingAs(last);

                    if (liveOnlyDelta)
                    {
                        bool fallbackActive = IsXboxTarget(target) && !desired.Xbox;
                        effective = fallbackActive ? desired.WithFallbackMode(OutputMode.XInput) : desired;
                        if (desired.MuteMic != last!.MuteMic) audio.ClearManualMicOverride();
                        if (!bt && (effective.Speaker != last.Speaker || effective.MuteMic != last.MuteMic))
                        {
                            try { audio.Apply(effective); }
                            catch (Exception e) { warning = L.T("音频：", "Audio: ") + e.Message; Log.Write(e.Message); }
                        }
                        if (effective.Rumble != last.Rumble || effective.Light != last.Light || effective.PlayerLedBattery != last.PlayerLedBattery)
                            pendingFeedback = true;
                        bool liveOverTrig = effective.HasResistance || effective.Adaptive != null;
                        bool liveOverLight = effective.Light != 0;
                        bool liveKeepMicLed = Volatile.Read(ref desiredMicLed) >= 0;
                        bool liveDeferForLightReset = ShouldDeferPlayerLedDisableHandoff(lit, effective.Light);
                        if (btPacer != null &&
                            NeedsPlayerLedDisableHandoff(effective.PlayerLedBattery, playerLedCtrl.OwnsHardware, btPacer.HasSuppressedGamePlayerLed) &&
                            !liveDeferForLightReset && !playerLedCtrl.IsInCooldown(wallNow) &&
                            btPacer.TryDisablePlayerLedOverrideAndRestore(allowNonZeroRestore: btLightbarInitDone, out int restored))
                        {
                            playerLedCtrl.MarkWritten(restored, whileEnabled: false);
                            playerLedTouched = true;
                            btPlayerLedOverrideActive = false;
                        }
                        bool liveHoldPlayerLedOverride = effective.PlayerLedBattery || playerLedCtrl.OwnsHardware || (btPacer?.HasSuppressedGamePlayerLed == true);
                        if (btPacer != null)
                        {
                            btPacer.UpdateConfig(effective, filter.Active, Volatile.Read(ref desiredMicLed) == 1, liveOverTrig, liveOverLight, liveKeepMicLed, liveHoldPlayerLedOverride);
                            btPlayerLedOverrideActive = liveHoldPlayerLedOverride;
                        }
                        usbBridge?.SetRumblePct(effective.Rumble);
                        last = desired;
                    }
                    else
                    {
                        warning=request && !stream.Locked?L.T("独占失败，已使用共享读取。其他程序可能正在使用手柄。","Exclusive access failed; using shared mode. Another app may hold the controller."):"";
                        feedbackError=false;
                        if (last != null && desired.XboxImpulseTriggers != last.XboxImpulseTriggers) gipFailedPersistent = false;
                        bool wantXboxOne = !gipFailedPersistent && XboxOneGip.CanUse(desired);
                        bool keepXbox = desired.Xbox && ((wantXboxOne && target is XboxOneGip) || (!wantXboxOne && target is Xbox));
                        if (!keepXbox && (last?.Mode != desired.Mode || (desired.Xbox && IsXboxTarget(target)) || (IsXboxTarget(target) && !desired.Managed))) Reset();
                        effective=desired;
                        if(desired.Virtual && target==null){
                            bool isSonyOut = desired.Mode is OutputMode.DSE or OutputMode.DS5;
                            bool wantComposite = isSonyOut && VirtualSense.IsUsbipAvailable();
                            string? sessionPreErr = null;
                            bool prereqOk = !isSonyOut || VirtualSense.CheckPrerequisites(wantComposite, out sessionPreErr, isBluetooth: bt, isStoreBuild: StoreEnv.IsStoreBuild);
                            if(bt && !f.Full && prereqOk)stream.EnableMotion();
                            try{
                                if(isSonyOut){
                                    if (!prereqOk)
                                        throw new IOException(sessionPreErr ?? L.T("DS5 / DSE 驱动未就绪，请在「设置 → 驱动」检查。", "DS5 / DSE driver prerequisites not met; check Settings → Drivers."));
                                    DefaultAudioSnapshot savedDefaults = default;
                                    if (wantComposite)
                                    {
                                        var liveDefaults = AudioGuard.CaptureNonDualSenseDefaults();
                                        lock (defaultAudioGate)
                                        {
                                            lastNonDsAudioDefaults = AudioGuard.MergeDefaultSnapshots(liveDefaults, lastNonDsAudioDefaults);
                                            savedDefaults = lastNonDsAudioDefaults;
                                        }
                                    }
                                    VirtualSense? createdVs = null;
                                    BluetoothPacer? createdPacer = null;
                                    UsbAudioBridge? createdBridge = null;
                                    bool subscribedDirect02 = false;
                                    bool subscribedBtPacer = false;
                                    try
                                    {
                                        createdVs = new VirtualSense(desired.Mode==OutputMode.DSE, composite: wantComposite);
                                        if(wantComposite){
                                            bool initOverTrig = effective.HasResistance || effective.Adaptive != null;
                                            bool initOverLight = effective.Light != 0;
                                            bool initKeepMicLed = Volatile.Read(ref desiredMicLed) >= 0;
                                            if(bt){
                                                createdPacer = new BluetoothPacer(stream, createdVs.UsbAudio);
                                                // Configure overrides BEFORE subscribing so initial game 0x02 packets cannot slip through unmasked.
                                                createdPacer.UpdateConfig(effective, filter.Active, Volatile.Read(ref desiredMicLed) == 1, initOverTrig, initOverLight, initKeepMicLed, effective.PlayerLedBattery);
                                                btPlayerLedOverrideActive = effective.PlayerLedBattery;
                                                createdVs.FullOutputReceived += createdPacer.EnqueueStatePassthrough;
                                                subscribedBtPacer = true;
                                                Log.Write($"蓝牙复合 {desired.ModeName} 已启动（Opus={(createdPacer.IsOpusAvailable ? "ON" : "OFF")}）");
                                            }else{
                                                createdBridge = new UsbAudioBridge(createdVs.UsbAudio);
                                                createdBridge.SetRumblePct(effective.Rumble);
                                                lock (direct02Gate) { direct02HasPending = false; direct02RestoreHapticsRequested = false; Array.Clear(direct02Pending); Volatile.Write(ref direct02LastGamePlayerLeds, -1); }
                                                direct02SuppressedGamePlayerLed = false;
                                                direct02LoggedFirst = 0;
                                                direct02Active = true;
                                                createdVs.FullOutputReceived += EnqueueDirect02;
                                                subscribedDirect02 = true;
                                                Log.Write($"有线复合 {desired.ModeName} 已启动（4ch 音频无损直通 + 0x02 扳机/反馈透传）");
                                            }
                                        }
                                        else
                                        {
                                            lock (direct02Gate) { direct02HasPending = false; direct02RestoreHapticsRequested = false; Array.Clear(direct02Pending); Volatile.Write(ref direct02LastGamePlayerLeds, -1); }
                                            direct02SuppressedGamePlayerLed = false;
                                            direct02LoggedFirst = 0;
                                            direct02Active = true;
                                            createdVs.FullOutputReceived += EnqueueDirect02;
                                            subscribedDirect02 = true;
                                        }
                                        // Commit transaction atomically only after controller + audio bridge/pacer are ready.
                                        target = createdVs;
                                        if (!bt)
                                        {
                                            wiredSonyEstablished = true;
                                            wiredSonyLatch.ClearPreSessionFailures();
                                        }
                                        SyncActiveImpulseTarget();
                                        btPacer = createdPacer;
                                        activeBtPacer = createdPacer;
                                        usbBridge = createdBridge;
                                        activeUsbBridge = createdBridge != null;
                                        createdVs = null;
                                        createdPacer = null;
                                        createdBridge = null;
                                    }
                                    catch
                                    {
                                        direct02Active = false;
                                        if (subscribedDirect02 && createdVs != null)
                                            try { createdVs.FullOutputReceived -= EnqueueDirect02; } catch { }
                                        if (subscribedBtPacer && createdVs != null && createdPacer != null)
                                            try { createdVs.FullOutputReceived -= createdPacer.EnqueueStatePassthrough; } catch { }
                                        try { createdBridge?.Dispose(); } catch { }
                                        if (createdPacer != null)
                                        {
                                            try { createdPacer.Dispose(); } catch { }
                                            if (createdPacer.DisposeJoinTimedOut) (sessionUnjoinedPacers ??= new()).Add(createdPacer);
                                        }
                                        try { createdVs?.Dispose(); } catch { }
                                        throw;
                                    }
                                    if(wantComposite){
                                        // Isolate optional composite audio monitor startup so a task/CTS failure never overwrites
                                        // the already-committed virtual DualSense target or leaks resources.
                                        try
                                        {
                                        // Staged mount init + mount-window-only default-audio anti-hijack + dynamic re-check until session ends.
                                        long mySessionGen = Interlocked.Increment(ref compositeSessionGen);
                                        var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(stopCts.Token);
                                        compositeAudioCts = sessionCts;
                                        var sessionToken = sessionCts.Token;
                                        bool isBtSession = bt;
                                        compositeAudioTask = Task.Run(() =>
                                        {
                                            using var localWake = new AutoResetEvent(false);
                                            lock (compositeWakeGate) activeCompositeWake = localWake;
                                            try
                                            {
                                                bool StillCurrent() => !sessionToken.IsCancellationRequested && Interlocked.Read(ref compositeSessionGen) == mySessionGen;
                                                WaitHandle[] waits = [sessionToken.WaitHandle, localWake];
                                                // Returns: 0 = canceled/stale, 1 = woken by device change or manual recheck, 2 = poll timer elapsed.
                                                int WaitOrCancelResult(int ms)
                                                {
                                                    if (!StillCurrent()) return 0;
                                                    int idx = WaitHandle.WaitAny(waits, ms);
                                                    if (idx == 0 || !StillCurrent()) return 0;
                                                    return idx == 1 ? 1 : 2;
                                                }
                                                bool WaitOrCancel(int ms) => WaitOrCancelResult(ms) == 0;
                                                string mountedVirtualRenderId = "";
                                                string mountedVirtualCaptureId = "";
                                                bool allowSystemAudioConfig = !StoreEnv.IsStoreBuild && !StoreEnv.IsPackaged;
                                                AudioGuard.MountAntiHijackGuard antiHijack = default;
                                                bool loggedMountTimeout = false;
                                                // Track endpoints already observed/promoted as Quad so user manual Stereo overrides later are never reverted,
                                                // while allowing up to 3 attempts on transient SetDeviceFormat failures during slow driver startup.
                                                var quadSettledIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                                var autoQuadAttempts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                                                long monitorStartTick = Environment.TickCount64;
                                                bool TryRestoreDefaultsOnMount(bool hasRender, bool hasCapture)
                                                {
                                                    if (!StillCurrent() || !allowSystemAudioConfig) return false;
                                                    long nowMs = Environment.TickCount64;
                                                    var renderRoles = antiHijack.GetRenderRolesToCheck(hasRender, mountedVirtualRenderId, nowMs);
                                                    var captureRoles = antiHijack.GetCaptureRolesToCheck(hasCapture, mountedVirtualCaptureId, nowMs);
                                                    var allowedRoles = renderRoles | captureRoles;
                                                    if (allowedRoles == AudioGuard.AudioRoleMask.None) return false;

                                                    // Refresh live non-DualSense defaults per role before restoring so a user's
                                                    // recent switch (e.g. speakers -> headset) is preserved rather than reverted to a stale startup ID.
                                                    var liveNonDs = AudioGuard.CaptureNonDualSenseDefaults();
                                                    if (!StillCurrent()) return false;
                                                    lock (defaultAudioGate)
                                                    {
                                                        lastNonDsAudioDefaults = AudioGuard.MergeDefaultSnapshots(liveNonDs, lastNonDsAudioDefaults);
                                                        savedDefaults = AudioGuard.MergeDefaultSnapshots(liveNonDs, savedDefaults);
                                                    }

                                                    var restoredMask = AudioGuard.RestoreHijackedDefaultsDetailed(
                                                        savedDefaults,
                                                        allowedRoles,
                                                        virtualOnly: true,
                                                        expectedRenderId: renderRoles != AudioGuard.AudioRoleMask.None ? mountedVirtualRenderId : null,
                                                        expectedCaptureId: captureRoles != AudioGuard.AudioRoleMask.None ? mountedVirtualCaptureId : null,
                                                        shouldContinue: StillCurrent);
                                                    if (renderRoles != AudioGuard.AudioRoleMask.None)
                                                        antiHijack.RecordRenderAttempt(restoredMask);
                                                    if (captureRoles != AudioGuard.AudioRoleMask.None)
                                                        antiHijack.RecordCaptureAttempt(restoredMask);
                                                    if (restoredMask != AudioGuard.AudioRoleMask.None)
                                                    {
                                                        AudioGuard.InvalidateCache();
                                                        bool rr = (restoredMask & AudioGuard.AudioRoleMask.AllRender) != AudioGuard.AudioRoleMask.None;
                                                        bool rc = (restoredMask & AudioGuard.AudioRoleMask.AllCapture) != AudioGuard.AudioRoleMask.None;
                                                        Log.Write($"已自动还原被虚拟手柄抢占的系统默认音频 (播放={rr}, 录音={rc}, roles=0x{(byte)restoredMask:X2})");
                                                        return true;
                                                    }
                                                    return false;
                                                }
                                                bool TryPromoteQuadIfNeeded(string endpointId, bool currentlyQuad, string label, out bool promoted, out bool formatWriteAccepted)
                                                {
                                                    promoted = false;
                                                    formatWriteAccepted = false;
                                                    if (string.IsNullOrEmpty(endpointId)) return currentlyQuad;
                                                    if (currentlyQuad)
                                                    {
                                                        quadSettledIds.Add(endpointId);
                                                        return true;
                                                    }
                                                    if (!allowSystemAudioConfig || quadSettledIds.Contains(endpointId))
                                                        return false;
                                                    autoQuadAttempts.TryGetValue(endpointId, out int tries);
                                                    if (tries >= 3) return false;
                                                    autoQuadAttempts[endpointId] = tries + 1;
                                                    var (isQuad, changed, writeAccepted, qMsg) = AudioGuard.TryEnsureQuadraphonicByIdDetailed(endpointId, allowSystemFormatChange: true);
                                                    formatWriteAccepted = writeAccepted;
                                                    if (changed || isQuad)
                                                    {
                                                        quadSettledIds.Add(endpointId);
                                                        promoted = changed;
                                                        if (changed) Log.Write($"已自动将{label}切换为四声道 (4ch Quadraphonic)");
                                                        return true;
                                                    }
                                                    if (!string.IsNullOrEmpty(qMsg) && tries == 0)
                                                        Log.Write($"自动切换{label}四声道未生效（将重试）：" + qMsg);
                                                    return false;
                                                }
                                                bool RefreshCompositeWarning(ref bool volOk)
                                                {
                                                    if (!StillCurrent()) return false;
                                                    var ah = AudioGuard.Inspect(preferVirtual: true, strictScope: true);
                                                    if (!StillCurrent()) return false;
                                                    if (ah.RenderId.Length > 0) mountedVirtualRenderId = ah.RenderId;
                                                    if (ah.CaptureId.Length > 0) mountedVirtualCaptureId = ah.CaptureId;
                                                    if (allowSystemAudioConfig && TryRestoreDefaultsOnMount(ah.HasRender, ah.HasCapture))
                                                    {
                                                        ah = AudioGuard.Inspect(preferVirtual: true, strictScope: true);
                                                        if (!StillCurrent()) return false;
                                                    }
                                                    if (!volOk && ah.HasRender)
                                                    {
                                                        if (allowSystemAudioConfig)
                                                        {
                                                            var (ok, _) = AudioGuard.SetRenderVolumePersistent(100, unmute: true, preferVirtual: true, strictScope: true);
                                                            if (ok) volOk = true;
                                                        }
                                                        else
                                                        {
                                                            volOk = true;
                                                        }
                                                    }
                                                    if (ah.HasRender && ah.RenderId.Length > 0)
                                                    {
                                                        TryPromoteQuadIfNeeded(ah.RenderId, ah.Quadraphonic, "虚拟 DualSense 声卡", out bool vPromoted, out bool vFormatAccepted);
                                                        if (!StillCurrent()) return false;
                                                        if (vPromoted || vFormatAccepted)
                                                        {
                                                            antiHijack.OnQuadFormatWriteAccepted(Environment.TickCount64);
                                                            TryRestoreDefaultsOnMount(ah.HasRender, ah.HasCapture);
                                                            ah = AudioGuard.Inspect(preferVirtual: true, strictScope: true);
                                                            if (!StillCurrent()) return false;
                                                        }
                                                    }

                                                    // Always check physical USB audio independently in wired composite mode so a transient virtual
                                                    // warning never blocks promoting/reopening the physical 4ch DualSense audio endpoint!
                                                    string physWarning = "";
                                                    if (!isBtSession)
                                                    {
                                                        var phys = AudioGuard.Inspect(preferVirtual: false, strictScope: true);
                                                        if (!StillCurrent()) return false;
                                                        if (phys.HasRender && phys.RenderId.Length > 0)
                                                        {
                                                            TryPromoteQuadIfNeeded(phys.RenderId, phys.Quadraphonic, "实体 DualSense USB 声卡", out bool pPromoted, out _);
                                                            if (!StillCurrent()) return false;
                                                            if (pPromoted)
                                                            {
                                                                usbBridge?.RequestReopen();
                                                                phys = AudioGuard.Inspect(preferVirtual: false, strictScope: true);
                                                                if (!StillCurrent()) return false;
                                                            }
                                                        }
                                                        // If physical endpoint became Quadraphonic (auto or user-configured) while bridge opened in Stereo, reopen!
                                                        if (phys.HasRender && phys.Quadraphonic && usbBridge is { IsPhysicalQuad: false })
                                                            usbBridge.RequestReopen();

                                                        if (phys.InspectFailed)
                                                            physWarning = L.T("无法读取实体手柄 USB 声卡状态，请点击重新检测", "Unable to inspect physical USB controller audio; click Re-check");
                                                        else if (phys.RenderState == EndpointState.Disabled)
                                                            physWarning = L.T("实体手柄 USB 扬声器已在 Windows 中禁用，请在声音设置中启用", "Physical USB controller speaker is disabled in Windows Sound settings");
                                                        else if (phys.RenderState == EndpointState.Ambiguous)
                                                            physWarning = L.T("检测到多个实体手柄 USB 扬声器，请只连接一只手柄", "Multiple physical USB controller speakers detected; connect only one");
                                                        else if (!phys.HasRender)
                                                            physWarning = L.T("未找到实体手柄 USB 声卡，无法直通扬声器与 4ch 触觉（请检查声音设置）", "Physical USB controller audio not found; speaker & 4ch haptics cannot bridge");
                                                        else if (!phys.Quadraphonic)
                                                        {
                                                            string msg = L.F("实体手柄 USB 声卡当前为 {0} 声道，扬声器已直通；改为四声道可启用完整触觉", "Physical USB controller audio is {0}ch (speaker active); set Quadraphonic (4ch) for full haptics", phys.Channels);
                                                            if (btAudioWarning != msg) Log.Write("有线复合 DS5 提示：" + msg);
                                                            physWarning = msg;
                                                        }
                                                    }

                                                    if (!volOk && !ah.HasRender)
                                                    {
                                                        if (!loggedMountTimeout && Environment.TickCount64 - monitorStartTick >= 3500)
                                                        {
                                                            loggedMountTimeout = true;
                                                            Log.Write($"{(isBtSession ? "蓝牙" : "有线")}复合 DS5 虚拟音频端点仍在挂载中 (state={ah.RenderState})，将继续重试");
                                                        }
                                                        btAudioWarning = physWarning;
                                                        return true; // keep fast retry while virtual endpoint is still mounting
                                                    }
                                                    else if (ah.DefaultRenderHijacked)
                                                    {
                                                        string msg = L.T("系统默认音频已切到虚拟手柄，请在 Windows 声音设置切回电脑音箱/耳机", "Windows default audio switched to virtual controller; switch back to PC speakers/headset in Sound settings");
                                                        if (btAudioWarning != msg) Log.Write("复合 DS5 音频提醒：" + msg);
                                                        btAudioWarning = msg;
                                                    }
                                                    else if (ah.HasRender && !ah.Quadraphonic)
                                                    {
                                                        string msg = L.F("虚拟手柄声卡当前为 {0} 声道，请在声音控制面板改为四声道以启用完整触觉", "Virtual controller audio is {0}ch; set Quadraphonic (4ch) in Sound Control Panel for full haptics", ah.Channels);
                                                        if (btAudioWarning != msg) Log.Write($"复合 DS5 虚拟声卡当前为 {ah.Channels} 声道 (mask=0x{ah.ChannelMask:X})");
                                                        btAudioWarning = msg;
                                                    }
                                                    else
                                                    {
                                                        btAudioWarning = physWarning;
                                                    }
                                                    return false;
                                                }

                                                // Mount window (~3.5s): set virtual endpoint volume=100%, auto-Quad (Desktop only) & undo Windows auto-hijack on first mount.
                                                int[] delays = [500, 900, 1600];
                                                bool volOk = false;
                                                foreach (int ms in delays)
                                                {
                                                    if (WaitOrCancel(ms)) return;
                                                    AudioGuard.InvalidateCache();
                                                    var preAh = AudioGuard.Inspect(preferVirtual: true, strictScope: true);
                                                    if (!StillCurrent()) return;
                                                    if (preAh.RenderId.Length > 0) mountedVirtualRenderId = preAh.RenderId;
                                                    if (preAh.CaptureId.Length > 0) mountedVirtualCaptureId = preAh.CaptureId;
                                                    if (preAh.HasRender || preAh.HasCapture) TryRestoreDefaultsOnMount(preAh.HasRender, preAh.HasCapture);
                                                    if (!StillCurrent()) return;
                                                    if (preAh.HasRender)
                                                    {
                                                        if (allowSystemAudioConfig)
                                                        {
                                                            var (ok, _) = AudioGuard.SetRenderVolumePersistent(100, unmute: true, preferVirtual: true, strictScope: true);
                                                            if (ok) { volOk = true; break; }
                                                        }
                                                        else
                                                        {
                                                            volOk = true;
                                                            break;
                                                        }
                                                    }
                                                }
                                                if (volOk && WaitOrCancel(500)) return;
                                                bool stillMounting = false;
                                                try { stillMounting = RefreshCompositeWarning(ref volOk); }
                                                catch (Exception ex) { Log.Write("复合 DS5 初始音频检测异常：" + ex.Message); }
                                                // Post-mount monitoring: never fight deliberate user default-device/format changes,
                                                // while still promoting late-mounting endpoints once on first sight and reopening bridge if Quad activates.
                                                while (StillCurrent())
                                                {
                                                    long pollNow = Environment.TickCount64;
                                                    long elapsedMs = pollNow - monitorStartTick;
                                                    bool fastMountRetry = stillMounting && elapsedMs < 20_000;
                                                    bool antiHijackActive = allowSystemAudioConfig && antiHijack.IsAnyWindowActive(pollNow);
                                                    int pollMs = antiHijackActive
                                                        ? 1000
                                                        : ComputeCompositeAudioPollMs(stillMounting, elapsedMs, btAudioWarning.Length > 0);
                                                    int waitRes = WaitOrCancelResult(pollMs);
                                                    if (waitRes == 0) return;
                                                    try
                                                    {
                                                        // Keep AudioGuard's static hardware-meta cache warm on steady-state timer polls
                                                        // (Inspect still reads live MixFormat/State/Volume), and only wipe cache during
                                                        // initial mount or explicit device-change/recheck wakeups.
                                                        if (fastMountRetry || waitRes == 1)
                                                            AudioGuard.InvalidateCache();
                                                        stillMounting = RefreshCompositeWarning(ref volOk);
                                                    }
                                                    catch (OperationCanceledException) { return; }
                                                    catch (ObjectDisposedException) { return; }
                                                    catch (Exception ex) { Log.Write("复合 DS5 音频轮询异常：" + ex.Message); }
                                                }
                                            }
                                            catch (OperationCanceledException) { }
                                            catch (ObjectDisposedException) { }
                                            catch (Exception ex) { Log.Write("复合 DS5 音频监控异常：" + ex.Message); }
                                            finally
                                            {
                                                lock (compositeWakeGate)
                                                {
                                                    if (ReferenceEquals(activeCompositeWake, localWake))
                                                        activeCompositeWake = null;
                                                }
                                            }
                                        });
                                        }
                                        catch (Exception monEx)
                                        {
                                            Log.Write("复合 DS5 音频监控启动失败（手柄输出仍继续运行）：" + monEx.Message);
                                        }
                                        optionalAdvisory = "";
                                    }else{
                                        optionalAdvisory = FooterNoticeEvaluator.PureHidOptionalMessage(bt);
                                        if(!bt){
                                            Log.Write($"有线虚拟 {desired.ModeName} 已启动（纯 HID 模式，未装 USB/IP，无虚拟声卡桥接）");
                                        }
                                    }
                                }else{
                                    optionalAdvisory = "";
                                    target=desired.Mode switch {
                                        OutputMode.XInput=>CreateXboxTarget(desired),
                                        OutputMode.DS4=>new DualShock(),
                                        _=>throw new InvalidOperationException()
                                    };
                                    SyncActiveImpulseTarget();
                                }
                            }catch(Exception e){
                                bool mayNeedVigem = desired.Managed && filter.Active && (desired.Mode == OutputMode.DS4 || (isSonyOut && bt));
                                bool canSafeFallback = ShouldFallbackSonyToXInput(
                                    desired.Mode,
                                    isBluetooth: bt,
                                    managed: desired.Managed,
                                    vigemAvailable: mayNeedVigem && VirtualSense.IsVigemAvailable(),
                                    filterActive: filter.Active);
                                if(canSafeFallback){
                                    Log.Write(desired.ModeName+" 回退 XInput："+e.Message);
                                    try
                                    {
                                        target = new Xbox();
                                        SyncActiveImpulseTarget();
                                    }
                                    catch (Exception fbEx)
                                    {
                                        Log.Write(desired.ModeName+" 回退 XInput 失败："+fbEx.Message);
                                        warning = e is IOException ? e.Message : L.F("{0} 启动失败且回退 XInput 失败：{1}", "{0} failed and XInput fallback failed: {1}", desired.ModeName, fbEx.Message);
                                    }
                                }else if(isSonyOut && !bt){
                                    warning = e is IOException && !string.IsNullOrWhiteSpace(e.Message)
                                        ? e.Message
                                        : L.F("{0} 启动失败，已释放实体手柄保持原生直连，请检查 {1} · {2}",
                                              "{0} failed; released physical controller for native Direct mode — check {1} · {2}",
                                              desired.ModeName, wantComposite ? "USB/IP" : "HIDMaestro", e.GetType().Name);
                                    Log.Write($"有线 USB {desired.ModeName} 不可用，释放实体手柄保持原生直连：{e.Message}");
                                    if(e is not IOException) Log.Write(e.ToString());
                                    wiredSonyRelease = true;
                                    if(prereqOk){
                                        wiredSonyFailProfile = lastRawDesired;
                                        wiredSonyFailError = warning;
                                    }
                                    return;
                                }else{
                                    warning=e is IOException?e.Message:L.F("{0} 启动失败，请检查 {1} · {2}","{0} failed to start; check {1} · {2}",
                                        desired.ModeName, desired.Mode is OutputMode.DS4 or OutputMode.XInput?"ViGEmBus":"HIDMaestro", e.GetType().Name);
                                    Log.Write(e.ToString());
                                    if(stream.Locked){failedExclusive=lastRawDesired;return;}
                                    if(isSonyOut && !prereqOk) return;
                                }
                            }
                        }
                        if(IsXboxTarget(target) && !desired.Xbox){
                            optionalAdvisory="";
                            effective=desired.WithFallbackMode(OutputMode.XInput);
                            warning=L.F("{0} 不可用，已切至 XInput。请检查驱动与管理员权限。","{0} unavailable; fell back to XInput. Check drivers and admin privileges.", desired.ModeName);
                        }
                        if(!desired.Managed || target==null){
                            filter.Release();
                            filterWarning="";
                        }
                        if(!bt && (last==null || effective.Speaker!=last.Speaker || effective.MuteMic!=last.MuteMic)){
                            if (last != null && effective.MuteMic != last.MuteMic) audio.ClearManualMicOverride();
                            try{audio.Apply(effective);}catch(Exception e){warning = warning == "" ? L.T("音频：","Audio: ")+e.Message : warning+L.T(" 音频："," Audio: ")+e.Message;Log.Write(e.Message);}
                        }
                        usbBridge?.SetRumblePct(effective.Rumble);
                        bool carryUniversal = mapper.HasSuppressedUniversalShortcuts;
                        bool carryKeyboard = mapper.HasSuppressedKeyboardShortcuts;
                        if (carryUniversal) pendingVirtualShortcutSuppress = true;
                        mapper=new Mapper{PitchBias=mapper.PitchBias,YawBias=mapper.YawBias};
                        if (carryKeyboard) mapper.ArmKeyboardShortcutSuppressionOnResume();
                        mouse.Reset();
                        hybridKeys.Reset();
                        last=desired;
                        ui=-100;
                    }
                }
                var p=effective;
                if(Calibrate){
                    Calibrate=false;calEnd=now+1500;calN=0;pitch=yaw=0;
                    GyroCalibrating=true;
                }
                if(calEnd>0 && f.Full){
                    pitch+=f.Pitch;yaw+=f.Yaw;calN++;
                    if(now>=calEnd){
                        mapper.PitchBias=pitch/calN;mapper.YawBias=yaw/calN;calEnd=0;
                        GyroCalibrating=false;
                        GyroCalibrated=true;
                    }
                }
                HandleRadialFrame(f,wallNow,out bool radialSuppressed,out var guarded,out bool psSuppressed,out bool touchSuppressed);
                if(!radialSuppressed && (!bt || btPacer!=null) && muteTap.Update(f,RadialMode,!IsPaused && p.Keys[18]==0,wallNow))
                    PhysicalMicTapRequested?.Invoke();
                if(!bt && f.Full) AudioGuard.SetPhysicalHeadphoneSafetyState(f.HeadphonePlugged ? 1 : 0);
                if(!bt && !IsPaused && headphoneDetector.Update(f,devGen))
                    RaisePhysicalHeadphonePlugged();
                if(radialSuppressed){
                    if(change)pendingFeedback=true;
                    if(!wasRadialSuppressed){
                        wasRadialSuppressed=true;
                        SubmitTargetSafe(default);
                        if (exclusiveTargetLost) return;
                        nextVirtualKeyRetry = 0;
                        nextVirtualMouseRetry = 0;
                        pendingVirtualShortcutSuppress = true;
                        if (mouse.HasButtons) TryResetPendingMouse(mouse, wallNow, ref nextVirtualMouseRetry);
                        if (hybridKeys.HasHeldKeys) TryResetPendingKey(hybridKeys, wallNow, ref nextVirtualKeyRetry);
                        else hybridKeys.Reset();
                        mapper.ResetTransientState(preserveFingerLock: true, suppressHeldOnResume: true);
                        Interlocked.Exchange(ref PulseUntil,0);
                        Interlocked.Exchange(ref TriggerLoadTestUntil,0);
                        pendingImpulseTest = null;
                        bool needStopImp = lastImpL > 0 || lastImpR > 0 || hwImpulseActive || impulseTestActive || loadTestActive || pendingImpulse;
                        if(motors!=0 || needStopImp){
                            lastImpL=0;lastImpR=0;
                            bool allowLed=!bt || btLightbarInitDone || p.Light==0;
                            bool led=allowLed && pendingFeedback && (p.Light!=0 || lit);
                            bool triggers=needStopImp || (pendingFeedback && (p.HasResistance || resist || p.Adaptive!=null));
                            bool okStop = Write(p,0,led,triggers,motors!=0);
                            if(okStop){
                                if(led && p.Light==0 && p.PlayerLedBattery)playerLedCtrl.InvalidateAfterLedReset(wallNow);
                                if(needStopImp){hwImpulseActive=false;impulseTestActive=false;loadTestActive=false;lastImpulseTestRev=0;pendingImpulse=false;}
                                if(pendingFeedback){feedback=now;if(allowLed)pendingFeedback=false;}
                            }else if(needStopImp){
                                pendingImpulse=true;
                            }
                        }
                    }
                    else
                    {
                        if (hybridKeys.HasHeldKeys) TryResetPendingKey(hybridKeys, wallNow, ref nextVirtualKeyRetry);
                        if (mouse.HasButtons) TryResetPendingMouse(mouse, wallNow, ref nextVirtualMouseRetry);
                    }
                    // Retry any pending physical trigger restore (including load test) while the radial wheel remains open.
                    if (hwImpulseActive || impulseTestActive || loadTestActive || pendingImpulse)
                        ServiceExpiredPhysicalEffects(wallNow);
                    // Service bounded R1 rumble self-tests while the wheel is open (and guarantee 0 on expiry).
                    int desiredPulse = wallNow < Interlocked.Read(ref PulseUntil) && p.Rumble > 0 ? Volatile.Read(ref pulseMotors) : 0;
                    if (motors != desiredPulse && now - feedback >= 6)
                    {
                        Write(p, desiredPulse, false, false, true);
                        feedback = now;
                    }
                    // Also flush any pending native USB 0x02 motor-stop/state updates while the radial wheel is open!
                    if (direct02Active)
                        FlushDirect02(now, p, wallNow < Interlocked.Read(ref TriggerLoadTestUntil), desiredPulse != 0);
                    guide.Rising(new Output(f.Held(16)?(ushort)0x400:(ushort)0,0,0,0,0,0,0));
                    prev=clock.ElapsedTicks;
                    int rxRadialCount = fromOverlay && overlayFrames.Count > 1 ? overlayFrames.Count : 1;
                    count += rxRadialCount;
                    if(now-start>=1000){rate=(int)Math.Round(count*1000d/(now-start));count=0;start=now;}
                    if(now-ui>=32){
                        string note=target==null?L.T("转换未就绪","Output not ready"):p.ModeName+L.T(" · 轮盘菜单"," · Radial Menu");
                        Current=new(model,note,f,default,rate,target!=null && p.Xbox,p.Title,EffectiveWarning(),target==null?OutputMode.Direct:p.Mode,filter.Active,false){OverlayInput=fromOverlay,DeviceGeneration=devGen,DevicePath=devPath,FilterWarning=filterWarning,StabilizedBattery=lastStableBat,StabilizedCharging=lastStableChg,ChargeEta=lastChargeEta};
                        ui=now;
                    }
                    continue;
                }
                if(wasRadialSuppressed){
                    wasRadialSuppressed=false;
                    Interlocked.Exchange(ref PulseUntil,0);
                    if(motors!=0)Write(p,0,false,false,true);
                    pendingVirtualShortcutSuppress = true;
                    mapper.ResetTransientState(preserveFingerLock: true, suppressHeldOnResume: true);
                    barMapper.ResetTransientState(preserveFingerLock: true);
                    prev=clock.ElapsedTicks;
                }
                var ticks=clock.ElapsedTicks;
                bool bar=p.Xbox && (GameBarFocused || (fromOverlay && !rawForHidStall));
                if(previousBar!=bar){
                    pendingVirtualShortcutSuppress = true;
                    mapper.ResetTransientState(preserveFingerLock: true, suppressHeldOnResume: true);
                    barMapper.ResetTransientState(preserveFingerLock: true);
                    nextVirtualKeyRetry = 0;
                    nextVirtualMouseRetry = 0;
                    if (mouse.HasButtons) TryResetPendingMouse(mouse, wallNow, ref nextVirtualMouseRetry);
                    if (hybridKeys.HasHeldKeys) TryResetPendingKey(hybridKeys, wallNow, ref nextVirtualKeyRetry);
                    else hybridKeys.Reset();
                    previousBar=bar;
                }
                bool virtualDanglingClear = RetryDanglingInputs(wallNow, hybridKeys, mouse);
                bool suppressVirtualShortcuts = bar || GameBarFocused || !virtualDanglingClear;
                bool suppressVirtualKb = IsSelfKeyboardSuppressed();
                if (suppressVirtualShortcuts)
                {
                    pendingVirtualShortcutSuppress = true;
                }
                else if (pendingVirtualShortcutSuppress)
                {
                    mapper.ArmShortcutSuppressionOnResume();
                    pendingVirtualShortcutSuppress = false;
                }
                double elapsed=(ticks-prev)/(double)Stopwatch.Frequency;
                var mapped=bar?barMapper.Apply(guarded,navigation,elapsed,touchSuppressed):mapper.Apply(guarded,p,elapsed,touchSuppressed,suppressShortcuts:suppressVirtualShortcuts,suppressKeyboardShortcuts:suppressVirtualKb);
                prev=ticks;
                bool touch=false;
                if(target!=null){
                    bool pressed=guide.Pressed(p.Xbox?mapped:default,p.Guide);
                    if(pressed)Interlocked.Exchange(ref GuideUntil,Environment.TickCount64+1100);
                    bool open=pressed && GuideSwitch.NeedsShortcut(p.Guide,!UseGameBarShortcut);
                    bool suppressRawTouchClick = touchSuppressed || mapper.SuppressNativeTouchClick;
                    touch = !p.Xbox && ((!suppressRawTouchClick && guarded.Held(17)) || mapped.TouchClick);
                    var sent=p.Xbox?GuideSwitch.Report(mapped,p.Guide):mapped;
                    ReadOnlySpan<byte> submitRaw = raw.AsSpan(0, len);
                    bool suppressRawTouchFingers = touchSuppressed || p.TouchMouse || p.TouchSwipe;
                    if ((psSuppressed || suppressRawTouchClick || suppressRawTouchFingers) && !p.Xbox && len >= 12)
                    {
                        raw.AsSpan(0, len).CopyTo(sanitizedRaw);
                        int bodyOffset = raw[0] == 0x31 ? 2 : 1;
                        int specialIdx = bodyOffset + 9;
                        if (specialIdx < len)
                        {
                            if (psSuppressed) sanitizedRaw[specialIdx] &= unchecked((byte)~1);
                            if (suppressRawTouchClick) sanitizedRaw[specialIdx] &= unchecked((byte)~2);
                        }
                        if (suppressRawTouchFingers && bodyOffset + 36 < len)
                        {
                            sanitizedRaw[bodyOffset + 32] |= 0x80;
                            sanitizedRaw[bodyOffset + 36] |= 0x80;
                        }
                        submitRaw = sanitizedRaw.AsSpan(0, len);
                    }
                    if (!SubmitTargetSafe(sent, submitRaw, touch))
                    {
                        if (exclusiveTargetLost) return;
                        continue;
                    }
                    if(rxQpc!=0){
                        double us=(Stopwatch.GetTimestamp()-rxQpc)*1_000_000.0/Stopwatch.Frequency;
                        if (fromOverlay && overlayFrames.Count > 1)
                        {
                            for (int oi = 0; oi < overlayFrames.Count; oi++)
                            {
                                var of = sessionCal.Valid ? sessionCal.Apply(overlayFrames[oi]) : overlayFrames[oi];
                                Telemetry.Record(of, rxQpc, oi == overlayFrames.Count - 1 ? us : 0, isBatchInterior: oi > 0, deviceGeneration: devGen);
                            }
                        }
                        else
                        {
                            Telemetry.Record(f,rxQpc,us,deviceGeneration:devGen);
                        }
                    }
                    var submitted=ObserveInput==null?default:DateTimeOffset.UtcNow;
                    mapped=sent;
                    if(p.Managed && ((change && !liveOnlyDelta) || now>=checkFilter)){
                        checkFilter=now+3000;
                        try{
                            if(!filter.Active)filter.Start(d.DevicePath, cycleHandle: false);
                            if(!filter.ValidFor(d.DevicePath))throw new IOException(L.T("HidHide 规则发生变化，请重新连接。","HidHide rules changed; please reconnect."));
                            btPacer?.SetHidHideActive(filter.Active);
                            filterWarning=filter.SteamAllowlisted
                                ? L.T("HidHide 白名单包含 Steam，请在 HidHide 中移除 Steam 避免双输入。", "Steam is allowlisted in HidHide. Remove Steam in HidHide Client to prevent double input.")
                                : "";
                        }catch(System.ComponentModel.Win32Exception e) when(filter.Active && e.NativeErrorCode==32){
                            filterWarning=L.T("HidHide 正忙，等待重新核验。","HidHide is busy; re-verifying soon.");
                        }catch(Exception e){
                            filter.Release(cycleOnRelease: false);
                            btPacer?.SetHidHideActive(false);
                            filterWarning=L.T("未接管 · ","Not cloaked · ")+e.Message;
                        }
                    }
                    if(open && virtualDanglingClear)GuideSwitch.Open();
                    byte hybridMouse=0;
                    bool hybridKeyOk=true;
                    if(!suppressVirtualShortcuts && p.HasHybridKeys)
                    {
                        nextVirtualKeyRetry = 0;
                        hybridKeyOk = hybridKeys.SubmitCodes(mapper.ActiveKeyCodes, allowKeys: !suppressVirtualKb, allowMouseButtons: true, out hybridMouse);
                        if (!hybridKeyOk && wallNow - lastHybridKeyFailLog >= 5000)
                        {
                            lastHybridKeyFailLog = wallNow;
                            Log.Write("快捷键发送被系统拦截（目标窗口可能高于当前权限）");
                        }
                    }
                    else if (hybridKeys.HasHeldKeys)
                    {
                        hybridKeyOk = TryResetPendingKey(hybridKeys, wallNow, ref nextVirtualKeyRetry);
                    }
                    else
                    {
                        hybridKeys.Reset();
                    }
                    bool allowVirtualMouse = !suppressVirtualShortcuts && hybridKeyOk;
                    byte combinedMouse = allowVirtualMouse ? (byte)(mapped.MouseButtons | hybridMouse) : (byte)0;
                    bool hasMouseEvent = allowVirtualMouse && (mapped.DX!=0 || mapped.DY!=0 || mapped.WheelY!=0 || mapped.WheelX!=0 || combinedMouse!=0);
                    if(allowVirtualMouse)
                    {
                        nextVirtualMouseRetry = 0;
                        mouse.Submit(mapped.DX,mapped.DY,mapped.WheelY,mapped.WheelX,combinedMouse);
                    }
                    else if (mouse.HasButtons)
                    {
                        TryResetPendingMouse(mouse, wallNow, ref nextVirtualMouseRetry);
                    }
                    ObserveInput?.Invoke(new(guarded,p.Mode,sent,touch,open,Received:received,
                        Submitted:open || hasMouseEvent?DateTimeOffset.UtcNow:submitted,
                        HoldStarted:bar?0:mapper.HoldStarted));
                    bool nativePassthroughNow=btPacer!=null || direct02Active;
                    bool isTestPulse = wallNow < Interlocked.Read(ref PulseUntil);
                    // In native DS5 passthrough mode, DualFusion's Write() only owns UI test pulses (or Rumble=0 stop);
                    // never replay stale target.Motors after a test pulse finishes.
                    int next = isTestPulse ? Volatile.Read(ref pulseMotors) : (nativePassthroughNow ? 0 : target.Motors);
                    if(p.Rumble==0)next=0;
                    bool wantLoadTest=wallNow<Interlocked.Read(ref TriggerLoadTestUntil);
                    bool loadChanged=wantLoadTest!=loadTestActive;
                    if(loadChanged)loadTestActive=wantLoadTest;
                    var impReq=pendingImpulseTest;
                    var (wantImpulseTest, impulseTestChanged, nextImpRev) = EvaluateImpulseRequest(
                        impReq, p.Xbox, wantLoadTest, currentXboxGen, wallNow, impulseTestActive, lastImpulseTestRev);
                    if(impReq!=null && (impReq.OwnerGeneration!=currentXboxGen || wallNow>=impReq.UntilMs || !p.Xbox))
                        Interlocked.CompareExchange(ref pendingImpulseTest,null,impReq);
                    if(impulseTestChanged){
                        impulseTestActive=wantImpulseTest;
                        lastImpulseTestRev=nextImpRev;
                    }
                    var fbProfile=wantLoadTest?p with{Adaptive=Reports.LoadTestTriggers}:p;
                    bool useImpulse = !wantLoadTest && p.Xbox && (wantImpulseTest || (target is IImpulseTarget && !p.HasResistance && p.XboxImpulseTriggers && p.ImpulseStrength > 0));
                    if (useImpulse)
                    {
                        int rawImpL, rawImpR, impStrength;
                        if (wantImpulseTest)
                        {
                            rawImpL = impReq!.LeftPct;
                            rawImpR = impReq.RightPct;
                            impStrength = impReq.StrengthPct >= 0 ? impReq.StrengthPct : p.ImpulseStrength;
                        }
                        else
                        {
                            (rawImpL, rawImpR) = ((IImpulseTarget)target!).GetImpulseTriggers(wallNow);
                            impStrength = p.ImpulseStrength;
                        }
                        int qL = rawImpL <= 2 ? 0 : Math.Min(100, ((rawImpL + 2) / 4) * 4);
                        int qR = rawImpR <= 2 ? 0 : Math.Min(100, ((rawImpR + 2) / 4) * 4);
                        if (qL != lastImpL || qR != lastImpR || impulseTestChanged)
                        {
                            lastImpL = qL;
                            lastImpR = qR;
                            pendingImpulse = true;
                        }
                        if ((lastImpL > 0 || lastImpR > 0) && impStrength > 0)
                        {
                            var impPair = XboxOneGip.BuildImpulseTriggerPair(lastImpL, lastImpR, impStrength);
                            if (impPair != null) fbProfile = fbProfile with { Resistance = 0, Adaptive = impPair };
                        }
                    }
                    else if (lastImpL > 0 || lastImpR > 0 || hwImpulseActive || (p.Xbox && impulseTestChanged))
                    {
                        lastImpL = 0;
                        lastImpR = 0;
                        pendingImpulse = true;
                    }
                    bool fbChange=change || pendingFeedback || loadChanged || (!nativePassthroughNow && p.Xbox && impulseTestChanged);
                    bool deferDirect02ForLightReset = ShouldDeferPlayerLedDisableHandoff(lit, fbProfile.Light);
                    if (direct02Active &&
                        NeedsPlayerLedDisableHandoff(fbProfile.PlayerLedBattery, playerLedCtrl.OwnsHardware, direct02SuppressedGamePlayerLed) &&
                        !deferDirect02ForLightReset && !playerLedCtrl.IsInCooldown(wallNow))
                    {
                        bool d02Committed;
                        int restoredMask;
                        lock (direct02Gate)
                        {
                            d02Committed = TryQueueDirect02PlayerLedRestoreLocked(
                                direct02Pending, ref direct02HasPending, direct02LastGamePlayerLeds,
                                allowNonZeroRestore: btLightbarInitDone, out restoredMask, out bool injected);
                            if (injected) { direct02Retries = 0; direct02RetryExhaustedLogged = false; }
                        }
                        if (d02Committed)
                        {
                            direct02SuppressedGamePlayerLed = false;
                            playerLedCtrl.MarkWritten(restoredMask, whileEnabled: false);
                            playerLedTouched = true;
                        }
                    }
                    FlushDirect02(now, fbProfile, wantLoadTest, isTestPulse);
                    if (direct02PlayerLedDropped)
                    {
                        direct02PlayerLedDropped = false;
                        playerLedCtrl.InvalidateOnDeliveryDrop(wallNow, fbProfile.PlayerLedBattery, rearmDisableRestore: playerLedTouched);
                    }
                    int minFbGap=bt?16:6;
                    if(fbChange || now-feedback>=minFbGap){
                        bool nativePassthrough=btPacer!=null || direct02Active;
                        bool passthroughSuppressedGameLed = btPacer != null ? btPacer.HasSuppressedGamePlayerLed : (direct02Active && direct02SuppressedGamePlayerLed);
                        bool needPassthroughDisableHandoff = nativePassthrough &&
                            NeedsPlayerLedDisableHandoff(fbProfile.PlayerLedBattery, playerLedCtrl.OwnsHardware, passthroughSuppressedGameLed);
                        bool needLightbarReleaseForHandoff = nativePassthrough &&
                            NeedsLightbarReleaseForHandoff(lit, fbProfile.Light, fbProfile.PlayerLedBattery, playerLedCtrl.OwnsHardware, passthroughSuppressedGameLed);
                        bool led=(fbChange || needLightbarReleaseForHandoff) && (fbProfile.Light!=0 || lit);
                        // In native DS5/DSE passthrough mode (BT composite or wired USB HIDMaestro), game adaptive triggers
                        // flow directly via 0x02 passthrough; only write DualFusion triggers when manual override/load test
                        // is active or just disabled (resist==true).
                        bool triggers=nativePassthrough
                            ? fbChange && (fbProfile.HasResistance || fbProfile.Adaptive!=null || resist || loadChanged)
                            : (fbChange && (fbProfile.HasResistance || resist || fbProfile.Adaptive!=null || loadChanged || (p.Xbox && impulseTestChanged))) || pendingImpulse;
                        bool zeroRumbleNow=fbChange && fbProfile.Rumble==0 && direct02TouchedMotors;
                        // In native passthrough mode, game rumble flows via 0x02 passthrough; only write DualFusion rumble
                        // for UI rumble tests or when user slides Rumble to 0% to immediately silence active motors.
                        bool vib=nativePassthrough
                            ? ((isTestPulse || motors!=0 || zeroRumbleNow) && (motors!=next || (next!=0 && now-feedback>200) || zeroRumbleNow))
                            : (motors!=next || (next!=0 && (fbChange || now-feedback>200)));
                        int desiredLed = Volatile.Read(ref desiredMicLed);
                        bool sendMicLed = (!bt || btPacer!=null) && pendingMicLed && desiredLed >= 0;
                        bool deferForLightReset = ShouldDeferPlayerLedDisableHandoff(lit, fbProfile.Light);
                        if (btPacer != null)
                        {
                            int curDropGen = btPacer.PlayerLedDropGen;
                            if (curDropGen != seenPlayerLedDropGen)
                            {
                                seenPlayerLedDropGen = curDropGen;
                                playerLedCtrl.InvalidateOnDeliveryDrop(wallNow, fbProfile.PlayerLedBattery, rearmDisableRestore: playerLedTouched);
                            }
                            if (NeedsPlayerLedDisableHandoff(fbProfile.PlayerLedBattery, playerLedCtrl.OwnsHardware, btPacer.HasSuppressedGamePlayerLed) &&
                                !deferForLightReset && !playerLedCtrl.IsInCooldown(wallNow) &&
                                btPacer.TryDisablePlayerLedOverrideAndRestore(allowNonZeroRestore: btLightbarInitDone, out int restored))
                            {
                                playerLedCtrl.MarkWritten(restored, whileEnabled: false);
                                playerLedTouched = true;
                                btPlayerLedOverrideActive = false;
                            }
                            bool btHoldPlayerLedOverride = fbProfile.PlayerLedBattery || playerLedCtrl.OwnsHardware || btPacer.HasSuppressedGamePlayerLed;
                            if (ShouldRefreshBtPacerConfig(pendingMicLed, change, loadChanged, btHoldPlayerLedOverride, btPlayerLedOverrideActive))
                            {
                                btPacer.UpdateConfig(p, filter.Active, desiredLed == 1,
                                    overrideTriggers: fbProfile.HasResistance || fbProfile.Adaptive != null || wantLoadTest,
                                    overrideLight: fbProfile.Light != 0,
                                    suppressGameMicLed: desiredLed >= 0,
                                    overridePlayerLeds: btHoldPlayerLedOverride);
                                btPlayerLedOverrideActive = btHoldPlayerLedOverride;
                            }
                        }
                        // Re-evaluate post-handoff eligibility in case btPacer just completed restore on this tick.
                        passthroughSuppressedGameLed = btPacer != null ? btPacer.HasSuppressedGamePlayerLed : (direct02Active && direct02SuppressedGamePlayerLed);
                        needPassthroughDisableHandoff = nativePassthrough &&
                            NeedsPlayerLedDisableHandoff(fbProfile.PlayerLedBattery, playerLedCtrl.OwnsHardware, passthroughSuppressedGameLed);
                        bool hasPendingNonZeroRestore = btPacer != null
                            ? btPacer.LastGamePlayerLeds > 0
                            : (direct02Active && Volatile.Read(ref direct02LastGamePlayerLeds) > 0);
                        // In passthrough modes (btPacer / direct02), atomic disable restore is exclusively owned by
                        // DisablePlayerLedOverrideAndRestore / QueueDirect02PlayerLedRestoreLocked so Write() never
                        // clobbers a cached/newer game player LED mask during simultaneous Light->Default teardown.
                        bool passthroughOwnsDisable = !fbProfile.PlayerLedBattery && (btPacer != null || direct02Active);
                        int desiredPlayerLed = passthroughOwnsDisable
                            ? -1
                            : playerLedCtrl.Evaluate(
                                fbProfile.PlayerLedBattery, devGen,
                                lastStableBat ?? -1, lastStableChg ?? false, lastBatFull,
                                wallNow, restoreMaskOnDisable: 0);
                        // Per Linux hid-playstation.c & SDL3 SDL_hidapi_ps5.c: once BT startup LED animation completes
                        // (sensor_timestamp >= 10,200,000 ticks ~= 3.4s, or fallback after 3.5s), send one-shot LIGHT_OUT (0x02)
                        // as its own packet BEFORE sending custom RGB colors or player LEDs (including deferred non-zero
                        // disable restores) on Bluetooth so firmware never ignores them.
                        // When btPacer is active, wait until btPacer physically succeeds writing standalone LIGHT_OUT before sending LEDs.
                        bool awaitingBtLightbarInit = false;
                        bool wantPlayerLedEnable = fbProfile.PlayerLedBattery && desiredPlayerLed >= 0;
                        bool wantBtInitForDisableRestore = needPassthroughDisableHandoff && hasPendingNonZeroRestore;
                        if (!btLightbarInitDone && (fbProfile.Light != 0 || wantPlayerLedEnable || wantBtInitForDisableRestore))
                        {
                            bool startupReady = !f.Full || f.SensorTimestamp >= 10_200_000u || now >= 3500;
                            if (btPacer != null)
                            {
                                if (!startupReady)
                                {
                                    if (fbProfile.Light != 0) led = false;
                                    desiredPlayerLed = -1;
                                }
                                else if (btPacer.IsLightbarInitSent)
                                {
                                    btLightbarInitDone = true;
                                    pendingFeedback = true;
                                    if (fbProfile.Light != 0) led = true;
                                }
                                else
                                {
                                    btPacer.RequestLightbarInit();
                                    awaitingBtLightbarInit = true;
                                    if (fbProfile.Light != 0) led = false;
                                    desiredPlayerLed = -1;
                                }
                            }
                            else if (ShouldAttemptBtStartupLightbarInit(btLightbarInitDone, fbProfile.Light != 0, wantPlayerLedEnable || wantBtInitForDisableRestore, startupReady, now, btLightbarInitNextRetryMs))
                            {
                                try
                                {
                                    int initLen = Reports.WriteTo(outBuf, bt: true, seq++, fbProfile, 0, light: false, triggers: false, vibration: false, lightbarSetupOut: true);
                                    WriteSessionSync(outBuf, initLen);
                                    btLightbarInitDone = true;
                                    btLightbarInitNextRetryMs = 0;
                                    pendingFeedback = true;
                                    if (fbProfile.Light != 0) led = true;
                                }
                                catch
                                {
                                    btLightbarInitNextRetryMs = now + 1000;
                                    if (fbProfile.Light != 0) led = false;
                                    desiredPlayerLed = -1;
                                }
                            }
                            else
                            {
                                if (fbProfile.Light != 0) led = false;
                                desiredPlayerLed = -1;
                            }
                        }
                        // Never combine RELEASE_LEDS (0x08) with a non-zero player LED mask in the same packet;
                        // let RELEASE_LEDS run alone first and re-apply player LEDs cleanly after RELEASE_LEDS completes.
                        // (BluetoothPacer also structurally enforces this split on wire delivery under backpressure/retries.)
                        int sendPlayerLed = (led && fbProfile.Light == 0 && desiredPlayerLed > 0) ? -1 : desiredPlayerLed;
                        bool sendPlayerLedNow = sendPlayerLed >= 0;
                        if((led || sendPlayerLedNow || triggers || vib || sendMicLed) && (!feedbackError || now-feedback>1000)){
                            bool wroteOk = Write(fbProfile,next,led,triggers,vib,sendMicLed,desiredLed==1,sendPlayerLed);
                            if(wroteOk){
                                if(sendPlayerLedNow){
                                    playerLedCtrl.MarkWritten(sendPlayerLed,fbProfile.PlayerLedBattery);
                                    if(sendPlayerLed != 0) playerLedTouched = true;
                                    else if(!fbProfile.PlayerLedBattery) playerLedTouched = false;
                                }
                                if(led && fbProfile.Light==0 && (fbProfile.PlayerLedBattery || desiredPlayerLed > 0))playerLedCtrl.InvalidateAfterLedReset(wallNow);
                                if(zeroRumbleNow)direct02TouchedMotors=false;
                                if(triggers){
                                    hwImpulseActive = useImpulse && (lastImpL > 0 || lastImpR > 0);
                                    pendingImpulse = false;
                                }
                                bool needPostReleaseHandoff = led && fbProfile.Light == 0 &&
                                    NeedsPlayerLedDisableHandoff(fbProfile.PlayerLedBattery, playerLedCtrl.OwnsHardware,
                                        btPacer != null ? btPacer.HasSuppressedGamePlayerLed : (direct02Active && direct02SuppressedGamePlayerLed));
                                pendingFeedback=awaitingBtLightbarInit || needPostReleaseHandoff;
                                pendingMicLed=false;
                            }else{
                                if(sendPlayerLedNow)playerLedCtrl.MarkWriteFailed(wallNow);
                                if(needLightbarReleaseForHandoff)pendingFeedback=true;
                            }
                            feedback=now;
                        }else if(awaitingBtLightbarInit || needLightbarReleaseForHandoff){
                            pendingFeedback=true;
                            if(awaitingBtLightbarInit)feedback=now;
                        }else if(!led && !sendPlayerLedNow && !triggers && !vib && !sendMicLed && !wantBtInitForDisableRestore){
                            pendingFeedback=false;
                        }
                    }
                }else{
                    if (hybridKeys.HasHeldKeys) TryResetPendingKey(hybridKeys, wallNow, ref nextVirtualKeyRetry);
                    if (mouse.HasButtons) TryResetPendingMouse(mouse, wallNow, ref nextVirtualMouseRetry);
                    ServiceExpiredPhysicalEffects(wallNow);
                    if(rxQpc!=0)
                    {
                        if (fromOverlay && overlayFrames.Count > 1)
                        {
                            for (int oi = 0; oi < overlayFrames.Count; oi++)
                            {
                                var of = sessionCal.Valid ? sessionCal.Apply(overlayFrames[oi]) : overlayFrames[oi];
                                Telemetry.Record(of, rxQpc, 0, isBatchInterior: oi > 0, deviceGeneration: devGen);
                            }
                        }
                        else
                        {
                            Telemetry.Record(f,rxQpc,0,deviceGeneration:devGen);
                        }
                    }
                    ObserveInput?.Invoke(new(guarded,Received:received));
                }
                if (bt && target != null)
                {
                    long kaNowMs = Environment.TickCount64;
                    bool kaStartupReady = btLightbarInitDone || clock.ElapsedMilliseconds >= 3500;
                    btAntiSniff.UpdateTelemetryProbe(TelemetryRequested, rate > 0 && rate < BtAntiSniffPolicy.SniffWakeThresholdHz, kaNowMs);
                    long diagGenSnap = Volatile.Read(ref diagnosticsAntiSniffGen);
                    bool diagSnap = diagnosticsRequested;
                    long diagGenConfirm = Volatile.Read(ref diagnosticsAntiSniffGen);
                    if (diagGenConfirm != diagGenSnap)
                    {
                        diagSnap = diagnosticsRequested;
                        diagGenSnap = diagGenConfirm;
                    }
                    long kaBaseUntilMs = btAntiSniff.ComputeActiveUntilMs(BtAntiSniffEnabled, false, kaNowMs);
                    long kaUntilMs = btAntiSniff.ComputeActiveUntilMs(BtAntiSniffEnabled, diagSnap, kaNowMs);
                    if (btPacer != null)
                    {
                        btPacer.NotifyAntiSniffHint(
                            BtAntiSniffEnabled,
                            f.Full ? kaUntilMs : 0,
                            kaStartupReady,
                            rate,
                            f.Full ? kaBaseUntilMs : 0,
                            diagSnap ? diagGenSnap : 0);
                    }
                    else
                    {
                        if (stream.TryDrainBtStreamingCompletions(out var polledKa, out _))
                        {
                            btAntiSniff.ApplyCompletions(in polledKa, kaNowMs, out int polledOk, out _);
                            if (polledOk > 0) Interlocked.Add(ref btKeepAliveSent, polledOk);
                        }
                        bool direct02PendingNow = false;
                        if (direct02Active)
                        {
                            lock (direct02Gate) direct02PendingNow = direct02HasPending || direct02RestoreHapticsRequested;
                        }
                        bool classicRumbleInhibited = motors != 0 || btDirectRumbleLatched || direct02TouchedMotors ||
                            direct02PendingNow || kaNowMs < Interlocked.Read(ref PulseUntil);
                        if (btAntiSniff.ShouldSend(BtAntiSniffEnabled, true, f.Full, kaStartupReady, classicRumbleInhibited, kaUntilMs, rate, kaNowMs))
                        {
                            int kaLen = Reports.WriteBtKeepAlive31(kaBuf, seq);
                            var kaRes = stream.TryWriteBtKeepAliveNonBlocking(kaBuf, kaLen, out var kaComp);
                            long afterKaMs = Environment.TickCount64;
                            if (kaComp.HasAny)
                            {
                                btAntiSniff.ApplyCompletions(in kaComp, afterKaMs, out int okCnt, out _);
                                if (okCnt > 0) Interlocked.Add(ref btKeepAliveSent, okCnt);
                            }
                            if (kaRes == InputStream.BtStreamWriteResult.Queued)
                            {
                                seq++;
                                btAntiSniff.RecordOutboundWrite(afterKaMs);
                            }
                            else if (kaRes == InputStream.BtStreamWriteResult.PoolFull)
                            {
                                btAntiSniff.RecordOutboundWrite(afterKaMs);
                            }
                            else if (kaRes == InputStream.BtStreamWriteResult.FallbackSync)
                            {
                                stream.TryScheduleBtAsyncPoolRecovery();
                                btAntiSniff.RecordKeepAliveFailure(afterKaMs);
                            }
                            else if (kaRes == InputStream.BtStreamWriteResult.Failed)
                            {
                                btAntiSniff.RecordKeepAliveFailure(afterKaMs);
                            }
                        }
                    }
                }
                bool wantUiRate = TelemetryRequested || DiagnosticsRequested;
                if (wantUiRate)
                {
                    int rxFrameCount = fromOverlay && overlayFrames.Count > 1 ? overlayFrames.Count : 1;
                    count += rxFrameCount;
                    if (now - start >= 1000) { rate = (int)Math.Round(count * 1000d / (now - start)); count = 0; start = now; }
                }
                else if (count != 0 || rate != 0)
                {
                    count = 0; rate = 0; start = now;
                }
                int uiInterval = wantUiRate ? 32 : 500;
                if (now - ui >= uiInterval)
                {
                    string modeTag = target is XboxOneGip ? "Xbox One" : p.ModeName;
                    string note = target == null ? L.T("转换未就绪", "Output not ready") :
                        calEnd > 0 ? L.T("正在校准，请保持静止", "Calibrating — hold still") : modeTag + (bar ? " · Game Bar" : filter.Active ? L.T(" · 全局接管", " · Cloaked") : !f.Full ? L.T(" · 基础报告", " · Basic Report") : stream.Locked ? L.T(" · 独占", " · Exclusive") : L.T(" · 已连接", " · Connected"));
                    Current = new(model, note, guarded, mapped, rate, target != null && p.Xbox, p.Title, EffectiveWarning(), target == null ? OutputMode.Direct : p.Mode, filter.Active, touch)
                    {
                        OverlayInput = fromOverlay,
                        DeviceGeneration = devGen,
                        DevicePath = devPath,
                        FilterWarning = filterWarning,
                        XboxOneGipActive = target is XboxOneGip,
                        XboxOneGipFallback = p.Xbox && p.XboxImpulseTriggers && gipFailedPersistent && target is Xbox,
                        ActiveImpulseStrength = p.ImpulseStrength,
                        ActiveHasCustomResistance = p.HasResistance,
                        ActiveProfileKey = p.RuntimeKey,
                        StabilizedBattery = lastStableBat,
                        StabilizedCharging = lastStableChg,
                        ChargeEta = lastChargeEta
                    };
                    ui = now;
                }
            }
        }finally{if(DiagnosticsRequested)Telemetry.Reset();if(pendingVirtualShortcutSuppress || mapper.HasSuppressedShortcuts)Volatile.Write(ref pendingRecoverySuppress,1);Interlocked.Exchange(ref PulseUntil,0);pendingImpulseTest=null;Interlocked.Exchange(ref activeXboxSessionGen,0);activeImpulseTarget=null;hybridKeys.Reset();mouse.Reset();CaptureDanglingInputs(hybridKeys,mouse);Reset();unjoinedPacers=sessionUnjoinedPacers;}
    }
}

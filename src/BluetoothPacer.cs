using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using HIDMaestro;
using Microsoft.Win32.SafeHandles;

namespace DualFusion;

readonly record struct BtDebugSnapshot(
    bool Active,
    bool IsOpusAvailable,
    string OpusVersion,
    int BtWriteLen,
    int MaxOutLen,
    bool VoiceCoilActive,
    bool AudioStreaming,
    bool MicDuplexActive,
    bool AllowBtMic,
    bool MicStreaming,
    long Hid02Count,
    string LastHid02,
    long AudioChunks,
    int AudioChannels,
    int HapticPeakPct,
    int AudioPeakPct,
    long MicPackets,
    long MicDecoded,
    int MicPeakPct,
    string MicInfo,
    long Packets31,
    long Packets32,
    long Packets36,
    long WriteErrors,
    string LastWriteError,
    long AudioUnderruns = 0,
    long AudioTrims = 0,
    long WriteDrops = 0,
    int RingLevelMs = 0,
    bool AsyncWritePoolActive = false,
    long Packets39 = 0,
    long PacketsKeepAlive = 0);

// Bounded, rate-limited retry state machine for Bluetooth Feature Report 0x05 (0x01 -> 0x31 enhanced input).
// Prevents a transient connect-time GetFeature(0x05) failure from stranding the controller on Basic 0x01 (~30-60 Hz).
internal struct BtEnhancedReportRetry
{
    public const int MaxRetries = 3;
    public const long FirstRetryDelayMs = 500;
    public const long SecondRetryDelayMs = 1_500;
    public const long ThirdRetryDelayMs = 3_000;

    int attempts;
    long nextRetryMs;
    bool armed;
    long totalRetries;

    public readonly int Attempts => attempts;
    public readonly long TotalRetries => totalRetries;

    public void Reset()
    {
        attempts = 0;
        nextRetryMs = 0;
        armed = false;
    }

    public void OnFullReportObserved()
    {
        attempts = 0;
        nextRetryMs = 0;
        armed = false;
    }

    public bool IsRetryDue(bool isBluetooth, bool frameFull, long nowMs)
    {
        if (!isBluetooth) return false;
        if (frameFull)
        {
            OnFullReportObserved();
            return false;
        }
        if (attempts >= MaxRetries) return false;
        if (!armed)
        {
            armed = true;
            nextRetryMs = nowMs + FirstRetryDelayMs;
            return false;
        }
        return nowMs >= nextRetryMs;
    }

    public void RecordRetryStarted(long nowMs)
    {
        attempts++;
        totalRetries++;
        long delay = attempts switch
        {
            1 => SecondRetryDelayMs,
            2 => ThirdRetryDelayMs,
            _ => ThirdRetryDelayMs
        };
        nextRetryMs = nowMs + delay;
    }

    public bool ShouldRetry(bool isBluetooth, bool frameFull, long nowMs)
    {
        if (!IsRetryDue(isBluetooth, frameFull, nowMs)) return false;
        RecordRetryStarted(nowMs);
        return true;
    }
}

// Activity-gated Bluetooth Anti-Sniff keepalive policy:
// - Keeps Classic BT HID ACL out of ~30 ms (33.3 Hz) Sniff Mode during active play by sending zero-flag 0x31
//   packets only when no real outbound traffic (rumble/haptics/audio/state) was sent within the cadence window
//   and no classic rumble / actuator ownership transition is active.
// - Completely silent after ActivityHoldoverMs (5 s) of inactivity (and low-rate QuickFlyout probe is strictly
//   capped to a one-shot LowRateProbeBudgetMs budget; only Hardware Test diagnostics stay active while open).
// - Backs off cleanly for 2000 ms on any sync or async KeepAliveFailed completion without polluting writeErrors
//   or audio/haptics backoff streaks.
internal struct BtAntiSniffPolicy
{
    public const long ActivityHoldoverMs = 5_000;
    public const long LowRateProbeBudgetMs = 3_000;
    public const long DiagnosticsLeaseMs = 2_500;      // Strictly > FailureBackoffMs (2000 ms) so backoff expiry wakes cleanly
    public const long ActiveKeepAliveIntervalMs = 250; // 4 Hz gentle maintenance while active
    public const long SniffWakeIntervalMs = 100;       // 10 Hz nudge when measured rate is stuck < 80 Hz
    public const int SniffWakeThresholdHz = 80;
    public const long FailureBackoffMs = 2_000;

    long lastUserActivityMs;
    long lastOutboundWriteMs;
    long backoffUntilMs;
    long sentCount;
    bool probeSessionUsed;
    long probeUntilMs;

    public readonly long SentCount => sentCount;
    public readonly long LastOutboundWriteMs => lastOutboundWriteMs;
    public readonly long BackoffUntilMs => backoffUntilMs;

    public void Reset() => this = default;

    public void RecordUserActivity(long nowMs) => lastUserActivityMs = nowMs;

    public void RecordOutboundWrite(long nowMs)
    {
        if (nowMs > lastOutboundWriteMs) lastOutboundWriteMs = nowMs;
    }

    public void RecordKeepAliveSent(long nowMs)
    {
        if (nowMs > lastOutboundWriteMs) lastOutboundWriteMs = nowMs;
        sentCount++;
    }

    public void RecordKeepAliveFailure(long nowMs) => backoffUntilMs = nowMs + FailureBackoffMs;

    // One-shot bounded low-rate probe budget per TelemetryRequested open window (never self-renews while idle).
    public void UpdateTelemetryProbe(bool telemetryRequested, bool lowRate, long nowMs)
    {
        if (!telemetryRequested)
        {
            probeSessionUsed = false;
            probeUntilMs = 0;
            return;
        }
        if (lowRate && !probeSessionUsed)
        {
            probeSessionUsed = true;
            probeUntilMs = nowMs + LowRateProbeBudgetMs;
        }
    }

    // Computes absolute monotonic expiry timestamp (0 = inactive).
    // Hardware Test diagnostics grant a short renewable DiagnosticsLeaseMs (2.5 s > 2.0 s FailureBackoffMs) lease
    // rather than long.MaxValue so closing diagnostics or a stalled UI can never leave keepalives active indefinitely.
    public readonly long ComputeActiveUntilMs(bool enabled, bool diagnosticsActive, long nowMs)
    {
        if (!enabled) return 0;
        long inputUntil = lastUserActivityMs > 0 && nowMs >= lastUserActivityMs && (nowMs - lastUserActivityMs) < ActivityHoldoverMs
            ? lastUserActivityMs + ActivityHoldoverMs
            : 0;
        long probeUntil = probeSessionUsed && probeUntilMs > nowMs ? probeUntilMs : 0;
        long baseUntil = Math.Max(inputUntil, probeUntil);
        if (!diagnosticsActive) return baseUntil;
        long diagUntil = nowMs + DiagnosticsLeaseMs;
        return Math.Max(baseUntil, diagUntil);
    }

    public readonly long CurrentIntervalMs(int measuredHz) =>
        measuredHz > 0 && measuredHz < SniffWakeThresholdHz ? SniffWakeIntervalMs : ActiveKeepAliveIntervalMs;

    public readonly bool ShouldSend(
        bool enabled,
        bool isBluetooth,
        bool frameFull,
        bool startupReady,
        bool classicRumbleActive,
        long activeUntilMs,
        int measuredHz,
        long nowMs)
    {
        if (!enabled || !isBluetooth || !frameFull || !startupReady || classicRumbleActive)
            return false;
        if (activeUntilMs <= 0 || nowMs >= activeUntilMs)
            return false;
        if (nowMs < backoffUntilMs)
            return false;
        long interval = CurrentIntervalMs(measuredHz);
        return lastOutboundWriteMs == 0 || nowMs < lastOutboundWriteMs || (nowMs - lastOutboundWriteMs) >= interval;
    }

    public readonly int NextWakeDelayMs(
        bool enabled,
        bool isBluetooth,
        bool frameFull,
        bool startupReady,
        bool classicRumbleActive,
        long activeUntilMs,
        int measuredHz,
        long nowMs,
        int maxWaitMs)
    {
        if (!enabled || !isBluetooth || !frameFull || !startupReady || classicRumbleActive)
            return maxWaitMs;
        if (activeUntilMs <= 0 || nowMs >= activeUntilMs)
            return maxWaitMs;
        long interval = CurrentIntervalMs(measuredHz);
        long dueAt = lastOutboundWriteMs == 0 ? nowMs : lastOutboundWriteMs + interval;
        if (backoffUntilMs > dueAt) dueAt = backoffUntilMs;
        // If demand is currently active and we are in FailureBackoffMs cooldown, still wake at backoffUntilMs
        // to re-evaluate (ongoing activity or Hardware Test diagnostics may renew activeUntilMs before expiry).
        if (dueAt >= activeUntilMs && !(backoffUntilMs > nowMs && dueAt == backoffUntilMs))
            return maxWaitMs;
        long rem = dueAt - nowMs;
        if (rem <= 1) return 1;
        return rem < maxWaitMs ? (int)rem : maxWaitMs;
    }

    public void ApplyCompletions(in InputStream.BtStreamCompletionBatch batch, long nowMs, out int okCount, out int failCount)
    {
        okCount = 0;
        failCount = 0;
        for (int i = 0; i < batch.Count; i++)
        {
            switch (batch[i])
            {
                case InputStream.BtCompletionKind.KeepAliveOk:
                    okCount++;
                    RecordKeepAliveSent(nowMs);
                    break;
                case InputStream.BtCompletionKind.KeepAliveFailed:
                    failCount++;
                    RecordKeepAliveFailure(nowMs);
                    break;
            }
        }
    }
}

// Single-owner high-priority 10.667 ms (512 / 48000 s) Bluetooth output pacer for Composite DualSense:
// - M3a: Full 47-byte 0x02 -> 0x31 state passthrough (adaptive triggers, RGB lightbar, LEDs, mute LED)
// - M3b: Report 0x32 (142B logical, 547B Windows HID pad) stereo 3 kHz HD voice-coil haptics (~13.3 KB/s)
// - M3c: Report 0x36 (398B logical, 547B Windows HID pad) Opus 48 kHz 160 kbps CBR audio + haptics,
//        with implicit Volume == 0% downgrade to 0x32 haptics-only and 512 -> 480 clock-ratio resampling
// - M3d: On-demand 0xD4 duplex wireless microphone mux (0xFE <-> 0xFF gated by Microphone.IsStreaming + HidHide)
internal sealed class BluetoothPacer : IDisposable
{
    public const int TickInputFrames = 512;      // 10.6667 ms @ 48 kHz
    public const int OpusInputFrames = 480;      // 10.0000 ms @ 48 kHz
    public const int HapticOutFrames = 32;       // 512 / 16 = 32 stereo frames @ 3 kHz (64 bytes)
    public const int AudioPrebufFrames = 1280;   // ~26.7 ms pre-buffer cushion before starting BT audio playback
    public const int AudioTargetCushionFrames = 1024; // ~21.3 ms target post-drain ring cushion
    public const int AudioEmergencyLowWaterFrames = 640; // < 13.3 ms pre-drain: consume 506 (-1.17%) to prevent underrun
    public const int AudioLowWaterFrames = 896;  // < 18.7 ms pre-drain: consume 510 (-0.39%) to rebuild cushion
    public const int AudioHighWaterFrames = 2048; // > 42.7 ms pre-drain: consume 514 (+0.39%) to trim drift
    public const int AudioFastTrimWaterFrames = 2560; // > 53.3 ms pre-drain: consume 518 (+1.17%) to drain backlog 3x faster before hard trim
    public const int AudioHardTrimFrames = 3584; // > 74.7 ms severe stall: trim back to 512 + 1024 cushion (never 0!)
    public const int MaxDriftInputFrames = 518;
    public const double SpeakerHeadroomGain = 0.75; // -2.5 dB nominal speaker headroom (paired with 0 dB hardware preamp to eliminate Class-D clipping)
    public const double SpeakerHpfPole = 0.981;     // 1st-order ~140 Hz HPF @ 45 kHz internal speaker clock (strips sub-bass cone buzz)
    public const int AudioFadeInSamples = 960;   // 20 ms smooth fade-in at 48 kHz on cold stream start / backoff resume
    public const int AudioUnderrunFadeSamples = 96; // 2 ms smooth de-click fade on underrun / trim / mid-stream recovery (zero volume pumping)
    public const int Report32LogicalLen = 142;
    public const int Report33LogicalLen = 206;
    public const int Report36LogicalLen = 398;
    public const int Report39LogicalLen = 547;
    public const int WindowsBtOutputPadLen = 547;
    public const byte DefaultHapticsBufferDepth = 0x20; // ~50 ms controller DSP jitter buffer
    public const byte MinAudioBufferDepth = 0x50;       // 80 frames for smooth Opus speaker/headset playback
    public const byte DefaultAudio39BufferDepth = 0x40; // 64 frames (DS5_Bridge DEFAULT_HAPTICS_BUFFER_LENGTH)
    public const byte MicSubpacketTag = 0xD4;

    [DllImport("avrt.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint AvSetMmThreadCharacteristicsW(string taskName, ref uint taskIndex);

    [DllImport("avrt.dll", SetLastError = true)]
    static extern bool AvRevertMmThreadCharacteristics(nint avrtHandle);

    // Win10 1803+ high-resolution waitable timer (~0.3 ms wake precision, zero busy-spin, zero global timer penalty).
    sealed class HighResTimerWaitHandle : WaitHandle
    {
        const uint CreateWaitableTimerHighResolution = 0x00000002;
        const uint TimerAllAccess = 0x001F0003;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeWaitHandle CreateWaitableTimerExW(nint lpTimerAttributes, string? lpTimerName, uint dwFlags, uint dwDesiredAccess);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetWaitableTimer(SafeWaitHandle hTimer, in long pDueTime, int lPeriod, nint pfnCompletionRoutine, nint lpArgToCompletionRoutine, bool fResume);

        public bool IsHighResolution { get; }

        HighResTimerWaitHandle(SafeWaitHandle handle, bool highRes)
        {
            SafeWaitHandle = handle;
            IsHighResolution = highRes;
        }

        public static HighResTimerWaitHandle? TryCreate()
        {
            try
            {
                var h = CreateWaitableTimerExW(0, null, CreateWaitableTimerHighResolution, TimerAllAccess);
                if (!h.IsInvalid) return new HighResTimerWaitHandle(h, highRes: true);
                h.Dispose();
                var fallback = CreateWaitableTimerExW(0, null, 0, TimerAllAccess);
                if (!fallback.IsInvalid) return new HighResTimerWaitHandle(fallback, highRes: false);
                fallback.Dispose();
            }
            catch { }
            return null;
        }

        public bool ArmRelativeMs(double delayMs)
        {
            long due100ns = -Math.Max(1000L, (long)(delayMs * 10_000.0));
            return SetWaitableTimer(SafeWaitHandle, in due100ns, 0, 0, 0, false);
        }
    }

    readonly InputStream stream;
    readonly HMUsbAudio? usbAudio;
    readonly IOpusFrameEncoder encoder;
    readonly IOpusFrameDecoder decoder;
    readonly bool ownsEncoder;
    readonly bool ownsDecoder;
    readonly int btWriteLen;
    readonly byte[] txBuf;
    readonly short[] micMono480 = new short[OpusInputFrames];
    readonly byte[] micPcmBuf = new byte[OpusInputFrames * 2 * 2]; // up to 480 stereo 16-bit LE frames (1920 bytes)
    readonly Thread pacerThread;
    readonly ManualResetEvent stop = new(false);
    readonly AutoResetEvent wakeEvent = new(false);
    readonly HighResTimerWaitHandle? waitTimer;

    // Coherent SPSC stereo PCM rings (16-bit interleaved L/R, capacity 8192 stereo frames = ~170 ms)
    const int RingFrames = 8192;
    const int RingMask = RingFrames - 1;
    readonly object ringCursorGate = new();
    readonly short[] hapticRing = new short[RingFrames * 2];
    readonly short[] audioRing = new short[RingFrames * 2];
    int hapWrite, hapRead;
    int audWrite, audRead;

    // Losslessly coalesced 47-byte common state mailbox (never drops adaptive triggers when multiple 0x02 arrive in one tick!)
    readonly object stateGate = new();
    readonly byte[] pendingBody47 = new byte[47];
    readonly byte[] tickState47 = new byte[47];
    long lastCosmeticRgbTickMs;
    const long CosmeticRgbMinIntervalMs = 100; // Throttle 50 Hz RGB breathing animations (e.g. ZZZ) to 10 Hz so 0x36 audio never stalls.
    readonly byte[] lastPassthrough47 = new byte[47];
    bool hasLastPassthrough;
    bool hasPendingState;
    int stateRetryCount;
    bool loggedStateRetryExhausted;
    long restoreGen;
    long rumbleGen;
    volatile bool needLightbarInit;
    volatile bool lightbarInitSent;
    long lightbarInitNextRetryMs;
    volatile bool needVoiceCoilInit;
    int hwAudioInvalidateGen;
    volatile bool explicitVoiceCoilRestore;
    volatile bool voiceCoilActive;
    volatile bool hapticsCoilActive;
    volatile bool classicRumbleLatched;
    volatile bool classicRumbleModeLatched;
    volatile bool touchedTriggers;
    volatile bool touchedLight;
    volatile bool disposeJoinTimedOut;
    volatile int cfgRumblePct = 80;
    BtAudioConfigState audioCfg = BtAudioConfigState.CreateDefault();
    volatile bool cfgMicMuted;
    volatile bool cfgAllowBtMic;
    volatile bool cfgHidHideActive;
    volatile bool cfgOverrideTriggers;
    volatile bool cfgOverrideLight;
    volatile bool cfgOverridePlayerLeds;
    volatile bool cfgSuppressGameMicLed;
    volatile int lastGamePlayerLeds = -1;
    volatile bool suppressedGamePlayerLed;
    int playerLedDropGen;
    volatile bool audioStreaming;
    volatile bool micStreaming;
    volatile int hostMicPct = 80;
    volatile bool hostMicMuted;

    // Built-in test generators (runs inside pacer thread so tests bypass game audio & verify BT wire directly)
    volatile int testHapticsTicksLeft;
    volatile int testSpeakerTicksLeft;
    volatile int testTriggerTicksLeft;
    bool testTriggerActive;
    double testPhaseHap, testPhaseAud;

    // 2nd-order Butterworth LPF state (fc = 1150 Hz @ 48 kHz) for stereo HD haptics decimation
    BiquadState lpfL, lpfR;
    IngestResamplerState ingestResampler;
    int ingestStreamGen;

    // Live diagnostics counters (raw values stored lock-free; strings formatted lazily only in GetDebugSnapshot)
    long hid02Count, audioChunks, packets31, packets32, packets39, packetsKeepAlive, writeErrors, micPackets, micDecoded;
    long packets36 = 0;
    long audioUnderruns, audioTrims, writeDrops;
    long lastAnyOutboundWriteMs;
    long lastAudioStreamStopMs;
    internal const long GameAudioStaleTimeoutMs = 3_000;
    readonly object antiSniffGate = new();
    volatile bool cfgAntiSniff = true;
    long antiSniffUntilMs;
    long antiSniffBaseUntilMs;
    long antiSniffRevokedDiagGen;
    volatile bool antiSniffStartupReady;
    volatile int antiSniffMeasuredHz;
    long lastHid02Packed;
    volatile int lastAudioChannels, hapticPeakPct, audioPeakPct, micPeakPct, ringLevelMs;
    volatile int micDiagCh, micDiagRate, micDiagGainPct;
    volatile string lastWriteError = "";
    volatile string micInfoOverride = "";
    int loggedFirstHidOut, loggedFirstAudioOut, loggedFirstWriteErr, loggedFirstMicIn, loggedFirstOther31;
    int seqBt; // Single unified monotonic 4-bit BT output sequence across 0x31 / 0x32 / 0x33 / 0x36!
    int silentTicks;
    volatile bool disposed;

    void SignalWake()
    {
        if (disposed) return;
        try { wakeEvent.Set(); } catch { }
    }

    static string FormatPackedHid02(long packed)
    {
        if (packed == 0) return "--";
        byte f0 = (byte)(packed & 0xFF);
        byte rTrig = (byte)((packed >> 8) & 0xFF);
        byte lTrig = (byte)((packed >> 16) & 0xFF);
        byte m0 = (byte)((packed >> 24) & 0xFF);
        byte m1 = (byte)((packed >> 32) & 0xFF);
        return $"f0=0x{f0:X2} R={rTrig:X2} L={lTrig:X2} m={m0},{m1}";
    }

    string FormatMicInfo()
    {
        string ov = micInfoOverride;
        if (ov.Length > 0) return ov;
        int ch = micDiagCh;
        return ch > 0 ? $"{ch}ch {micDiagRate}Hz · gain={micDiagGainPct}%" : "--";
    }

    public bool IsOpusAvailable => encoder.IsAvailable;
    public bool IsAudioStreaming => audioStreaming;
    public bool IsMicDuplexActive => cfgAllowBtMic && cfgHidHideActive && micStreaming;
    public bool HasActiveClassicRumble => classicRumbleLatched;
    public bool HasTouchedTriggers => touchedTriggers;
    public bool HasTouchedLight => touchedLight;
    public int LastGamePlayerLeds => lastGamePlayerLeds;
    public bool HasSuppressedGamePlayerLed => suppressedGamePlayerLed;
    public int PlayerLedDropGen => Volatile.Read(ref playerLedDropGen);
    public bool DisposeJoinTimedOut => disposeJoinTimedOut;
    internal bool IsWorkerExited => !pacerThread.IsAlive;
    public bool IsLightbarInitSent => lightbarInitSent;
    public void RequestLightbarInit()
    {
        bool wake = false;
        lock (stateGate)
        {
            if (lightbarInitSent) return;
            if (!needLightbarInit)
            {
                needLightbarInit = true;
                wake = true;
            }
            else if (Environment.TickCount64 >= Volatile.Read(ref lightbarInitNextRetryMs))
            {
                wake = true;
            }
        }
        if (wake) SignalWake();
    }
    public void SetHidHideActive(bool active)
    {
        bool prev = cfgHidHideActive;
        cfgHidHideActive = active;
        if (active && !prev && cfgAllowBtMic && micStreaming)
        {
            needVoiceCoilInit = true;
            SignalWake();
        }
    }
    public long Packets31Sent => Interlocked.Read(ref packets31);
    public long Packets32Sent => Interlocked.Read(ref packets32);
    public long Packets36Sent => Interlocked.Read(ref packets36);
    public long Packets39Sent => Interlocked.Read(ref packets39);
    public long PacketsKeepAliveSent => Interlocked.Read(ref packetsKeepAlive);

    // Linearized hint from Engine input loop carrying an absolute monotonic expiry timestamp (antiSniffUntilMs),
    // the non-diagnostic remaining activity/probe deadline (baseUntilMs), and the captured diagnosticsGen so
    // stale diagnostic leases sampled before RevokeDiagnosticsAntiSniffLease() can never resurrect keepalives.
    // Wakes the pacer ONLY on rising edge (inactive -> active) so high-rate input loops incur zero wake overhead.
    public void NotifyAntiSniffHint(
        bool enabled,
        long activeUntilMs,
        bool startupReady,
        int measuredHz,
        long baseUntilMs = -1,
        long diagnosticsGen = 0)
    {
        long nowMs = Environment.TickCount64;
        bool wake = false;
        lock (antiSniffGate)
        {
            long prevUntil = Interlocked.Read(ref antiSniffUntilMs);
            bool prevActive = cfgAntiSniff && antiSniffStartupReady && prevUntil > nowMs;
            cfgAntiSniff = enabled;
            antiSniffStartupReady = startupReady;
            antiSniffMeasuredHz = measuredHz;
            long effectiveBase = !enabled ? 0 : (baseUntilMs >= 0 ? Math.Min(baseUntilMs, activeUntilMs) : activeUntilMs);
            bool staleDiag = diagnosticsGen > 0 && diagnosticsGen <= antiSniffRevokedDiagGen;
            long storedUntil = !enabled ? 0 : (staleDiag ? effectiveBase : activeUntilMs);
            Interlocked.Exchange(ref antiSniffBaseUntilMs, effectiveBase);
            Interlocked.Exchange(ref antiSniffUntilMs, storedUntil);
            bool nowActive = enabled && startupReady && storedUntil > nowMs;
            wake = nowActive && !prevActive;
        }
        if (wake) SignalWake();
    }

    // Immediately revokes any active Hardware Test diagnostics keepalive lease and advances the revoked generation
    // barrier so an in-flight input-thread hint captured before close cannot resurrect the lease, while preserving
    // any remaining normal user-activity / QuickFlyout-probe holdover.
    public void RevokeDiagnosticsAntiSniffLease(long revokedDiagGen = 0)
    {
        lock (antiSniffGate)
        {
            if (revokedDiagGen > 0)
            {
                if (revokedDiagGen > antiSniffRevokedDiagGen)
                    antiSniffRevokedDiagGen = revokedDiagGen;
            }
            else
            {
                antiSniffRevokedDiagGen++;
            }
            long baseUntil = Interlocked.Read(ref antiSniffBaseUntilMs);
            Interlocked.Exchange(ref antiSniffUntilMs, cfgAntiSniff ? baseUntil : 0);
        }
    }

    public BluetoothPacer(InputStream outputStream, HMUsbAudio? audio, IOpusFrameEncoder? customEncoder = null, IOpusFrameDecoder? customDecoder = null)
    {
        stream = outputStream;
        stream.PrewarmBtAsyncPool();
        usbAudio = audio;
        ownsEncoder = customEncoder == null;
        ownsDecoder = customDecoder == null;
        IOpusFrameEncoder? createdEnc = null;
        IOpusFrameDecoder? createdDec = null;
        HighResTimerWaitHandle? createdTimer = null;
        bool subOutFrames = false, subOutStream = false, subMicStream = false, subCtrl = false;
        try
        {
            createdEnc = customEncoder ?? new NativeOpusEncoder(160000, complexity: 4);
            encoder = createdEnc;
            createdDec = customDecoder ?? new NativeOpusDecoder();
            decoder = createdDec;
            btWriteLen = Math.Max(WindowsBtOutputPadLen, stream.MaxOutputReportLength);
            txBuf = new byte[btWriteLen];
            createdTimer = HighResTimerWaitHandle.TryCreate();
            waitTimer = createdTimer;

            if (usbAudio?.Output != null)
            {
                audioStreaming = usbAudio.Output.IsStreaming;
                usbAudio.Output.FramesReceived += OnUsbAudioFrames;
                subOutFrames = true;
                usbAudio.Output.StreamingChanged += OnOutputStreamingChanged;
                subOutStream = true;
            }
            if (usbAudio?.Microphone != null)
            {
                micStreaming = usbAudio.Microphone.IsStreaming;
                usbAudio.Microphone.StreamingChanged += OnMicStreamingChanged;
                subMicStream = true;
            }
            if (usbAudio != null)
            {
                usbAudio.ControlChanged += OnAudioControlChanged;
                subCtrl = true;
            }

            pacerThread = new Thread(RunLoop)
            {
                IsBackground = true,
                Priority = ThreadPriority.Highest,
                Name = "DualSense BT Pacer"
            };
            pacerThread.Start();
        }
        catch
        {
            disposed = true;
            if (subCtrl && usbAudio != null) try { usbAudio.ControlChanged -= OnAudioControlChanged; } catch { }
            if (subMicStream && usbAudio?.Microphone != null) try { usbAudio.Microphone.StreamingChanged -= OnMicStreamingChanged; } catch { }
            if (subOutStream && usbAudio?.Output != null) try { usbAudio.Output.StreamingChanged -= OnOutputStreamingChanged; } catch { }
            if (subOutFrames && usbAudio?.Output != null) try { usbAudio.Output.FramesReceived -= OnUsbAudioFrames; } catch { }
            try { createdTimer?.Dispose(); } catch { }
            if (ownsDecoder) try { createdDec?.Dispose(); } catch { }
            if (ownsEncoder) try { createdEnc?.Dispose(); } catch { }
            try { stop.Dispose(); } catch { }
            try { wakeEvent.Dispose(); } catch { }
            throw;
        }
    }

    public BtDebugSnapshot GetDebugSnapshot() => new(
        Active: !disposed,
        IsOpusAvailable: encoder.IsAvailable,
        OpusVersion: encoder.Version,
        BtWriteLen: btWriteLen,
        MaxOutLen: stream.MaxOutputReportLength,
        VoiceCoilActive: voiceCoilActive,
        AudioStreaming: audioStreaming,
        MicDuplexActive: IsMicDuplexActive,
        AllowBtMic: cfgAllowBtMic,
        MicStreaming: micStreaming,
        Hid02Count: Interlocked.Read(ref hid02Count),
        LastHid02: FormatPackedHid02(Interlocked.Read(ref lastHid02Packed)),
        AudioChunks: Interlocked.Read(ref audioChunks),
        AudioChannels: lastAudioChannels,
        HapticPeakPct: hapticPeakPct,
        AudioPeakPct: audioPeakPct,
        MicPackets: Interlocked.Read(ref micPackets),
        MicDecoded: Interlocked.Read(ref micDecoded),
        MicPeakPct: micPeakPct,
        MicInfo: FormatMicInfo(),
        Packets31: Interlocked.Read(ref packets31),
        Packets32: Interlocked.Read(ref packets32),
        Packets36: Interlocked.Read(ref packets36),
        WriteErrors: Interlocked.Read(ref writeErrors),
        LastWriteError: lastWriteError,
        AudioUnderruns: Interlocked.Read(ref audioUnderruns),
        AudioTrims: Interlocked.Read(ref audioTrims),
        WriteDrops: Interlocked.Read(ref writeDrops),
        RingLevelMs: ringLevelMs,
        AsyncWritePoolActive: stream.IsBtAsyncPoolActive,
        Packets39: Interlocked.Read(ref packets39),
        PacketsKeepAlive: Interlocked.Read(ref packetsKeepAlive));

    public void InjectHapticsTest(int durationMs = 800)
    {
        testPhaseHap = 0;
        testHapticsTicksLeft = Math.Clamp(durationMs / 10, 10, 300);
        SignalWake();
    }

    public void InjectSpeakerTest(int durationMs = 800)
    {
        lock (stateGate) { audioCfg.BumpGen(); }
        testPhaseAud = 0;
        testSpeakerTicksLeft = Math.Clamp(durationMs / 10, 10, 300);
        needVoiceCoilInit = true;
        SignalWake();
    }

    public void InjectTriggerTest(int durationMs = 2500)
    {
        testTriggerTicksLeft = Math.Clamp(durationMs / 10, 40, 400);
        SignalWake();
    }

    public void ForceVoiceCoilInit()
    {
        lock (stateGate)
        {
            audioCfg.ResetGameAudioControl();
            audioCfg.BumpGen();
        }
        voiceCoilActive = false;
        needVoiceCoilInit = true;
        Interlocked.Increment(ref hwAudioInvalidateGen);
        SignalWake();
    }

    public void UpdateConfig(Profile p, bool hidHideActive, bool micMuted, bool overrideTriggers = false, bool overrideLight = false, bool suppressGameMicLed = false, bool overridePlayerLeds = false)
    {
        bool routeOrVolChanged;
        bool needZeroClassicRumble = false;
        lock (stateGate)
        {
            int newRumble = Math.Clamp(p.Rumble, 0, 100);
            if (newRumble == 0 && classicRumbleLatched)
            {
                Span<byte> stopBody = stackalloc byte[47];
                stopBody.Clear();
                stopBody[0] = 0x03;
                stopBody[38] = 0x04;
                if (!hasPendingState) Array.Clear(pendingBody47);
                MergeStateBody47(pendingBody47, stopBody);
                hasPendingState = true;
                stateRetryCount = 0;
                loggedStateRetryExhausted = false;
                needZeroClassicRumble = true;
            }
            cfgRumblePct = newRumble;
            routeOrVolChanged = audioCfg.UpdateProfile(p.BtAudio, p.Speaker, micMuted, p.AllowBtMic);
            cfgMicMuted = micMuted;
            cfgAllowBtMic = p.AllowBtMic;
            cfgHidHideActive = hidHideActive;
            cfgOverrideTriggers = overrideTriggers;
            cfgOverrideLight = overrideLight;
            cfgOverridePlayerLeds = overridePlayerLeds;
            cfgSuppressGameMicLed = suppressGameMicLed;
            hasLastPassthrough = false;
        }
        if (routeOrVolChanged)
        {
            if (voiceCoilActive || IsMicDuplexActive) needVoiceCoilInit = true;
            SignalWake();
        }
        else if (needZeroClassicRumble)
        {
            SignalWake();
        }
    }

    // Atomically disables player LED override and queues a restore to the latest game-requested
    // player LED mask (or 0x00 if none) under the same stateGate lock so a newer game 0x10 packet
    // arriving right after disable can never be overwritten by a stale cached mask.
    // When allowNonZeroRestore is false (Bluetooth startup LIGHT_OUT not yet completed) and the
    // selected mask is non-zero, preserves override/suppression untouched and returns false so caller
    // defers handoff until LIGHT_OUT succeeds (eliminating any snapshot-to-lock TOCTOU).
    public bool TryDisablePlayerLedOverrideAndRestore(bool allowNonZeroRestore, out int restoredMask)
    {
        lock (stateGate)
        {
            // Defensive guard: if override was already cleared and a newer game 0x10 is pending, never overwrite it.
            if (!cfgOverridePlayerLeds && hasPendingState && (pendingBody47[1] & 0x10) != 0)
            {
                int pendingMask = pendingBody47[43] & 0x1F;
                if (!allowNonZeroRestore && pendingMask > 0)
                {
                    restoredMask = pendingMask;
                    return false;
                }
                suppressedGamePlayerLed = false;
                restoredMask = pendingMask;
                return true;
            }
            int candidate = lastGamePlayerLeds >= 0 ? lastGamePlayerLeds : 0;
            if (!allowNonZeroRestore && candidate > 0)
            {
                restoredMask = candidate;
                return false;
            }
            cfgOverridePlayerLeds = false;
            suppressedGamePlayerLed = false;
            hasLastPassthrough = false;
            Span<byte> restoreBody = stackalloc byte[47];
            restoreBody.Clear();
            restoreBody[1] = 0x10;
            restoreBody[43] = (byte)candidate;
            if (!hasPendingState) Array.Clear(pendingBody47);
            MergeStateBody47(pendingBody47, restoreBody);
            hasPendingState = true;
            stateRetryCount = 0;
            loggedStateRetryExhausted = false;
            touchedLight = true;
            restoredMask = candidate;
        }
        SignalWake();
        return true;
    }

    // DualSense firmware can discard non-zero player LEDs (0x10) when combined with RELEASE_LEDS (0x08)
    // in the same output packet. Split any combined (0x08 + non-zero 0x10) body into RELEASE_LEDS first
    // (txBody47) and standalone player LEDs second (deferred47) so physical ordering holds under retries/backpressure.
    internal static bool SplitReleaseLedsAndNonZeroPlayerLed(Span<byte> txBody47, Span<byte> deferred47)
    {
        deferred47.Clear();
        if (txBody47.Length < 44) return false;
        if ((txBody47[1] & 0x08) != 0 && (txBody47[1] & 0x10) != 0 && (txBody47[43] & 0x1F) != 0)
        {
            deferred47[1] = 0x10;
            deferred47[43] = (byte)(txBody47[43] & 0x1F);
            txBody47[1] = (byte)(txBody47[1] & ~0x10);
            txBody47[43] = 0;
            return true;
        }
        return false;
    }

    // Only pure RGB lightbar updates (0x04, optionally with 0x40 motor_power_reduction) are safe for lossy
    // async streaming; player LEDs (0x10) MUST use synchronous delivery so updates are never silently lost.
    internal static bool IsCosmeticRgbOnlyState47(ReadOnlySpan<byte> body47) =>
        body47.Length >= 47 && body47[0] == 0 && (body47[1] & ~0x44) == 0 && body47[38] == 0;

    // Pure cosmetic RGB (0x04) or player-LED-only (0x10) updates can defer by one 10.67 ms tick from an even
    // 0x39 audio carrier tick to the quiet odd tick, where player LEDs still transmit via SafeWriteSync.
    internal static bool ShouldDeferToOddTick47(ReadOnlySpan<byte> body47) =>
        body47.Length >= 47 && body47[0] == 0 && (body47[1] & ~0x54) == 0 && body47[38] == 0;

    // Losslessly merges an incoming 47-byte common state body into an accumulated pending body so back-to-back
    // USB 0x02 packets (e.g., adaptive trigger command followed 2 ms later by LED/rumble packet) NEVER drop triggers,
    // while actuator ownership transitions (classic rumble selector <-> explicit HD audio-haptics restore) REPLACE
    // previous ownership bits so a newer restore never OR-merges with a stale classic selector!
    public static void MergeStateBody47(Span<byte> target47, ReadOnlySpan<byte> incoming47)
    {
        if (incoming47.Length < 4 || target47.Length < 47) return;
        byte f0 = incoming47[0];
        byte f1 = incoming47[1];
        byte f2 = incoming47.Length > 38 ? incoming47[38] : (byte)0;
        bool incomingChangesActuator = Reports.IsClassicRumbleCommand(incoming47) || Reports.IsAudioHapticsRestore(incoming47);
        if (incomingChangesActuator)
        {
            target47[0] = (byte)((target47[0] & ~0x03) | f0);
            target47[38] = (byte)((target47[38] & ~0x0C) | f2);
            target47[2] = incoming47[2];
            target47[3] = incoming47[3];
        }
        else
        {
            target47[0] |= f0;
            target47[38] |= f2;
        }
        // Newer RELEASE_LEDS (0x08) without an explicit player-LED mask (0x10) supersedes any older
        // pending or deferred player LED mask so a later game release never resurrects a stale mask,
        // while preserving older 0x08 -> newer 0x10 ordering for SplitReleaseLedsAndNonZeroPlayerLed.
        if ((f1 & 0x08) != 0 && (f1 & 0x10) == 0)
        {
            target47[1] = (byte)(target47[1] & ~0x10);
            target47[43] = 0;
        }
        target47[1] |= f1;
        if ((f0 & 0x04) != 0 && incoming47.Length >= 21) incoming47.Slice(10, 11).CopyTo(target47.Slice(10, 11));
        if ((f0 & 0x08) != 0 && incoming47.Length >= 32) incoming47.Slice(21, 11).CopyTo(target47.Slice(21, 11));
        if ((f0 & 0x10) != 0 && incoming47.Length > 4) target47[4] = incoming47[4];
        if ((f0 & 0x20) != 0 && incoming47.Length > 5) target47[5] = incoming47[5];
        if ((f0 & 0x40) != 0 && incoming47.Length > 6) target47[6] = incoming47[6];
        if ((f0 & 0x80) != 0 && incoming47.Length > 7) target47[7] = incoming47[7];

        if ((f1 & 0x01) != 0 && incoming47.Length > 8) target47[8] = incoming47[8];
        if ((f1 & 0x02) != 0 && incoming47.Length > 9) target47[9] = incoming47[9];
        if ((f1 & 0x04) != 0 && incoming47.Length >= 47) incoming47.Slice(44, 3).CopyTo(target47.Slice(44, 3));
        if ((f1 & 0x10) != 0 && incoming47.Length > 43) target47[43] = incoming47[43];
        if ((f1 & 0x40) != 0 && incoming47.Length > 36) target47[36] = incoming47[36];
        if ((f1 & 0x80) != 0 && incoming47.Length > 37) target47[37] = incoming47[37];
        if ((f2 & 0x02) != 0 && incoming47.Length > 41)
            target47[41] = incoming47[41];
        if ((f2 & 0x01) != 0 && incoming47.Length > 42)
            target47[42] = incoming47[42];
    }

    public void EnqueueStatePassthrough(ReadOnlySpan<byte> usbBody47) =>
        EnqueueStatePassthroughCore(usbBody47, Environment.TickCount64);

    internal void EnqueueStatePassthroughForTesting(ReadOnlySpan<byte> usbBody47, long nowMs) =>
        EnqueueStatePassthroughCore(usbBody47, nowMs);

    void EnqueueStatePassthroughCore(ReadOnlySpan<byte> usbBody47, long nowMs)
    {
        if (disposed || usbBody47.Length < 4) return;
        Interlocked.Increment(ref hid02Count);
        byte rTrig = usbBody47.Length > 10 ? usbBody47[10] : (byte)0;
        byte lTrig = usbBody47.Length > 21 ? usbBody47[21] : (byte)0;
        long packed = usbBody47[0] | ((long)rTrig << 8) | ((long)lTrig << 16) | ((long)usbBody47[2] << 24) | ((long)usbBody47[3] << 32) | (1L << 40);
        Interlocked.Exchange(ref lastHid02Packed, packed);
        if (Interlocked.Exchange(ref loggedFirstHidOut, 1) == 0)
            Log.Write($"蓝牙复合 DS5 收到首帧游戏 0x02 输出 ({FormatPackedHid02(packed)})");
        bool hasClassicRumbleCmd = Reports.IsClassicRumbleCommand(usbBody47);
        bool isExplicitAudioRestore = Reports.IsAudioHapticsRestore(usbBody47);
        bool isZeroFlagRestore = usbBody47[0] == 0 && usbBody47[1] == 0 && (usbBody47.Length <= 38 || usbBody47[38] == 0);
        Span<byte> prepared = stackalloc byte[47];
        bool merged = false;
        bool wakeForVoiceCoilRestore = false;
        bool gameAudioChanged = false;
        lock (stateGate)
        {
            // Honor game 0x02 speaker_volume (valid_flag0 0x20 / body[5]) & audio_control output_path (0x80 / body[7] bits 4..5)
            // BEFORE PreparePassthroughBody47 strips 0xF0. Only packets with explicit 0x80/0x20 flags renew their own
            // independent timestamps so ordinary RGB/trigger/rumble/zero-flag packets never keep stale game mutes alive.
            gameAudioChanged = audioCfg.UpdateGameAudioControl(usbBody47, nowMs);
            // Restore native audio haptics on either:
            // (a) explicit audio-haptics restore bit (f0 bit 0 = 1 with classic selectors 0x02 / f2&0x0C clear, e.g. ZZZ f0=0x0D), or
            // (b) SDL3 zero-flag 0x02 convention.
            // Bump restoreGen and strip any stale queued classic rumble selectors so OR-merging/requeue never re-latches classic mode!
            bool hasPendingClassicRumble = hasPendingState && Reports.IsClassicRumbleCommand(pendingBody47);
            if (isZeroFlagRestore || isExplicitAudioRestore)
            {
                restoreGen++;
                if (isZeroFlagRestore) hasLastPassthrough = false;
                if (classicRumbleLatched || classicRumbleModeLatched || hasPendingClassicRumble)
                {
                    if (hasPendingState && hasPendingClassicRumble)
                    {
                        pendingBody47[0] = (byte)(pendingBody47[0] & ~0x03);
                        pendingBody47[38] = (byte)(pendingBody47[38] & ~0x0C);
                        pendingBody47[2] = 0;
                        pendingBody47[3] = 0;
                        if (pendingBody47[0] == 0 && pendingBody47[1] == 0 && pendingBody47[38] == 0)
                            hasPendingState = false;
                    }
                    explicitVoiceCoilRestore = true;
                    stateRetryCount = 0;
                    loggedStateRetryExhausted = false;
                    wakeForVoiceCoilRestore = true;
                }
            }
            int scale = Math.Clamp(cfgRumblePct, 0, 100);
            bool nonZeroRumble = hasClassicRumbleCmd && ((usbBody47[2] * scale / 100) != 0 || (usbBody47[3] * scale / 100) != 0);
            if (nonZeroRumble)
            {
                rumbleGen++;
                classicRumbleLatched = true;
                classicRumbleModeLatched = true;
                explicitVoiceCoilRestore = false;
                hapticsCoilActive = false;
                voiceCoilActive = false;
            }
            if ((usbBody47[1] & 0x10) != 0 && usbBody47.Length > 43)
            {
                lastGamePlayerLeds = usbBody47[43] & 0x1F;
                if (cfgOverridePlayerLeds) suppressedGamePlayerLed = true;
            }
            else if ((usbBody47[1] & 0x08) != 0)
            {
                lastGamePlayerLeds = -1;
                if (cfgOverridePlayerLeds) suppressedGamePlayerLed = false;
            }
            // Allow (0,0) motor stops whenever classic rumble is actively latched OR controller is still in classic
            // mode without active 4ch voice-coil haptics — never let an idle (0,0) frame kick an already-voice-coil
            // controller into classic rumble mode!
            bool allowStop = classicRumbleLatched || (!hapticsCoilActive && classicRumbleModeLatched);
            Reports.PreparePassthroughBody47(prepared, usbBody47, cfgRumblePct,
                voiceCoilActive: voiceCoilActive,
                preserveMic: IsMicDuplexActive && !(cfgMicMuted || hostMicMuted),
                overrideTriggers: cfgOverrideTriggers,
                overrideLight: cfgOverrideLight,
                suppressGameMicLed: cfgSuppressGameMicLed,
                allowMotorStop: allowStop,
                overridePlayerLeds: cfgOverridePlayerLeds,
                ownBtAudio: true);
            if (!nonZeroRumble && Reports.IsClassicRumbleCommand(prepared))
                classicRumbleModeLatched = true;
            if (prepared[0] != 0 || prepared[1] != 0 || prepared[38] != 0)
            {
                // If only cosmetic RGB (bytes 44..46) changed while ownership/triggers/other flags are already applied
                // on the controller, strip redundant unchanged fields so animated RGB stays throttled at 10 Hz and non-blocking.
                bool rgbOnlyDelta = hasLastPassthrough && voiceCoilActive && !nonZeroRumble && !classicRumbleLatched && !classicRumbleModeLatched &&
                    (prepared[1] & 0x04) != 0 && prepared.Slice(0, 44).SequenceEqual(lastPassthrough47.AsSpan(0, 44));
                bool isCosmeticRgbOnly = rgbOnlyDelta || (prepared[0] == 0 && (prepared[1] & ~0x44) == 0 && prepared[38] == 0);
                long nowRgbMs = Environment.TickCount64;
                // Deduplicate identical 0x02 passthrough packets, and throttle pure cosmetic RGB breathing animations
                // (e.g. ZZZ sending 50 Hz pastel lightbar fades) to 10 Hz so they never stall or bloat BT audio!
                if (hasLastPassthrough && voiceCoilActive && !nonZeroRumble && !hasPendingState &&
                    (prepared.SequenceEqual(lastPassthrough47) ||
                     (isCosmeticRgbOnly && nowRgbMs - lastCosmeticRgbTickMs < CosmeticRgbMinIntervalMs)))
                {
                    // Identical passthrough or throttled cosmetic RGB breathing update: skip redundant BT write.
                }
                else
                {
                    if (isCosmeticRgbOnly) lastCosmeticRgbTickMs = nowRgbMs;
                    // Save full prepared snapshot for future diffing BEFORE narrowing rgbOnlyDelta to pure RGB for transport.
                    Span<byte> txPrepared = stackalloc byte[47];
                    prepared.CopyTo(txPrepared);
                    if (rgbOnlyDelta)
                    {
                        txPrepared.Clear();
                        txPrepared[1] = 0x44; // lightbar_control_enable | motor_power_reduction
                        txPrepared[36] = 0x00;
                        txPrepared[44] = prepared[44];
                        txPrepared[45] = prepared[45];
                        txPrepared[46] = prepared[46];
                    }
                    if ((txPrepared[0] & 0x0C) != 0) touchedTriggers = true;
                    if ((txPrepared[1] & 0x1C) != 0 || (txPrepared[38] & 0x03) != 0) touchedLight = true;
                    if (!hasPendingState) Array.Clear(pendingBody47);
                    MergeStateBody47(pendingBody47, txPrepared);
                    prepared.CopyTo(lastPassthrough47);
                    hasLastPassthrough = true;
                    hasPendingState = true;
                    stateRetryCount = 0;
                    loggedStateRetryExhausted = false;
                    merged = true;
                }
            }
        }
        if (gameAudioChanged && (voiceCoilActive || IsMicDuplexActive))
            needVoiceCoilInit = true;
        if (merged || wakeForVoiceCoilRestore || gameAudioChanged) SignalWake();
    }

    public void EnqueueCustomState31(ReadOnlySpan<byte> btReport78)
    {
        if (disposed || btReport78.Length < 50) return;
        var body = btReport78.Slice(3, 47);
        bool hasCustomRumble = Reports.IsClassicRumbleCommand(body);
        bool isCustomRestore = Reports.IsAudioHapticsRestore(body);
        bool nonZeroCustomRumble = hasCustomRumble && (body[2] != 0 || body[3] != 0);
        lock (stateGate)
        {
            hasLastPassthrough = false;
            if (isCustomRestore)
            {
                restoreGen++;
                if (classicRumbleLatched || classicRumbleModeLatched)
                    explicitVoiceCoilRestore = true;
            }
            if (nonZeroCustomRumble)
            {
                rumbleGen++;
                classicRumbleLatched = true;
                classicRumbleModeLatched = true;
                explicitVoiceCoilRestore = false;
                hapticsCoilActive = false;
                voiceCoilActive = false;
            }
            else if (hasCustomRumble)
            {
                classicRumbleModeLatched = true;
            }
            if ((body[0] & 0x0C) != 0) touchedTriggers = true;
            if ((body[1] & 0x1C) != 0 || (body[38] & 0x03) != 0) touchedLight = true;
            if (!hasPendingState) Array.Clear(pendingBody47);
            MergeStateBody47(pendingBody47, body);
            hasPendingState = true;
            stateRetryCount = 0;
            loggedStateRetryExhausted = false;
        }
        SignalWake();
    }

    void OnOutputStreamingChanged(HMAudioOutput sender, bool streaming) =>
        HandleOutputStreamingChangedCore(streaming, Environment.TickCount64);

    internal void HandleOutputStreamingChangedForTesting(bool streaming, long nowMs) =>
        HandleOutputStreamingChangedCore(streaming, nowMs);

    internal BtAudioConfigSnapshot CaptureAudioConfigForTesting()
    {
        lock (stateGate) return audioCfg.CaptureSnapshot();
    }

    void HandleOutputStreamingChangedCore(bool streaming, long nowMs)
    {
        lock (stateGate)
        {
            if (streaming)
            {
                audioCfg.TryExpireStaleGameAudio(nowMs, lastAudioStreamStopMs, GameAudioStaleTimeoutMs);
                audioCfg.BumpGen();
            }
            else
            {
                lastAudioStreamStopMs = nowMs;
            }
        }
        audioStreaming = streaming;
        Interlocked.Increment(ref ingestStreamGen);
        if (streaming)
        {
            needVoiceCoilInit = true;
            SignalWake();
        }
    }

    void OnMicStreamingChanged(HMMicrophoneInput sender, bool streaming)
    {
        micStreaming = streaming;
        if (streaming)
        {
            needVoiceCoilInit = true;
            SignalWake();
            Log.Write($"蓝牙复合 DS5 虚拟麦克风开始录音 ({sender.Channels}ch {sender.SampleRateHz}Hz, AllowBtMic={cfgAllowBtMic}, HidHide={cfgHidHideActive})");
        }
        else
        {
            micPeakPct = 0;
        }
    }

    public static int MapHostSpeakerDbToPct(double volumeDb)
    {
        if (double.IsNaN(volumeDb) || volumeDb <= -96.0) return 0;
        if (volumeDb >= 0.0) return 100;
        // Perceptual curve across Sony UAC speaker range (-100..0 dB): 0dB=100%, -12dB=50%, -24dB=25%, -40dB=10%
        return Math.Clamp((int)Math.Round(Math.Pow(10.0, volumeDb / 40.0) * 100.0), 1, 100);
    }

    public static int MapHostMicDbToPct(double volumeDb)
    {
        if (double.IsNaN(volumeDb) || volumeDb <= 0.0) return 0;
        // Sony UAC microphone Feature Unit range is 0..+48 dB (0..12288 raw)
        return Math.Clamp((int)Math.Round(volumeDb / 48.0 * 100.0), 0, 100);
    }

    void OnAudioControlChanged(object? sender, HMAudioControlChangedEventArgs e)
    {
        bool changed;
        lock (stateGate)
        {
            changed = audioCfg.UpdateHostControl(e.Function, e.IsMute, e.MuteValue, e.VolumeDb);
            hostMicMuted = audioCfg.HostMicMuted;
            hostMicPct = audioCfg.HostMicPct;
        }
        if (changed)
        {
            if (voiceCoilActive || IsMicDuplexActive) needVoiceCoilInit = true;
            SignalWake();
        }
    }

    internal struct IngestResamplerState
    {
        public int StreamGen;
        public int LastRate;
        public int LastChannels;
        public double Phase;
        public short PrevAL, PrevAR, PrevHL, PrevHR;
        public bool HasPrev;
    }

    internal static void IngestAudioChunkToRings(
        ReadOnlySpan<byte> span,
        int channels,
        int sampleRateHz,
        short[] audRing,
        int ar,
        ref int aw,
        short[] hapRing,
        int hr,
        ref int hw,
        ref IngestResamplerState st,
        out int peakA,
        out int peakH,
        int streamGen = 0)
    {
        peakA = 0;
        peakH = 0;
        channels = Math.Max(2, channels);
        int frameBytes = channels * 2;
        int frames = span.Length / frameBytes;
        if (frames <= 0) return;

        bool hasHaptics = channels >= 4;
        if (sampleRateHz <= 0 || sampleRateHz == 48000)
        {
            if (st.LastRate != 0 || st.StreamGen != streamGen) st = new IngestResamplerState { StreamGen = streamGen };
            for (int i = 0; i < frames; i++)
            {
                int off = i * frameBytes;
                short aL = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(off, 2));
                short aR = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(off + 2, 2));
                int aa = Math.Max(Math.Abs((int)aL), Math.Abs((int)aR));
                if (aa > peakA) peakA = aa;

                bool canWrite = hasHaptics
                    ? (aw - ar < RingFrames && hw - hr < RingFrames)
                    : (aw - ar < RingFrames);
                if (canWrite)
                {
                    int aIdx = (aw & RingMask) * 2;
                    audRing[aIdx] = aL;
                    audRing[aIdx + 1] = aR;
                    aw++;

                    if (hasHaptics)
                    {
                        short hL = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(off + 4, 2));
                        short hR = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(off + 6, 2));
                        int ah = Math.Max(Math.Abs((int)hL), Math.Abs((int)hR));
                        if (ah > peakH) peakH = ah;
                        int hIdx = (hw & RingMask) * 2;
                        hapRing[hIdx] = hL;
                        hapRing[hIdx + 1] = hR;
                        hw++;
                    }
                }
            }
            return;
        }

        // Non-48 kHz fallback (e.g., 44.1 kHz virtual endpoint): zero-alloc phase-continuous linear resample into 48 kHz rings.
        // Reset cleanly whenever streamGen, sampleRateHz, or channel count changes so a previous stream's tail never contaminates a new stream.
        if (st.StreamGen != streamGen || st.LastRate != sampleRateHz || st.LastChannels != channels)
        {
            st = new IngestResamplerState { StreamGen = streamGen, LastRate = sampleRateHz, LastChannels = channels };
        }
        double step = (double)sampleRateHz / 48000.0;
        double pos = st.Phase;
        while (pos < frames)
        {
            int i0 = (int)Math.Floor(pos);
            double frac = pos - i0;
            int i1 = i0 + 1;
            if (i1 >= frames) break;

            short a0L, a0R, a1L, a1R;
            int off1 = i1 * frameBytes;
            a1L = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(off1, 2));
            a1R = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(off1 + 2, 2));
            if (i0 < 0)
            {
                a0L = st.HasPrev ? st.PrevAL : a1L;
                a0R = st.HasPrev ? st.PrevAR : a1R;
            }
            else
            {
                int off0 = i0 * frameBytes;
                a0L = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(off0, 2));
                a0R = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(off0 + 2, 2));
            }
            short aL = (short)Math.Clamp((int)Math.Round(a0L + (a1L - a0L) * frac), -32768, 32767);
            short aR = (short)Math.Clamp((int)Math.Round(a0R + (a1R - a0R) * frac), -32768, 32767);
            int aa = Math.Max(Math.Abs((int)aL), Math.Abs((int)aR));
            if (aa > peakA) peakA = aa;

            bool canWrite = hasHaptics
                ? (aw - ar < RingFrames && hw - hr < RingFrames)
                : (aw - ar < RingFrames);
            if (canWrite)
            {
                int aIdx = (aw & RingMask) * 2;
                audRing[aIdx] = aL;
                audRing[aIdx + 1] = aR;
                aw++;

                if (hasHaptics)
                {
                    short h1L = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(off1 + 4, 2));
                    short h1R = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(off1 + 6, 2));
                    short h0L, h0R;
                    if (i0 < 0)
                    {
                        h0L = st.HasPrev ? st.PrevHL : h1L;
                        h0R = st.HasPrev ? st.PrevHR : h1R;
                    }
                    else
                    {
                        int off0 = i0 * frameBytes;
                        h0L = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(off0 + 4, 2));
                        h0R = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(off0 + 6, 2));
                    }
                    short hL = (short)Math.Clamp((int)Math.Round(h0L + (h1L - h0L) * frac), -32768, 32767);
                    short hR = (short)Math.Clamp((int)Math.Round(h0R + (h1R - h0R) * frac), -32768, 32767);
                    int ah = Math.Max(Math.Abs((int)hL), Math.Abs((int)hR));
                    if (ah > peakH) peakH = ah;
                    int hIdx = (hw & RingMask) * 2;
                    hapRing[hIdx] = hL;
                    hapRing[hIdx + 1] = hR;
                    hw++;
                }
            }
            pos += step;
        }
        int lastOff = (frames - 1) * frameBytes;
        st.PrevAL = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(lastOff, 2));
        st.PrevAR = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(lastOff + 2, 2));
        if (hasHaptics)
        {
            st.PrevHL = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(lastOff + 4, 2));
            st.PrevHR = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(lastOff + 6, 2));
        }
        st.HasPrev = true;
        st.Phase = Math.Max(-1.0, pos - frames);
    }

    // Receives 4-channel 16-bit LE 48 kHz PCM from HIDMaestro's virtual DualSense USB Audio endpoint:
    // ch0/ch1 = Speaker/Headphone L/R, ch2/ch3 = HD Voice-Coil Haptics L/R.
    void OnUsbAudioFrames(HMAudioOutput sender, ReadOnlyMemory<byte> pcmBytes)
    {
        int channels = Math.Max(2, sender.Channels);
        int frameBytes = channels * 2;
        var span = pcmBytes.Span;
        int frames = span.Length / frameBytes;
        if (frames <= 0) return;

        Interlocked.Increment(ref audioChunks);
        lastAudioChannels = channels;
        if (Interlocked.Exchange(ref loggedFirstAudioOut, 1) == 0)
            Log.Write($"蓝牙复合 DS5 收到首帧 4ch 音频/触觉流 (ch={channels} rate={sender.SampleRateHz} bytes={span.Length})");

        int hw = Volatile.Read(ref hapWrite);
        int hr = Volatile.Read(ref hapRead);
        int aw = Volatile.Read(ref audWrite);
        int ar = Volatile.Read(ref audRead);

        bool hasHaptics = channels >= 4;
        int curStreamGen = Volatile.Read(ref ingestStreamGen);
        IngestAudioChunkToRings(span, channels, sender.SampleRateHz, audioRing, ar, ref aw, hapticRing, hr, ref hw,
            ref ingestResampler, out int peakA, out int peakH, streamGen: curStreamGen);
        audioPeakPct = Math.Clamp(peakA * 100 / 32767, 0, 100);
        if (hasHaptics) hapticPeakPct = Math.Clamp(peakH * 100 / 32767, 0, 100);
        // Publish audWrite & hapWrite atomically under ringCursorGate so RunLoop snapshots both cursors
        // at the exact same 4ch USB callback boundary with zero inter-channel chunk skew.
        lock (ringCursorGate)
        {
            Volatile.Write(ref audWrite, aw);
            if (hasHaptics) Volatile.Write(ref hapWrite, hw);
        }
        if (peakA > 16 || peakH > 20) SignalWake();
    }

    // Merges an older failed state body underneath a newer pending body so newer fields win while
    // critical commands (such as a failed motor-stop or trigger-release) are never silently lost.
    internal static void RequeueFailedState47(Span<byte> pending47, ref bool hasPending, ReadOnlySpan<byte> failed47)
    {
        if (failed47.Length < 47 || pending47.Length < 47) return;
        if (!hasPending)
        {
            failed47[..47].CopyTo(pending47);
            hasPending = true;
            return;
        }
        Span<byte> combined = stackalloc byte[47];
        combined.Clear();
        MergeStateBody47(combined, failed47);
        MergeStateBody47(combined, pending47);
        combined.CopyTo(pending47);
        hasPending = true;
    }

    // Pure streaming write backoff state machine for Bluetooth RF congestion resilience:
    // - 4 consecutive 0x39 audio carrier failures -> exponential backoff (4s -> 8s -> 15s cap),
    //   degrading to low-bandwidth 0x32 haptics / 0x31 state; resets back to 4s only after 10s of
    //   continuous, uninterrupted confirmed 0x39 delivery (silence/idle gaps > 1s or Busy interrupt stability).
    // - 4 consecutive 0x32/0x33 haptics failures -> 1000 ms short backoff while keeping 0x31 state writes available.
    // - Busy (PoolFull) outcomes leave failure streaks neutral while interrupting the 10s stability window.
    internal struct BtStreamBackoffPolicy
    {
        public const int AudioFailThreshold = 4;
        public const long AudioBackoffInitialMs = 4_000;
        public const long AudioBackoffMaxMs = 15_000;
        public const long AudioStableResetMs = 10_000;
        public const long AudioStableMaxGapMs = 1_000;
        public const int HapticsFailThreshold = 4;
        public const long HapticsBackoffMs = 1_000;

        int audioConsecutiveFails;
        int audioBackoffLevel;
        bool audioBackoffActive;
        long audioBackoffUntilMs;
        bool audioStableTracking;
        long audioStableSinceMs;
        long audioLastOkMs;

        int hapticsConsecutiveFails;
        bool hapticsBackoffActive;
        long hapticsBackoffUntilMs;

        public readonly int AudioBackoffLevel => audioBackoffLevel;
        public readonly int AudioConsecutiveFails => audioConsecutiveFails;
        public readonly int HapticsConsecutiveFails => hapticsConsecutiveFails;
        public readonly bool IsAudioStableTracking => audioStableTracking;

        public static long ComputeAudioBackoffMs(int level) =>
            Math.Min(AudioBackoffMaxMs, AudioBackoffInitialMs << Math.Clamp(level, 0, 3));

        public readonly bool IsAudioSuppressed(long nowMs) =>
            audioBackoffActive && nowMs < audioBackoffUntilMs;

        public readonly bool IsHaptics32Suppressed(long nowMs) =>
            hapticsBackoffActive && nowMs < hapticsBackoffUntilMs;

        public void RecordAudio39Busy()
        {
            // PoolFull congestion does not advance or reset failure streaks, but interrupts the uninterrupted
            // stability window so prolonged congestion cannot reset exponential backoff escalation.
            audioStableTracking = false;
            audioStableSinceMs = 0;
            audioLastOkMs = 0;
        }

        public void RecordAudio39Inactive()
        {
            // Silence / disabled audio / idle sleep interrupts the uninterrupted 10s streaming stability window.
            audioStableTracking = false;
            audioStableSinceMs = 0;
            audioLastOkMs = 0;
        }

        public void RecordAudio39Ok(long nowMs)
        {
            // Active cooldown is authoritative until its deadline: a late in-flight completion from the
            // pre-backoff streaming window must NOT cancel active suppression or start the 10s stability window.
            if (IsAudioSuppressed(nowMs))
                return;
            audioConsecutiveFails = 0;
            audioBackoffActive = false;
            audioBackoffUntilMs = 0;
            if (audioBackoffLevel <= 0)
            {
                audioStableTracking = false;
                audioStableSinceMs = 0;
                audioLastOkMs = 0;
                return;
            }
            if (!audioStableTracking || nowMs < audioStableSinceMs || nowMs < audioLastOkMs || nowMs - audioLastOkMs > AudioStableMaxGapMs)
            {
                audioStableTracking = true;
                audioStableSinceMs = nowMs;
                audioLastOkMs = nowMs;
                return;
            }
            audioLastOkMs = nowMs;
            if (nowMs - audioStableSinceMs >= AudioStableResetMs)
            {
                audioBackoffLevel = 0;
                audioStableTracking = false;
                audioStableSinceMs = 0;
                audioLastOkMs = 0;
            }
        }

        public bool RecordAudio39Failed(long nowMs, out long backoffMs)
        {
            backoffMs = 0;
            // Ignore late pre-backoff failures arriving during an active cooldown so they cannot
            // prematurely advance the post-cooldown probe streak or escalate backoff levels.
            if (IsAudioSuppressed(nowMs))
                return false;
            audioStableTracking = false;
            audioStableSinceMs = 0;
            audioLastOkMs = 0;
            if (++audioConsecutiveFails < AudioFailThreshold)
                return false;

            backoffMs = ComputeAudioBackoffMs(audioBackoffLevel);
            audioBackoffActive = true;
            audioBackoffUntilMs = nowMs + backoffMs;
            if (audioBackoffLevel < 2) audioBackoffLevel++;
            audioConsecutiveFails = 0;
            return true;
        }

        public void RecordHaptics32Ok(long nowMs)
        {
            // Active 1000 ms haptics cooldown is authoritative until its deadline.
            if (IsHaptics32Suppressed(nowMs))
                return;
            hapticsConsecutiveFails = 0;
            hapticsBackoffActive = false;
            hapticsBackoffUntilMs = 0;
        }

        public bool RecordHaptics32Failed(long nowMs, out long backoffMs)
        {
            backoffMs = 0;
            if (IsHaptics32Suppressed(nowMs))
                return false;
            if (++hapticsConsecutiveFails < HapticsFailThreshold)
                return false;

            backoffMs = HapticsBackoffMs;
            hapticsBackoffActive = true;
            hapticsBackoffUntilMs = nowMs + HapticsBackoffMs;
            hapticsConsecutiveFails = 0;
            return true;
        }

        // Applies confirmed asynchronous completion outcomes in strict chronological/submission order
        // reaped from InputStream's overlapped write pool so consecutive-failure streaks are exact.
        public void ApplyCompletions(
            in InputStream.BtStreamCompletionBatch batch,
            long nowMs,
            out long enteredAudioBackoffMs,
            out long enteredHapticsBackoffMs)
        {
            enteredAudioBackoffMs = 0;
            enteredHapticsBackoffMs = 0;
            for (int i = 0; i < batch.Count; i++)
            {
                switch (batch[i])
                {
                    case InputStream.BtCompletionKind.Audio39Ok:
                        RecordAudio39Ok(nowMs);
                        break;
                    case InputStream.BtCompletionKind.Audio39Failed:
                        if (RecordAudio39Failed(nowMs, out long ab))
                            enteredAudioBackoffMs = ab;
                        break;
                    case InputStream.BtCompletionKind.Haptics32Ok:
                        RecordHaptics32Ok(nowMs);
                        break;
                    case InputStream.BtCompletionKind.Haptics32Failed:
                        if (RecordHaptics32Failed(nowMs, out long hb))
                            enteredHapticsBackoffMs = hb;
                        break;
                }
            }
        }

        public void Reset() => this = default;
    }

    static void QueuePacerLog(string msg) =>
        ThreadPool.QueueUserWorkItem(static m => Log.Write((string)m!), msg);

    enum WriteOutcome { Ok, Queued, Busy, FailedSync, FailedAsync }

    WriteOutcome SafeWriteSync(byte[] data, int count, ref long counter, out InputStream.BtStreamCompletionBatch drainedCompletions)
    {
        drainedCompletions = default;
        try
        {
            stream.Write(data, count, out drainedCompletions);
            Interlocked.Increment(ref counter);
            Volatile.Write(ref lastAnyOutboundWriteMs, Environment.TickCount64);
            return WriteOutcome.Ok;
        }
        catch (WriteBusyException ex)
        {
            Interlocked.Increment(ref writeDrops);
            lastWriteError = $"{ex.GetType().Name}: {ex.Message} (id=0x{data[0]:X2} len={count})";
            return WriteOutcome.Busy;
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref writeErrors);
            lastWriteError = $"{ex.GetType().Name}: {ex.Message} (id=0x{data[0]:X2} len={count})";
            if (Interlocked.Exchange(ref loggedFirstWriteErr, 1) == 0)
                QueuePacerLog("蓝牙起搏写入失败：" + lastWriteError);
            stop.WaitOne(8);
            return WriteOutcome.FailedSync;
        }
    }

    WriteOutcome SafeWriteStreaming(byte[] data, int count, ref long counter, out InputStream.BtStreamCompletionBatch completions)
    {
        var res = stream.TrySubmitBtStreamingWrite(data, count, out string? err, out completions);
        switch (res)
        {
            case InputStream.BtStreamWriteResult.Queued:
                Interlocked.Increment(ref counter);
                Volatile.Write(ref lastAnyOutboundWriteMs, Environment.TickCount64);
                return WriteOutcome.Queued;
            case InputStream.BtStreamWriteResult.PoolFull:
                Interlocked.Increment(ref writeDrops);
                return WriteOutcome.Busy;
            case InputStream.BtStreamWriteResult.FallbackSync:
            {
                var syncOutcome = SafeWriteSync(data, count, ref counter, out var syncDrained);
                completions.AppendFrom(in syncDrained);
                return syncOutcome;
            }
            default:
                Interlocked.Increment(ref writeErrors);
                lastWriteError = $"{err ?? "BT async write failed"} (id=0x{data[0]:X2} len={count})";
                if (Interlocked.Exchange(ref loggedFirstWriteErr, 1) == 0)
                    QueuePacerLog("蓝牙起搏写入失败：" + lastWriteError);
                stop.WaitOne(8);
                return WriteOutcome.FailedAsync;
        }
    }

    // Strictly non-blocking zero-flag 0x31 keepalive writer (allowLazyInit: false): never blocks the pacer thread
    // with synchronous stream.Write or file opens; uses KeepAliveOk / KeepAliveFailed completion kinds so async
    // confirmation advances PacketsKeepAliveSent and failures/unprimed pools trigger 2000ms backoff + off-thread
    // async pool recovery without polluting writeErrors, writeDrops, or audio/haptics backoff streaks.
    WriteOutcome TryWriteKeepAlive31(byte[] buf, int count, out InputStream.BtStreamCompletionBatch completions)
    {
        var res = stream.TryWriteBtKeepAliveNonBlocking(buf, count, out completions);
        switch (res)
        {
            case InputStream.BtStreamWriteResult.Queued:
                return WriteOutcome.Queued;
            case InputStream.BtStreamWriteResult.PoolFull:
                return WriteOutcome.Busy;
            case InputStream.BtStreamWriteResult.FallbackSync:
                stream.TryScheduleBtAsyncPoolRecovery();
                return WriteOutcome.FailedAsync;
            default:
                return WriteOutcome.FailedAsync;
        }
    }

    // Phase-preserving pacer deadline advancement:
    // - Normal wakeup / moderate OS timer jitter (<= 4.8 ms): stays strictly phase-locked on prevDeadline + tickStep.
    // - Moderate stall (e.g., odd-tick SafeWriteSync 5..30 ms): clamps to now + minTickGap (~5.87 ms) instead of
    //   re-anchoring to now + tickStep, recovering lost phase smoothly without bursting back-to-back 0x39 packets.
    // - Severe pause (> maxBehindTicks, e.g., > 32 ms): re-anchors cleanly to now + tickStep.
    internal static long AdvanceTickDeadline(long prevDeadline, long now, long tickStep, long minTickGap, long maxBehindTicks)
    {
        if (now - prevDeadline > maxBehindTicks)
            return now + tickStep;
        long next = prevDeadline + tickStep;
        long floor = now + minTickGap;
        return next >= floor ? next : floor;
    }

    // Enforces minimum spacing after an actual 0x39 submission (e.g. following a long synchronous 0x31 state write)
    // so two 547B 2-frame 0x39 packets never burst back-to-back closer than minReport39Gap (~14.4 ms).
    internal static long ComputePostSubmitNextTick(long currentNextTick, long submitTs, long tickStep, long minTickGap, long minReport39Gap, long prevSubmitTs)
    {
        long floor = submitTs + minTickGap;
        if (prevSubmitTs != 0 && submitTs - prevSubmitTs < minReport39Gap)
            floor = Math.Max(floor, submitTs + tickStep);
        return currentNextTick >= floor ? currentNextTick : floor;
    }

    // Decides whether this tick transmits via Report 0x39:
    // On graceful silence downgrade (audioHoldTicks == 0 while wantAudioPath && !audioSuppressed), if a half-batch
    // frame 0 is already staged (hasBatchFrame0 == true on the same route), finish sending the final 2-frame 0x39
    // packet before switching to 0x32 so the staged batchHap0 HD haptics frame is never dropped.
    internal static bool ShouldUseReport39ForTick(
        bool wantAudioPath,
        bool wantAudio,
        int audioHoldTicks,
        bool duplexMic,
        bool audioSuppressed,
        bool hasBatchFrame0,
        bool batchFrame0Headset,
        bool currentHeadset) =>
        !audioSuppressed && (
            (wantAudio && (audioHoldTicks > 0 || duplexMic))
            || (wantAudioPath && hasBatchFrame0 && batchFrame0Headset == currentHeadset));
    void RunLoop()
    {
        nint mmcssHandle = 0;
        uint mmcssTaskIdx = 0;
        try { mmcssHandle = AvSetMmThreadCharacteristicsW("Pro Audio", ref mmcssTaskIdx); } catch { }

        double tickTicks = Stopwatch.Frequency * (TickInputFrames / 48000.0); // exact 10.6667 ms
        long tickStep = (long)Math.Round(tickTicks);
        long minTickGap = (long)Math.Round(tickTicks * 0.55); // ~5.87 ms floor: preserves phase across <=4.8 ms jitter & catches up stalls without bursting 0x39
        long minReport39Gap = (long)Math.Round(tickTicks * 1.35); // ~14.4 ms minimum physical gap between consecutive 2-frame 0x39 submissions
        long maxBehindTicks = tickStep * 3; // > ~32 ms pause re-anchors cleanly
        long nextTick = Stopwatch.GetTimestamp();
        long lastReport39SubmitTs = 0;

        var hap512 = new short[TickInputFrames * 2];
        var audInBuf = new short[MaxDriftInputFrames * 2];
        var aud480 = new short[OpusInputFrames * 2];
        var silentAud480 = new short[OpusInputFrames * 2];
        var batchAudPcm0 = new short[OpusInputFrames * 2];
        var hap64 = new byte[HapticOutFrames * 2];
        var opus200 = new byte[200];
        var batchHap0 = new byte[HapticOutFrames * 2];
        var batchOpus0 = new byte[200];
        bool hasBatchFrame0 = false;
        bool batchFrame0Headset = false;
        bool batchFrame0RightOnly = false;
        int audioPacketCounter = 0;
        var scratch47 = new byte[47];
        var deferredPlayer47 = new byte[47];
        WaitHandle[] idleWaits = [stop, wakeEvent];
        WaitHandle[]? tickWaits = waitTimer != null ? [stop, waitTimer] : null;
        bool idleSleep = false;
        const int SpeakerHoldoverTicks = 188;   // ~2.0 s: keeps 0x39 steady across speaker pauses, then drops to 0x32 when silent (matches DS5Dongle)
        const int HeadphoneHoldoverTicks = 375; // ~4.0 s: prevents 0x39<->0x32 pops during game menu/loading gaps
        const int HapticsHoldoverTicks = 140;   // ~1.5 s: keeps DSP voice-coil buffer warm across hoofbeats/footsteps
        int audioHoldTicks = 0;
        int hapHoldTicks = 0;
        bool wasTestingSpeaker = false;
        bool hapFilterActive = false;
        bool audioPrimed = false;
        bool recoveringFromUnderrun = false;
        bool lastSpeakerRightOnly = false;
        int lastAudioRoute;
        lock (stateGate) lastAudioRoute = (int)audioCfg.CaptureSnapshot().Route;
        int seenHwAudioInvalidateGen = Volatile.Read(ref hwAudioInvalidateGen);
        BtAudioHardwareState hwAudioState = default;
        long nextAudioConfigRetryMs = 0;
        long lastAttemptedAudioConfigGen = 0;
        ResamplerState resamplerState = default;
        BtStreamBackoffPolicy streamBackoff = default;
        BtAntiSniffPolicy keepAlivePolicy = default;
        bool wasAudioSuppressed = false;
        long lastAudioBackoffLoggedMs = -60_000;
        long lastAudioBackoffDurMs = 0;
        long lastHapticsBackoffLoggedMs = -15_000;

        void MaybeLogAudioBackoff(long audioBackoffMs, long nowMs)
        {
            if (audioBackoffMs <= 0) return;
            if (audioBackoffMs != lastAudioBackoffDurMs || nowMs - lastAudioBackoffLoggedMs >= 60_000)
            {
                lastAudioBackoffDurMs = audioBackoffMs;
                lastAudioBackoffLoggedMs = nowMs;
                QueuePacerLog($"蓝牙 0x39 音频连续写入失败，降级至低带宽触觉/状态模式并退避 {audioBackoffMs / 1000}s（{lastWriteError}）");
            }
        }

        void MaybeLogHapticsBackoff(long hapBackoffMs, long nowMs)
        {
            if (hapBackoffMs <= 0) return;
            if (nowMs - lastHapticsBackoffLoggedMs >= 15_000)
            {
                lastHapticsBackoffLoggedMs = nowMs;
                QueuePacerLog($"蓝牙 0x32 触觉连续写入失败，短暂退避 {hapBackoffMs}ms（保持 0x31 状态输出）");
            }
        }

        void ApplyStreamingCompletions(in InputStream.BtStreamCompletionBatch completions, long nowMs)
        {
            if (!completions.HasAny) return;
            streamBackoff.ApplyCompletions(in completions, nowMs, out long audioBackoffMs, out long hapBackoffMs);
            keepAlivePolicy.ApplyCompletions(in completions, nowMs, out int kaOkCount, out _);
            if (kaOkCount > 0)
            {
                Interlocked.Add(ref packetsKeepAlive, kaOkCount);
                Volatile.Write(ref lastAnyOutboundWriteMs, nowMs);
            }
            if (streamBackoff.AudioBackoffLevel == 0)
                lastAudioBackoffDurMs = 0;
            MaybeLogAudioBackoff(audioBackoffMs, nowMs);
            MaybeLogHapticsBackoff(hapBackoffMs, nowMs);
        }

        bool IsKeepAliveActuatorInhibited()
        {
            if (classicRumbleLatched || explicitVoiceCoilRestore) return true;
            lock (stateGate)
            {
                return classicRumbleLatched || explicitVoiceCoilRestore ||
                    (hasPendingState && (Reports.IsClassicRumbleCommand(pendingBody47) || Reports.IsAudioHapticsRestore(pendingBody47)));
            }
        }

        try
        {
            while (!stop.WaitOne(0))
            {
            if (stream.IsBtWriteTransportFaulted)
                break;
            if (idleSleep)
            {
                long nowIdleMs = Environment.TickCount64;
                int idleWaitMs = stream.HasPendingBtAsyncWrites ? 100 : 5000;
                if (needLightbarInit)
                {
                    long rem = Volatile.Read(ref lightbarInitNextRetryMs) - nowIdleMs;
                    idleWaitMs = Math.Min(idleWaitMs, (int)Math.Clamp(rem, 1, 5000));
                }
                else
                {
                    long lastOut = Volatile.Read(ref lastAnyOutboundWriteMs);
                    if (lastOut > keepAlivePolicy.LastOutboundWriteMs)
                        keepAlivePolicy.RecordOutboundWrite(lastOut);
                    long activeUntil = Interlocked.Read(ref antiSniffUntilMs);
                    idleWaitMs = keepAlivePolicy.NextWakeDelayMs(
                        enabled: cfgAntiSniff,
                        isBluetooth: true,
                        frameFull: true,
                        startupReady: antiSniffStartupReady,
                        classicRumbleActive: IsKeepAliveActuatorInhibited(),
                        activeUntilMs: activeUntil,
                        measuredHz: antiSniffMeasuredHz,
                        nowMs: nowIdleMs,
                        maxWaitMs: idleWaitMs);
                }
                if (WaitHandle.WaitAny(idleWaits, idleWaitMs) == 0) break;
                idleSleep = false;
                // Advance nextTick by one full tickStep on idle wake so tick #2 cannot fire immediately (<8ms) after tick #1.
                long wakeTs = Stopwatch.GetTimestamp();
                nextTick = wakeTs + tickStep;
            }
            else
            {
                long now = Stopwatch.GetTimestamp();
                double remainMs = (nextTick - now) * 1000.0 / Stopwatch.Frequency;
                if (remainMs > 0.2)
                {
                    if (waitTimer != null && tickWaits != null && waitTimer.ArmRelativeMs(remainMs))
                    {
                        if (WaitHandle.WaitAny(tickWaits) == 0) break;
                    }
                    else
                    {
                        int sleepMs = Math.Max(1, (int)Math.Floor(remainMs));
                        if (stop.WaitOne(sleepMs)) break;
                    }
                    continue;
                }
                nextTick = AdvanceTickDeadline(nextTick, now, tickStep, minTickGap, maxBehindTicks);
            }
            if (stream.IsBtWriteTransportFaulted)
                break;
            if (stream.TryDrainBtStreamingCompletions(out var polledCompletions, out string? polledErr))
            {
                if (polledErr != null)
                {
                    Interlocked.Increment(ref writeErrors);
                    lastWriteError = polledErr;
                    if (Interlocked.Exchange(ref loggedFirstWriteErr, 1) == 0)
                        QueuePacerLog("蓝牙起搏写入失败：" + lastWriteError);
                }
                ApplyStreamingCompletions(in polledCompletions, Environment.TickCount64);
            }

            // 0. If Bluetooth startup lightbar initialization (LIGHT_OUT) is pending, send it as its OWN standalone
            // 0x31 packet BEFORE draining/merging any pending RGB color updates, and only mark complete on physical WriteOutcome.Ok.
            if (needLightbarInit && Environment.TickCount64 >= Volatile.Read(ref lightbarInitNextRetryMs))
            {
                Array.Clear(scratch47);
                scratch47[38] = 0x02; // valid_flag2 bit 1: lightbar_setup_control_enable
                scratch47[41] = 0x02; // lightbar_setup: LIGHT_OUT (fade startup animation out)
                int nextInitSeq = seqBt;
                int initLen = Reports.WriteBtState31(txBuf, nextInitSeq++, scratch47);
                var initOutcome = SafeWriteSync(txBuf, initLen, ref packets31, out var initDrained);
                if (initDrained.HasAny) ApplyStreamingCompletions(in initDrained, Environment.TickCount64);
                if (initOutcome == WriteOutcome.Ok)
                {
                    seqBt = nextInitSeq;
                    lock (stateGate)
                    {
                        needLightbarInit = false;
                        lightbarInitSent = true;
                    }
                }
                else if (initOutcome is WriteOutcome.FailedSync or WriteOutcome.FailedAsync)
                {
                    Volatile.Write(ref lightbarInitNextRetryMs, Environment.TickCount64 + 1000);
                }
                continue;
            }

            // 1. Drain losslessly coalesced game 0x02 / custom 0x31 state (triggers, lightbar, LEDs, classic rumble)
            bool hasState = false;
            long drainedRestoreGen;
            long drainedRumbleGen;
            lock (stateGate)
            {
                drainedRestoreGen = restoreGen;
                drainedRumbleGen = rumbleGen;
                if (hasPendingState)
                {
                    Buffer.BlockCopy(pendingBody47, 0, tickState47, 0, 47);
                    hasPendingState = false;
                    hasState = true;
                }
            }

            // Built-in full-strength adaptive trigger self-test (L2 + R2 max resistance 0x21, then clean 0x05 release)
            if (testTriggerTicksLeft > 0)
            {
                int rem = testTriggerTicksLeft--;
                if (!testTriggerActive)
                {
                    testTriggerActive = true;
                    touchedTriggers = true;
                    lock (stateGate) hasLastPassthrough = false;
                    Array.Clear(scratch47);
                    scratch47[0] = 0x04 | 0x08;
                    scratch47[1] = 0x40; // motor_power_reduction = 0x00 (100% trigger force)
                    scratch47[36] = 0x00;
                    var strong = new TriggerSetting(TriggerStyle.Constant, Start: 10, Strength: 100);
                    strong.Encode(scratch47.AsSpan(10, 11));
                    strong.Encode(scratch47.AsSpan(21, 11));
                    if (!hasState) Array.Clear(tickState47);
                    MergeStateBody47(tickState47, scratch47);
                    hasState = true;
                }
                else if (rem == 1)
                {
                    testTriggerActive = false;
                    lock (stateGate) hasLastPassthrough = false;
                    Array.Clear(scratch47);
                    scratch47[0] = 0x04 | 0x08;
                    scratch47[10] = 0x05;
                    scratch47[21] = 0x05;
                    if (!hasState) Array.Clear(tickState47);
                    MergeStateBody47(tickState47, scratch47);
                    hasState = true;
                }
            }

            // 2. Capture ONE atomic per-tick audio/routing/mic snapshot under stateGate so concurrent
            // UpdateConfig / UAC callbacks can never tear route vs volume (e.g. Headphone 10% -> Speaker 100%)
            // or lose a mid-flight mic-mute update. Lock is released immediately before any DSP/Opus/HID I/O.
            int curInvGen = Volatile.Read(ref hwAudioInvalidateGen);
            if (curInvGen != seenHwAudioInvalidateGen)
            {
                seenHwAudioInvalidateGen = curInvGen;
                hwAudioState.Invalidate();
            }
            bool testingHaptics = testHapticsTicksLeft > 0;
            bool testingSpeaker = testSpeakerTicksLeft > 0;
            BtAudioConfigSnapshot tickAudioSnap;
            lock (stateGate)
            {
                if (wasTestingSpeaker && !testingSpeaker)
                    audioCfg.BumpGen();
                tickAudioSnap = audioCfg.CaptureSnapshot();
            }
            var tickRoute = tickAudioSnap.Route;
            int tickRouteInt = (int)tickRoute;
            bool tickIsHeadset = tickRoute == BtAudioRoute.Headphone;
            int effSpeakerVol = tickAudioSnap.SpeakerVolPct;
            bool effMicMuted = tickAudioSnap.MicMuted;
            int tickMicPct = tickAudioSnap.MicVolPct;
            int tickAudioVolTarget = testingSpeaker && effSpeakerVol == 0 ? 85 : effSpeakerVol;
            if (wasTestingSpeaker && !testingSpeaker)
            {
                // Restore configured speaker routing/volume and reset resampler BEFORE PopAudioFrame primes fresh audio
                // so a newly armed 20 ms fade-in is never erased.
                needVoiceCoilInit = true;
                hasBatchFrame0 = false;
                resamplerState = default;
            }
            wasTestingSpeaker = testingSpeaker;
            bool wantAudioPath = (testingSpeaker || effSpeakerVol > 0) && encoder.IsAvailable;

            // Snapshot both ring write cursors atomically so audio & haptics stay locked to the exact same 4ch USB callback.
            int snapAw, snapHw;
            lock (ringCursorGate)
            {
                snapAw = audWrite;
                snapHw = hapWrite;
            }

            bool gotAud = false;
            int audFrames = 0;
            int audRemain = 0;
            bool audTrimmed = false;
            bool audJustPrimed = false;
            if (wantAudioPath && !testingSpeaker)
            {
                bool wasPrimed = audioPrimed;
                gotAud = PopAudioFrame(audioRing, ref audRead, ref snapAw, audInBuf, audioStreaming, ref audioPrimed,
                    out audFrames, out bool audUnderrun, out audTrimmed, out audRemain);
                ringLevelMs = audRemain * 1000 / 48000;
                if (audUnderrun)
                {
                    Interlocked.Increment(ref audioUnderruns);
                    recoveringFromUnderrun = true;
                    // Unconditionally reset HPF & cubic history on real underrun even if LastOutL/R already decayed to 0
                    // (prevents DC-plateau residual SpkHpX from exploding on the first recovery sample).
                    resamplerState.HasHistory = false;
                    resamplerState.SpkHpX = 0;
                    resamplerState.SpkHpY = 0;
                }
                if (audTrimmed)
                {
                    Interlocked.Increment(ref audioTrims);
                    // Hard jump skipped PCM samples: reset cubic interpolation history, flush staged half-pair, and apply a 2 ms de-click fade.
                    hasBatchFrame0 = false;
                    resamplerState.HasHistory = false;
                    resamplerState.SpkHpX = 0;
                    resamplerState.SpkHpY = 0;
                    resamplerState.FadeInRemaining = AudioUnderrunFadeSamples;
                    resamplerState.FadeInTotal = AudioUnderrunFadeSamples;
                }
                audJustPrimed = !wasPrimed && audioPrimed;
                if (audJustPrimed)
                {
                    // Mid-stream underrun recovery uses a crisp 2 ms de-click ramp instead of a 20 ms fade-in swell
                    // so brief USB/scheduler jitter never causes audible volume-pumping ("时大时小").
                    int fadeLen = recoveringFromUnderrun ? AudioUnderrunFadeSamples : AudioFadeInSamples;
                    resamplerState.FadeInRemaining = fadeLen;
                    resamplerState.FadeInTotal = fadeLen;
                    recoveringFromUnderrun = false;
                }
            }
            else if (testingSpeaker)
            {
                // Keep discarding incoming game audio while speaker self-test plays so stale audio cannot accumulate.
                Volatile.Write(ref audRead, snapAw);
                audioPrimed = false;
                recoveringFromUnderrun = false;
                ringLevelMs = 0;
            }
            else if (!wantAudioPath)
            {
                // Speaker/headphone muted (0%) or Opus unavailable: keep audio ring drained so idleSleep isn't blocked.
                Volatile.Write(ref audRead, snapAw);
                audioPrimed = false;
                recoveringFromUnderrun = false;
                resamplerState = default;
                ringLevelMs = 0;
            }

            bool gotHap;
            if (wantAudioPath && !testingSpeaker && audioStreaming)
            {
                // Keep 4ch haptics phase-aligned with audio: wait while audio pre-buffers, realign cursor on prime/trim,
                // and consume the exact same frame count (510/512/514) each tick!
                if (gotAud && audFrames > 0)
                {
                    gotHap = PopHapticsAligned(hapticRing, ref hapRead, ref snapHw, hap512, audFrames,
                        realignToTarget: audJustPrimed || audTrimmed, targetRemainAfterPop: audRemain, hardTrimLimit: AudioHardTrimFrames);
                }
                else
                {
                    gotHap = false;
                }
            }
            else
            {
                gotHap = PopHapticsFrame(hapticRing, ref hapRead, ref snapHw, hap512, TickInputFrames,
                    targetCushion: TickInputFrames, hardTrimLimit: TickInputFrames * 5);
            }
            if (!gotHap) Array.Clear(hap512);

            if (testingHaptics)
            {
                int rem = testHapticsTicksLeft--;
                bool leftHalf = rem > 38;
                for (int i = 0; i < TickInputFrames; i++)
                {
                    short sample = (short)(Math.Sin(testPhaseHap) * 28000);
                    testPhaseHap += 2.0 * Math.PI * 190.0 / 48000.0;
                    hap512[i * 2] = leftHalf ? sample : (short)0;
                    hap512[i * 2 + 1] = leftHalf ? (short)0 : sample;
                }
                gotHap = true;
                hapticPeakPct = 85;
            }

            if (testingSpeaker)
            {
                testSpeakerTicksLeft--;
                for (int i = 0; i < TickInputFrames; i++)
                {
                    short sample = (short)(Math.Sin(testPhaseAud) * 20000);
                    testPhaseAud += 2.0 * Math.PI * 440.0 / 48000.0;
                    audInBuf[i * 2] = sample;
                    audInBuf[i * 2 + 1] = sample;
                }
                gotAud = true;
                audFrames = TickInputFrames;
                audioPeakPct = 60;
            }

            int rumbleScale = testingHaptics ? Math.Max(cfgRumblePct, 80) : cfgRumblePct;
            bool hapNonSilent = false;
            if (rumbleScale <= 0)
            {
                if (hapFilterActive) { lpfL = default; lpfR = default; hapFilterActive = false; }
                Array.Clear(hap64);
            }
            else if (gotHap)
            {
                hapFilterActive = true;
                hapNonSilent = DownsampleHaptics512To32(hap512, hap64, rumbleScale * 0.01, ref lpfL, ref lpfR);
                if (!hapNonSilent) Array.Clear(hap64);
            }
            else if (hapFilterActive && hapHoldTicks > 0)
            {
                // Advance biquad & error state across brief underrun gaps with zeros so filter tail decays naturally instead of freezing.
                hapNonSilent = DownsampleHaptics512To32(hap512, hap64, rumbleScale * 0.01, ref lpfL, ref lpfR);
                if (!hapNonSilent) Array.Clear(hap64);
            }
            else
            {
                if (hapFilterActive) { lpfL = default; lpfR = default; hapFilterActive = false; }
                Array.Clear(hap64);
            }

            // Implicit bandwidth switch: Effective Speaker == 0% => Haptics-only (0x32/0x33), > 0% => Audio+Haptics (0x36/0x39).
            // When DualFusion slider is "Auto" (-1), follow Windows UAC speaker volume/mute seamlessly!
            long tickNowMs = Environment.TickCount64;
            bool audioSuppressed = streamBackoff.IsAudioSuppressed(tickNowMs);
            if (wasAudioSuppressed && !audioSuppressed)
            {
                // Arm a 20 ms fade-in and unconditionally clear HPF/cubic history when 0x39 audio resumes after backoff.
                resamplerState.HasHistory = false;
                resamplerState.SpkHpX = 0;
                resamplerState.SpkHpY = 0;
                resamplerState.FadeInRemaining = AudioFadeInSamples;
                resamplerState.FadeInTotal = AudioFadeInSamples;
            }
            wasAudioSuppressed = audioSuppressed;
            bool tickSpeakerRightOnly = !testingSpeaker && tickAudioSnap.SpeakerRightChannelOnly;
            if (tickRouteInt != lastAudioRoute || tickSpeakerRightOnly != lastSpeakerRightOnly)
            {
                lastAudioRoute = tickRouteInt;
                lastSpeakerRightOnly = tickSpeakerRightOnly;
                resamplerState.SpkHpX = 0;
                resamplerState.SpkHpY = 0;
            }
            bool wantAudio = wantAudioPath && (gotAud || audioStreaming || audioHoldTicks > 0);
            bool audNonSilent = false;
            if (wantAudio && gotAud && audFrames > 0)
            {
                double volGain = ComputeSafePcmStreamGain(tickAudioVolTarget, tickRoute, in hwAudioState);
                audNonSilent = ResampleContinuousTo480(audInBuf, audFrames, aud480, volGain, ref resamplerState,
                    speakerConditioning: tickRoute == BtAudioRoute.Speaker,
                    speakerRightOnly: tickSpeakerRightOnly);
            }
            else
            {
                HandleAudioGapOrUnderrun(aud480, ref resamplerState, clearAll: !audioStreaming && audioHoldTicks == 0);
            }
            bool duplexMic = IsMicDuplexActive;

            int activeAudioHoldover = tickIsHeadset
                ? HeadphoneHoldoverTicks
                : SpeakerHoldoverTicks;
            if (!wantAudioPath) audioHoldTicks = 0;
            else if (audNonSilent || testingSpeaker) audioHoldTicks = activeAudioHoldover;
            else if (audioHoldTicks > 0) audioHoldTicks--;

            if (hapNonSilent || testingHaptics) hapHoldTicks = HapticsHoldoverTicks;
            else if (hapHoldTicks > 0) hapHoldTicks--;

            // 3. Merge voice-coil & audio routing/DAC updates:
            // - Actuator ownership restore (0x01) still respects classicRumbleLatched so active classic rumble is never killed.
            // - Audio routing & DAC volume updates (0xF0 + audio_control2=0x00) are DECOUPLED from classicRumbleLatched so
            //   headphone/speaker volume adjustments & route switches transmit immediately even during continuous classic rumble!
            if (classicRumbleLatched)
                hapHoldTicks = 0;
            hapticsCoilActive = !classicRumbleLatched && (hapNonSilent || testingHaptics || hapHoldTicks > 0);
            if ((hapNonSilent || testingHaptics) && classicRumbleModeLatched && !classicRumbleLatched)
                needVoiceCoilInit = true;
            bool tickHasLiveClassicRumble = hasState && Reports.IsClassicRumbleCommand(tickState47);
            bool allowVoiceCoilNow = (!classicRumbleLatched && (!voiceCoilActive || needVoiceCoilInit)) || explicitVoiceCoilRestore;
            bool audioActiveOrConfigured = wantAudio || audioHoldTicks > 0 || duplexMic || testingSpeaker || hwAudioState.Confirmed || audioStreaming;
            bool hwMismatch = audioActiveOrConfigured && !hwAudioState.Matches(tickRoute, tickAudioVolTarget, effMicMuted, tickMicPct, tickAudioSnap.Gen);
            bool freshAudioConfigGen = tickAudioSnap.Gen != lastAttemptedAudioConfigGen;
            bool wantVoiceCoilInit = (hapNonSilent || audNonSilent || duplexMic || needVoiceCoilInit || explicitVoiceCoilRestore) && allowVoiceCoilNow;
            bool wantAudioOnlyConfig = audioActiveOrConfigured && hwMismatch && (freshAudioConfigGen || tickNowMs >= nextAudioConfigRetryMs);
            bool didVoiceCoilInit = false;
            long sentAudioConfigGen = 0;
            if (wantVoiceCoilInit)
            {
                bool commitVoiceCoilInit = false;
                // Linearize voice-coil ownership transition under stateGate so a concurrent non-zero classic rumble
                // arriving on EnqueueStatePassthrough can never have its voiceCoilActive=false clobbered back to true.
                lock (stateGate)
                {
                    bool restoredSinceDrain = restoreGen != drainedRestoreGen;
                    bool staleOrZeroTickRumble = !tickHasLiveClassicRumble || restoredSinceDrain || (tickState47[2] == 0 && tickState47[3] == 0);
                    bool newerNonZeroRumble = rumbleGen != drainedRumbleGen;
                    bool allowCommit = explicitVoiceCoilRestore || (!classicRumbleLatched && !newerNonZeroRumble);
                    if (staleOrZeroTickRumble && allowCommit)
                    {
                        if (explicitVoiceCoilRestore)
                            drainedRumbleGen = rumbleGen;
                        voiceCoilActive = true;
                        needVoiceCoilInit = false;
                        explicitVoiceCoilRestore = false;
                        commitVoiceCoilInit = true;
                    }
                }
                if (commitVoiceCoilInit)
                {
                    if (tickHasLiveClassicRumble)
                    {
                        tickState47[0] = (byte)(tickState47[0] & ~0x03);
                        tickState47[38] = (byte)(tickState47[38] & ~0x0C);
                        tickState47[2] = 0;
                        tickState47[3] = 0;
                        tickHasLiveClassicRumble = false;
                    }
                    Reports.FillBtAudioRouteAndVolumeBody(
                        scratch47,
                        tickRoute,
                        tickAudioVolTarget,
                        effMicMuted,
                        tickMicPct,
                        includeVoiceCoilRestore: true);
                    if (!hasState) Array.Clear(tickState47);
                    MergeStateBody47(tickState47, scratch47);
                    hasState = true;
                    didVoiceCoilInit = true;
                    sentAudioConfigGen = tickAudioSnap.Gen;
                    lastAttemptedAudioConfigGen = tickAudioSnap.Gen;
                }
            }
            if (!didVoiceCoilInit && wantAudioOnlyConfig)
            {
                // Classic rumble is active/latched, so do NOT touch actuator ownership bits (0x01/0x02/motors),
                // but still push audio routing, DAC volumes (b[4]/b[5]), mic state, and 0 dB speaker preamp (b[37]=0)!
                Reports.FillBtAudioRouteAndVolumeBody(
                    scratch47,
                    tickRoute,
                    tickAudioVolTarget,
                    effMicMuted,
                    tickMicPct,
                    includeVoiceCoilRestore: false);
                if (!hasState) Array.Clear(tickState47);
                MergeStateBody47(tickState47, scratch47);
                hasState = true;
                sentAudioConfigGen = tickAudioSnap.Gen;
                lastAttemptedAudioConfigGen = tickAudioSnap.Gen;
            }

            // Enforce physical packet separation between RELEASE_LEDS (0x08) and non-zero player LEDs (0x10):
            // send RELEASE_LEDS first and requeue player LEDs underneath any newer state only once 0x08 succeeds.
            bool hasDeferredPlayerLed = hasState && SplitReleaseLedsAndNonZeroPlayerLed(tickState47, deferredPlayer47);

            void HandleStateWriteOutcome(WriteOutcome outcome)
            {
                if (!hasState) return;
                bool stateWasClassicRumble = Reports.IsClassicRumbleCommand(tickState47);
                bool stateWasAudioRestore = Reports.IsAudioHapticsRestore(tickState47);
                bool stateWasMotorStop = stateWasClassicRumble && tickState47[2] == 0 && tickState47[3] == 0;
                bool stateWasVoiceCoilInit = stateWasAudioRestore && (tickState47[0] & 0xF0) == 0xF0;
                bool stateHadAudioConfig = (tickState47[0] & 0xF0) == 0xF0;
                // Only physically confirmed synchronous delivery (WriteOutcome.Ok) advances confirmed hardware audio DAC/route/mic!
                if (outcome == WriteOutcome.Ok &&
                    TryExtractConfirmedAudioState(tickState47, out var confRoute, out int confVolPct, out byte confDacByte, out bool confMicMuted, out byte confMicVolByte))
                {
                    hwAudioState.OnConfirmed(confRoute, confVolPct, confDacByte, confMicMuted, confMicVolByte, sentAudioConfigGen);
                    nextAudioConfigRetryMs = 0;
                }
                if (outcome is WriteOutcome.Ok or WriteOutcome.Queued)
                {
                    lock (stateGate)
                    {
                        stateRetryCount = 0;
                        loggedStateRetryExhausted = false;
                        bool newerRumbleArrived = rumbleGen != drainedRumbleGen || (hasPendingState
                            && Reports.IsClassicRumbleCommand(pendingBody47)
                            && (pendingBody47[2] != 0 || pendingBody47[3] != 0));
                        if ((stateWasVoiceCoilInit || stateWasAudioRestore) && !newerRumbleArrived)
                        {
                            classicRumbleLatched = false;
                            classicRumbleModeLatched = false;
                        }
                        else if (stateWasMotorStop && !newerRumbleArrived)
                        {
                            classicRumbleLatched = false;
                        }
                        if (hasDeferredPlayerLed && outcome == WriteOutcome.Ok && !disposed)
                            RequeueFailedState47(pendingBody47, ref hasPendingState, deferredPlayer47);
                    }
                }
                else if (outcome == WriteOutcome.Busy && !disposed)
                {
                    // Previous I/O is still completing: preserve pending stop/state WITHOUT consuming retry budget,
                    // stripping stale classic/enhanced rumble if a newer restore arrived while in flight.
                    lock (stateGate)
                    {
                        if (hasDeferredPlayerLed)
                            MergeStateBody47(tickState47, deferredPlayer47);
                        if (restoreGen != drainedRestoreGen && Reports.IsClassicRumbleCommand(tickState47))
                        {
                            tickState47[0] = (byte)(tickState47[0] & ~0x03);
                            tickState47[38] = (byte)(tickState47[38] & ~0x0C);
                            tickState47[2] = 0;
                            tickState47[3] = 0;
                        }
                        if (tickState47[0] != 0 || tickState47[1] != 0 || tickState47[38] != 0)
                            RequeueFailedState47(pendingBody47, ref hasPendingState, tickState47);
                    }
                }
                else if (!disposed)
                {
                    bool logExhausted = false;
                    lock (stateGate)
                    {
                        hasLastPassthrough = false;
                        if (hasDeferredPlayerLed)
                            MergeStateBody47(tickState47, deferredPlayer47);
                        if (restoreGen != drainedRestoreGen && Reports.IsClassicRumbleCommand(tickState47))
                        {
                            tickState47[0] = (byte)(tickState47[0] & ~0x03);
                            tickState47[38] = (byte)(tickState47[38] & ~0x0C);
                            tickState47[2] = 0;
                            tickState47[3] = 0;
                        }
                        if (tickState47[0] != 0 || tickState47[1] != 0 || tickState47[38] != 0)
                        {
                            if (stateRetryCount < 5)
                            {
                                stateRetryCount++;
                                RequeueFailedState47(pendingBody47, ref hasPendingState, tickState47);
                            }
                            else
                            {
                                if (stateWasVoiceCoilInit) voiceCoilActive = false;
                                if (stateHadAudioConfig) nextAudioConfigRetryMs = Environment.TickCount64 + 1000;
                                if ((tickState47[1] & 0x10) != 0) Interlocked.Increment(ref playerLedDropGen);
                                if (!loggedStateRetryExhausted)
                                {
                                    loggedStateRetryExhausted = true;
                                    logExhausted = true;
                                }
                            }
                        }
                    }
                    if (logExhausted)
                        Log.Write("蓝牙反馈状态连续写入失败已达重试上限（新指令到来时将自动重置重试）");
                }
            }

            // 4. Send unified Bluetooth output packet(s) with a single monotonic seq:
            // Active audio+haptics uses Sony's official 547-byte batched Report 0x39 (2 frames / 21.333 ms = 46.875 pkt/s),
            // halving Windows hidbth radio rate & bandwidth (410 -> 205 kbps) with zero wasted pad bytes and zero 0x90 layout mutation.
            // State updates (0x31) ride in the quiet 10.67 ms odd-tick gap between 0x39 carriers (matches DS5_Bridge output_scheduler).
            bool stateNeedsSync = hasState && !IsCosmeticRgbOnlyState47(tickState47);
            bool deferEvenToOdd = hasState && !hasDeferredPlayerLed && ShouldDeferToOddTick47(tickState47);
            bool useAudioReport39 = ShouldUseReport39ForTick(
                wantAudioPath, wantAudio, audioHoldTicks, duplexMic, audioSuppressed,
                hasBatchFrame0, batchFrame0Headset, tickIsHeadset);
            if (!useAudioReport39 && !audioSuppressed)
                streamBackoff.RecordAudio39Inactive();
            if (useAudioReport39)
            {
                silentTicks = 0;
                bool isHeadset = tickIsHeadset;
                if (!hasBatchFrame0 || batchFrame0Headset != isHeadset)
                {
                    // Stage raw 480-sample stereo PCM for frame 0 WITHOUT calling the stateful Opus encoder yet;
                    // both frames are encoded together on the paired tick so switching channel mode or dropping
                    // a half-batch can never desynchronize Opus encoder vs controller decoder state.
                    Buffer.BlockCopy(hap64, 0, batchHap0, 0, hap64.Length);
                    Buffer.BlockCopy(aud480, 0, batchAudPcm0, 0, aud480.Length * sizeof(short));
                    hasBatchFrame0 = true;
                    batchFrame0Headset = isHeadset;
                    batchFrame0RightOnly = tickSpeakerRightOnly;
                    // Odd tick (no 0x39 emitted): ideal quiet slot for pending 0x31 state (sync for player LEDs/urgent, async for RGB).
                    if (hasState)
                    {
                        Array.Clear(txBuf);
                        int nextSeq = seqBt;
                        Reports.WriteBtState31(txBuf, nextSeq++, tickState47);
                        InputStream.BtStreamCompletionBatch stCompletions = default;
                        var stOutcome = stateNeedsSync
                            ? SafeWriteSync(txBuf, btWriteLen, ref packets31, out stCompletions)
                            : SafeWriteStreaming(txBuf, btWriteLen, ref packets31, out stCompletions);
                        if (stCompletions.HasAny) ApplyStreamingCompletions(in stCompletions, Environment.TickCount64);
                        if (stOutcome is WriteOutcome.Ok or WriteOutcome.Queued) seqBt = nextSeq;
                        HandleStateWriteOutcome(stOutcome);
                    }
                    continue;
                }

                hasBatchFrame0 = false;
                bool audioSuppressedAfterState = false;
                if (hasState)
                {
                    if (!deferEvenToOdd)
                    {
                        // Urgent state (triggers/rumble/voice-coil init/audio config/RELEASE_LEDS): send 0x31 BEFORE 0x39 so 0x39 stays async in the pool.
                        Array.Clear(txBuf);
                        int nextSeq = seqBt;
                        Reports.WriteBtState31(txBuf, nextSeq++, tickState47);
                        var stOutcome = SafeWriteSync(txBuf, btWriteLen, ref packets31, out var stDrained);
                        long afterStMs = Environment.TickCount64;
                        if (stDrained.HasAny) ApplyStreamingCompletions(in stDrained, afterStMs);
                        if (stOutcome == WriteOutcome.Ok) seqBt = nextSeq;
                        HandleStateWriteOutcome(stOutcome);
                        // Recheck 0x39 audio eligibility immediately after applying stDrained so a fourth audio
                        // failure drained by urgent 0x31 suppresses 0x39 on the very same tick.
                        if (streamBackoff.IsAudioSuppressed(afterStMs))
                        {
                            wasAudioSuppressed = true;
                            tickNowMs = afterStMs;
                            audioSuppressedAfterState = true;
                        }
                    }
                    else
                    {
                        // Cosmetic RGB or standalone player-LED update: merge underneath pending state for the next odd tick
                        // (10.67 ms later) so it never collides with 0x39 AND still delivers synchronously on the odd tick for 0x10.
                        lock (stateGate)
                        {
                            RequeueFailedState47(pendingBody47, ref hasPendingState, tickState47);
                        }
                    }
                    hasState = false;
                    stateNeedsSync = false;
                }

                if (!audioSuppressedAfterState)
                {
                    short[] frame0Pcm = (!isHeadset && batchFrame0RightOnly != tickSpeakerRightOnly)
                        ? silentAud480
                        : batchAudPcm0;
                    int enc0 = encoder.Encode48kStereo10ms(frame0Pcm, batchOpus0);
                    int enc1 = enc0 > 0 ? encoder.Encode48kStereo10ms(aud480, opus200) : 0;
                    if (enc0 > 0 && enc1 > 0)
                    {
                        // Enforce minimum physical submission spacing between consecutive 2-frame 0x39 packets even after a long sync 0x31 write.
                        if (lastReport39SubmitTs != 0)
                        {
                            long nowPre39 = Stopwatch.GetTimestamp();
                            long gapRemain = (lastReport39SubmitTs + minReport39Gap) - nowPre39;
                            if (gapRemain > 0)
                            {
                                double gapMs = gapRemain * 1000.0 / Stopwatch.Frequency;
                                if (gapMs > 0.2)
                                {
                                    if (waitTimer != null && tickWaits != null && waitTimer.ArmRelativeMs(gapMs))
                                    {
                                        if (WaitHandle.WaitAny(tickWaits) == 0) break;
                                    }
                                    else if (stop.WaitOne(Math.Max(1, (int)Math.Ceiling(gapMs))))
                                    {
                                        break;
                                    }
                                }
                            }
                        }
                        int nextSeq39 = seqBt;
                        int nextAudioCnt = audioPacketCounter;
                        BuildReport39(txBuf, ref nextSeq39, ref nextAudioCnt, batchHap0, hap64, batchOpus0, opus200, isHeadset, duplexMic);
                        var outcome = SafeWriteStreaming(txBuf, btWriteLen, ref packets39, out var c39);
                        long after39Ms = Environment.TickCount64;
                        ApplyStreamingCompletions(in c39, after39Ms);
                        if (outcome is WriteOutcome.Ok or WriteOutcome.Queued)
                        {
                            long submitTs = Stopwatch.GetTimestamp();
                            nextTick = ComputePostSubmitNextTick(nextTick, submitTs, tickStep, minTickGap, minReport39Gap, lastReport39SubmitTs);
                            lastReport39SubmitTs = submitTs;
                            seqBt = nextSeq39;
                            audioPacketCounter = nextAudioCnt;
                            // Only confirmed synchronous delivery (FallbackSync -> Ok) advances 0x39 Ok immediately;
                            // overlapped async Queued writes advance policy when their slot actually completes.
                            if (outcome == WriteOutcome.Ok)
                            {
                                streamBackoff.RecordAudio39Ok(after39Ms);
                                if (streamBackoff.AudioBackoffLevel == 0)
                                    lastAudioBackoffDurMs = 0;
                            }
                        }
                        else if (outcome == WriteOutcome.Busy)
                        {
                            streamBackoff.RecordAudio39Busy();
                        }
                        else if (outcome == WriteOutcome.FailedSync)
                        {
                            if (streamBackoff.RecordAudio39Failed(after39Ms, out long audioBackoffMs))
                                MaybeLogAudioBackoff(audioBackoffMs, after39Ms);
                        }
                        continue;
                    }
                }
            }
            hasBatchFrame0 = false;

            bool haptics32Suppressed = streamBackoff.IsHaptics32Suppressed(tickNowMs);
            if ((duplexMic || (!classicRumbleLatched && (hapNonSilent || hapHoldTicks > 0))) && !haptics32Suppressed)
            {
                silentTicks = 0;
                int nextSeq32 = seqBt;
                int nextAudioCnt32 = audioPacketCounter;
                // 0x32 (haptics-only) and 0x33 (state+haptics) share both the 0x32 haptics backoff streak and the
                // monotonic audioPacketCounter with 0x39 so 0x32 <-> 0x39 transitions never jump the controller DSP counter.
                if (hasState)
                    BuildReport33WithState(txBuf, ref nextSeq32, ref nextAudioCnt32, tickState47, hap64, duplexMic);
                else
                    BuildReport32(txBuf, ref nextSeq32, ref nextAudioCnt32, hap64, duplexMic);
                InputStream.BtStreamCompletionBatch c32 = default;
                var outcome = stateNeedsSync
                    ? SafeWriteSync(txBuf, btWriteLen, ref packets32, out c32)
                    : SafeWriteStreaming(txBuf, btWriteLen, ref packets32, out c32);
                long after32Ms = Environment.TickCount64;
                // Strictly apply earlier drained async completions BEFORE applying the newer synchronous 0x33 outcome (B3-R3b).
                ApplyStreamingCompletions(in c32, after32Ms);
                if (outcome is WriteOutcome.Ok or WriteOutcome.Queued)
                {
                    seqBt = nextSeq32;
                    audioPacketCounter = nextAudioCnt32;
                    if (outcome == WriteOutcome.Ok)
                        streamBackoff.RecordHaptics32Ok(after32Ms);
                }
                else if (outcome == WriteOutcome.FailedSync)
                {
                    if (streamBackoff.RecordHaptics32Failed(after32Ms, out long hapBackoffMs))
                        MaybeLogHapticsBackoff(hapBackoffMs, after32Ms);
                }
                HandleStateWriteOutcome(outcome);
            }
            else if (hasState)
            {
                int nextSeq31 = seqBt;
                int stateLen = Reports.WriteBtState31(txBuf, nextSeq31++, tickState47);
                var outcome = SafeWriteSync(txBuf, stateLen, ref packets31, out var st31Drained);
                if (st31Drained.HasAny) ApplyStreamingCompletions(in st31Drained, Environment.TickCount64);
                if (outcome == WriteOutcome.Ok) seqBt = nextSeq31;
                HandleStateWriteOutcome(outcome);
            }
            else if (!haptics32Suppressed && !classicRumbleLatched && silentTicks < 12 && (packets32 > 0 || packets36 > 0 || packets39 > 0))
            {
                // Trailing zero frames let voice coils settle cleanly before pausing BT traffic.
                silentTicks++;
                Array.Clear(hap64);
                int nextSeqTail = seqBt;
                int nextAudioCntTail = audioPacketCounter;
                BuildReport32(txBuf, ref nextSeqTail, ref nextAudioCntTail, hap64, duplexMic: false);
                var tailOutcome = SafeWriteStreaming(txBuf, btWriteLen, ref packets32, out var cTail);
                long afterTailMs = Environment.TickCount64;
                ApplyStreamingCompletions(in cTail, afterTailMs);
                if (tailOutcome is WriteOutcome.Ok or WriteOutcome.Queued)
                {
                    seqBt = nextSeqTail;
                    audioPacketCounter = nextAudioCntTail;
                    if (tailOutcome == WriteOutcome.Ok)
                        streamBackoff.RecordHaptics32Ok(afterTailMs);
                }
                else if (tailOutcome == WriteOutcome.FailedSync)
                {
                    if (streamBackoff.RecordHaptics32Failed(afterTailMs, out long hapBackoffMs))
                        MaybeLogHapticsBackoff(hapBackoffMs, afterTailMs);
                }
            }
            else
            {
                if (hapticPeakPct > 0 && !gotHap)
                {
                    hapticPeakPct = 0;
                    audioPeakPct = 0;
                }
                // Activity-gated Bluetooth Anti-Sniff keepalive: fires ONLY when no audio/haptics/state traffic
                // has been sent within the cadence window, no classic rumble / actuator transition is active,
                // and Pacer's own monotonic clock confirms antiSniffUntilMs has not expired.
                long kaNowMs = Environment.TickCount64;
                long lastOutMs = Volatile.Read(ref lastAnyOutboundWriteMs);
                if (lastOutMs > keepAlivePolicy.LastOutboundWriteMs)
                    keepAlivePolicy.RecordOutboundWrite(lastOutMs);
                long activeUntil = Interlocked.Read(ref antiSniffUntilMs);
                if (!needLightbarInit && keepAlivePolicy.ShouldSend(
                    enabled: cfgAntiSniff,
                    isBluetooth: true,
                    frameFull: true,
                    startupReady: antiSniffStartupReady,
                    classicRumbleActive: IsKeepAliveActuatorInhibited(),
                    activeUntilMs: activeUntil,
                    measuredHz: antiSniffMeasuredHz,
                    nowMs: kaNowMs))
                {
                    Array.Clear(txBuf);
                    int nextKaSeq = seqBt;
                    Reports.WriteBtKeepAlive31(txBuf, nextKaSeq++);
                    var kaOutcome = TryWriteKeepAlive31(txBuf, btWriteLen, out var kaCompletions);
                    long afterKaMs = Environment.TickCount64;
                    if (kaCompletions.HasAny) ApplyStreamingCompletions(in kaCompletions, afterKaMs);
                    if (kaOutcome == WriteOutcome.Ok)
                    {
                        seqBt = nextKaSeq;
                        Interlocked.Increment(ref packetsKeepAlive);
                        keepAlivePolicy.RecordKeepAliveSent(afterKaMs);
                        Volatile.Write(ref lastAnyOutboundWriteMs, afterKaMs);
                    }
                    else if (kaOutcome == WriteOutcome.Queued)
                    {
                        // Paces next submission while waiting for async KeepAliveOk / KeepAliveFailed confirmation.
                        seqBt = nextKaSeq;
                        keepAlivePolicy.RecordOutboundWrite(afterKaMs);
                    }
                    else if (kaOutcome == WriteOutcome.Busy)
                    {
                        // PoolFull / writeGate contention: skip cleanly until next interval without error pollution.
                        keepAlivePolicy.RecordOutboundWrite(afterKaMs);
                    }
                    else
                    {
                        keepAlivePolicy.RecordKeepAliveFailure(afterKaMs);
                    }
                }
                // Enter zero-CPU event-driven sleep once silent, with instant wake on new audio/haptics/state/mic.
                // Never block idle sleep on an unactionable audio config sync when audio/haptics/mic are inactive.
                if (!audioStreaming && !duplexMic && !explicitVoiceCoilRestore && !(needVoiceCoilInit && !classicRumbleLatched) &&
                    !(needLightbarInit && Environment.TickCount64 >= Volatile.Read(ref lightbarInitNextRetryMs)) &&
                    audioHoldTicks == 0 && hapHoldTicks == 0 &&
                    testHapticsTicksLeft == 0 && testSpeakerTicksLeft == 0 && testTriggerTicksLeft == 0 &&
                    Volatile.Read(ref hapWrite) == Volatile.Read(ref hapRead) &&
                    Volatile.Read(ref audWrite) == Volatile.Read(ref audRead))
                {
                    bool pendingNow;
                    bool newerAudioConfigArrived;
                    lock (stateGate)
                    {
                        pendingNow = hasPendingState;
                        newerAudioConfigArrived = audioCfg.ConfigGen != tickAudioSnap.Gen;
                    }
                    bool audioSyncStillNeeded = newerAudioConfigArrived ||
                        !hwAudioState.Matches(tickRoute, tickAudioVolTarget, effMicMuted, tickMicPct, tickAudioSnap.Gen);
                    bool audioRetryReady = newerAudioConfigArrived ||
                        tickAudioSnap.Gen != lastAttemptedAudioConfigGen ||
                        Environment.TickCount64 >= nextAudioConfigRetryMs;
                    if (!pendingNow && !ShouldBlockIdleForAudioConfig(audioActiveOrConfigured, audioSyncStillNeeded, audioRetryReady))
                    {
                        if (hapFilterActive) { lpfL = default; lpfR = default; hapFilterActive = false; }
                        audioPrimed = false;
                        recoveringFromUnderrun = false;
                        resamplerState = default;
                        ringLevelMs = 0;
                        streamBackoff.RecordAudio39Inactive();
                        idleSleep = true;
                    }
                }
            }
            }
        }
        finally
        {
            if (mmcssHandle != 0) { try { AvRevertMmThreadCharacteristics(mmcssHandle); } catch { } }
            if (disposed) CleanupPacerResources();
        }
    }

    // Audio-locked haptics consumer: consumes the exact same frame count (510/512/514) and realigns
    // on prime/trim to audio's exact post-pop cushion (targetRemainAfterPop) so 4ch audio and haptics have 0 skew.
    internal static bool PopHapticsAligned(
        short[] hapRing, ref int hapR, ref int hapW, short[] hapDest512,
        int audioConsumedFrames, bool realignToTarget, int targetRemainAfterPop, int hardTrimLimit)
    {
        int hr = Volatile.Read(ref hapR);
        int hw = Volatile.Read(ref hapW);
        int hAvail = hw - hr;
        if (hAvail <= 0) return false;
        if (realignToTarget || hAvail > hardTrimLimit)
        {
            int keep = audioConsumedFrames + Math.Max(0, targetRemainAfterPop);
            if (hAvail > keep)
            {
                hr = hw - keep;
                hAvail = keep;
            }
        }
        int take = Math.Min(hAvail, audioConsumedFrames);
        int copy = Math.Min(take, TickInputFrames);
        for (int i = 0; i < copy; i++)
        {
            int idx = ((hr + i) & RingMask) * 2;
            hapDest512[i * 2] = hapRing[idx];
            hapDest512[i * 2 + 1] = hapRing[idx + 1];
        }
        if (copy > 0 && copy < TickInputFrames)
        {
            // Repeat last sample across the tiny 2-frame drift-trim tail (0.04 ms) instead of hard-zeroing.
            short tailL = hapDest512[(copy - 1) * 2];
            short tailR = hapDest512[(copy - 1) * 2 + 1];
            for (int i = copy; i < TickInputFrames; i++)
            {
                hapDest512[i * 2] = tailL;
                hapDest512[i * 2 + 1] = tailR;
            }
        }
        Volatile.Write(ref hapR, hr + take);
        return copy > 0;
    }

    // Low-latency haptics ring consumer: trims extreme stalls back to targetCushion (never 0).
    internal static bool PopHapticsFrame(
        short[] hapRing, ref int hapR, ref int hapW, short[] hapDest,
        int needed, int targetCushion, int hardTrimLimit)
    {
        int hr = Volatile.Read(ref hapR);
        int hw = Volatile.Read(ref hapW);
        int hAvail = hw - hr;
        if (hAvail <= 0) return false;
        if (hAvail > hardTrimLimit)
        {
            hr = hw - (needed + targetCushion);
            hAvail = needed + targetCushion;
        }
        return DrainRingSlice(hapRing, hr, hAvail, ref hapR, hapDest, needed);
    }

    // Ring-cushion audio consumer with proportional drift-trim (510..514 -> 480, +/-0.39% pitch-transparent):
    // - Pre-buffers AudioPrebufFrames (~26.7ms) before starting playback so 480-frame (10ms) USB callbacks never beat against 512-frame (10.67ms) BT ticks.
    // - NEVER drains partial <512 frame slices and zero-pads them mid-stream (eliminates periodic click/stutter).
    // - Trims extreme >75ms stalls back to AudioTargetCushionFrames (~21.3ms remaining, NEVER 0).
    internal static bool PopAudioFrame(
        short[] audRing, ref int audR, ref int audW, short[] audDest,
        bool streaming, ref bool primed,
        out int framesPopped, out bool underrun, out bool trimmed, out int remainingFrames)
    {
        framesPopped = 0;
        underrun = false;
        trimmed = false;
        int ar = Volatile.Read(ref audR);
        int aw = Volatile.Read(ref audW);
        int avail = aw - ar;
        if (avail <= 0)
        {
            if (primed)
            {
                primed = false;
                underrun = streaming;
            }
            remainingFrames = 0;
            return false;
        }

        if (avail > AudioHardTrimFrames)
        {
            ar = aw - (TickInputFrames + AudioTargetCushionFrames);
            avail = TickInputFrames + AudioTargetCushionFrames;
            trimmed = true;
        }

        if (!primed)
        {
            if (avail >= AudioPrebufFrames || (!streaming && avail >= TickInputFrames))
            {
                primed = true;
            }
            else
            {
                if (!streaming)
                {
                    // Stream ended with only a tiny <10.6ms trailing residue: clear it so pacer can enter idleSleep.
                    Volatile.Write(ref audR, aw);
                    remainingFrames = 0;
                }
                else
                {
                    remainingFrames = avail;
                }
                return false;
            }
        }

        int want = avail > AudioFastTrimWaterFrames ? 518
            : (avail > AudioHighWaterFrames ? 514
            : (avail < AudioEmergencyLowWaterFrames ? 506
            : (avail < AudioLowWaterFrames ? 510 : TickInputFrames)));
        if (avail < want)
        {
            if (avail >= TickInputFrames)
            {
                want = TickInputFrames;
            }
            else
            {
                // True underrun (< 506 frames): keep partial frames in ring to seed next pre-buffer cushion instead of zero-padding!
                primed = false;
                underrun = streaming;
                if (!streaming)
                {
                    Volatile.Write(ref audR, aw);
                    remainingFrames = 0;
                }
                else
                {
                    remainingFrames = avail;
                }
                return false;
            }
        }

        for (int i = 0; i < want; i++)
        {
            int idx = ((ar + i) & RingMask) * 2;
            audDest[i * 2] = audRing[idx];
            audDest[i * 2 + 1] = audRing[idx + 1];
        }
        Volatile.Write(ref audR, ar + want);
        framesPopped = want;
        remainingFrames = avail - want;
        return true;
    }

    static bool DrainRingSlice(short[] ring, int r, int avail, ref int readIdx, short[] dest, int needed)
    {
        if (avail <= 0) return false;
        int take = Math.Min(avail, needed);
        for (int i = 0; i < take; i++)
        {
            int idx = ((r + i) & RingMask) * 2;
            dest[i * 2] = ring[idx];
            dest[i * 2 + 1] = ring[idx + 1];
        }
        if (take < needed)
            Array.Clear(dest, take * 2, (needed - take) * 2);
        Volatile.Write(ref readIdx, r + take);
        return true;
    }

    // ==================== PURE DSP & PACKET BUILDERS (UNIT-TESTED) ====================

    public struct BiquadState
    {
        public double HpX, HpY; // 1st-order ~6 Hz DC blocker (prevents constant PCM bias from sustaining false pulses)
        public double X1, X2, Y1, Y2;
        public double Err;      // Leaky 1st-order noise-shaped quantization error feedback for subtle micro-haptics
    }

    // 1st-order ~6 Hz DC blocker + 2nd-order Butterworth LPF (fc = 1150 Hz @ 48 kHz, Q = 0.7071) + 16:1 decimation -> 32 stereo 8-bit signed PCM frames.
    // Uses leaky 1st-order error diffusion on non-silent AC samples so subtle textures (grass hoofbeats, katana draw)
    // survive 8-bit quantization without dead-zone clipping while DC bias and true silence settle to bit-exact zero.
    public static bool DownsampleHaptics512To32(
        ReadOnlySpan<short> pcm512Stereo,
        Span<byte> out64,
        double gain,
        ref BiquadState stL,
        ref BiquadState stR)
    {
        const double hpR = 0.9992; // fc ~= 6.1 Hz @ 48 kHz (>60 dB DC rejection, >99.9% passband at >=30 Hz)
        const double b0 = 0.00512927, b1 = 0.01025853, b2 = 0.00512927;
        const double a1 = -1.78731102, a2 = 0.80782809;
        const double subtleFloor = 1e-4;

        bool active = false;
        int outIdx = 0;
        for (int i = 0; i < TickInputFrames; i++)
        {
            double rawL = pcm512Stereo[i * 2] / 32768.0;
            double inL = rawL - stL.HpX + hpR * stL.HpY;
            stL.HpX = rawL; stL.HpY = inL;
            double yL = b0 * inL + b1 * stL.X1 + b2 * stL.X2 - a1 * stL.Y1 - a2 * stL.Y2;
            stL.X2 = stL.X1; stL.X1 = inL; stL.Y2 = stL.Y1; stL.Y1 = yL;

            double rawR = pcm512Stereo[i * 2 + 1] / 32768.0;
            double inR = rawR - stR.HpX + hpR * stR.HpY;
            stR.HpX = rawR; stR.HpY = inR;
            double yR = b0 * inR + b1 * stR.X1 + b2 * stR.X2 - a1 * stR.Y1 - a2 * stR.Y2;
            stR.X2 = stR.X1; stR.X1 = inR; stR.Y2 = stR.Y1; stR.Y1 = yR;

            if ((i & 15) == 15)
            {
                double sL = Math.Clamp(yL * gain, -1.0, 1.0);
                int qL;
                if (Math.Abs(sL) < subtleFloor)
                {
                    stL.Err *= 0.5;
                    if (Math.Abs(stL.Err) < 0.05) stL.Err = 0.0;
                    qL = 0;
                }
                else
                {
                    double targetL = sL * 127.0 + stL.Err;
                    qL = Math.Clamp((int)Math.Round(targetL), -127, 127);
                    stL.Err = Math.Clamp((targetL - qL) * 0.85, -1.0, 1.0);
                }

                double sR = Math.Clamp(yR * gain, -1.0, 1.0);
                int qR;
                if (Math.Abs(sR) < subtleFloor)
                {
                    stR.Err *= 0.5;
                    if (Math.Abs(stR.Err) < 0.05) stR.Err = 0.0;
                    qR = 0;
                }
                else
                {
                    double targetR = sR * 127.0 + stR.Err;
                    qR = Math.Clamp((int)Math.Round(targetR), -127, 127);
                    stR.Err = Math.Clamp((targetR - qR) * 0.85, -1.0, 1.0);
                }

                if (qL != 0 || qR != 0) active = true;
                out64[outIdx++] = unchecked((byte)(sbyte)qL);
                out64[outIdx++] = unchecked((byte)(sbyte)qR);
            }
        }

        // Flush decaying IIR states to zero well above the IEEE 754 double subnormal threshold (~2.225e-308).
        // Per-block attenuation of hpR=0.9992 is 0.6638 and biquad pole radius^512 is ~2.6e-24, so flushing
        // below 1e-18 (-360 dBFS) guarantees zero subnormal FP stalls during silent stretches with zero audio impact.
        const double flushZero = 1e-18;
        if (Math.Abs(stL.HpY) < flushZero) stL.HpY = 0.0;
        if (Math.Abs(stL.Y1) < flushZero) stL.Y1 = 0.0;
        if (Math.Abs(stL.Y2) < flushZero) stL.Y2 = 0.0;
        if (Math.Abs(stR.HpY) < flushZero) stR.HpY = 0.0;
        if (Math.Abs(stR.Y1) < flushZero) stR.Y1 = 0.0;
        if (Math.Abs(stR.Y2) < flushZero) stR.Y2 = 0.0;

        return active;
    }

    // Smooth -3 dBFS soft-knee limiter preventing speaker clipping/crackle on loud bursts while staying
    // bit-exact transparent for normal audio below -3 dBFS (23170).
    public static short SoftLimitSample(double sample)
    {
        const double knee = 23170.0; // -3 dBFS
        const double ceil = 32767.0;
        const double headroom = ceil - knee;
        double abs = Math.Abs(sample);
        if (abs <= knee) return (short)Math.Round(sample);
        double excess = (abs - knee) / headroom;
        double limited = knee + headroom * Math.Tanh(excess);
        int val = (int)Math.Round(sample >= 0 ? limited : -limited);
        return (short)Math.Clamp(val, -32768, 32767);
    }

    internal static int MapGameSpeakerByteToPct(byte speakerVolByte)
    {
        if (speakerVolByte == 0) return 0;
        if (speakerVolByte >= 0x64) return 100;
        // Sony DualSense internal speaker DAC audible range is 0x3D..0x64 (0x00 = mute).
        // Map 0x3D..0x64 smoothly to 10..100% and non-zero linear values 0x01..0x3C to 1..10% so
        // both libScePad DAC curves and linear SDK sliders attenuate cleanly without going silent prematurely.
        if (speakerVolByte >= 0x3D)
            return Math.Clamp(10 + (int)Math.Round((speakerVolByte - 0x3D) * 90.0 / (0x64 - 0x3D)), 10, 99);
        return Math.Clamp((int)Math.Round(speakerVolByte * 10.0 / 0x3D), 1, 10);
    }

    internal readonly record struct BtAudioConfigSnapshot(
        BtAudioRoute Route,
        int SpeakerVolPct,
        bool MicMuted,
        int MicVolPct,
        long Gen,
        bool SpeakerRightChannelOnly = false);

    internal struct BtAudioConfigState
    {
        public BtAudioRoute CfgAudioRoute;
        public int CfgSpeakerVol;
        public bool CfgMicMuted;
        public bool CfgAllowBtMic;
        public int HostSpeakerPct;
        public bool HasHostSpeakerVolume;
        public bool HostSpeakerMuted;
        public int HostMicPct;
        public bool HostMicMuted;
        public sbyte GameOutputPath; // -1 = unset (stereo downmix fallback); 0=L_R_X (spk off), 1=L_L_X (spk off), 2=L_L_R (R->spk), 3=X_X_R (R->spk)
        public long LastGameRouteTickMs;
        public bool HasGameSpeakerVol;
        public int GameSpeakerPct;
        public long LastGameSpeakerVolTickMs;
        public long ConfigGen;

        public static BtAudioConfigState CreateDefault() => new()
        {
            CfgAudioRoute = BtAudioRoute.Speaker,
            CfgSpeakerVol = -1,
            CfgMicMuted = false,
            CfgAllowBtMic = false,
            HostSpeakerPct = 85,
            HasHostSpeakerVolume = false,
            HostSpeakerMuted = false,
            HostMicPct = 80,
            HostMicMuted = false,
            GameOutputPath = -1,
            LastGameRouteTickMs = 0,
            HasGameSpeakerVol = false,
            GameSpeakerPct = 100,
            LastGameSpeakerVolTickMs = 0,
            ConfigGen = 1
        };

        public bool UpdateProfile(BtAudioRoute route, int speakerVol, bool micMuted, bool allowBtMic)
        {
            bool changed = CfgAudioRoute != route || CfgSpeakerVol != speakerVol || CfgMicMuted != micMuted || CfgAllowBtMic != allowBtMic;
            CfgAudioRoute = route;
            CfgSpeakerVol = speakerVol;
            CfgMicMuted = micMuted;
            CfgAllowBtMic = allowBtMic;
            if (changed) ConfigGen++;
            return changed;
        }

        public bool UpdateHostControl(string? function, bool isMute, bool muteValue, double volumeDb)
        {
            bool changed;
            if (string.Equals(function, "microphone", StringComparison.OrdinalIgnoreCase))
            {
                if (isMute) { changed = HostMicMuted != muteValue; HostMicMuted = muteValue; }
                else { int pct = MapHostMicDbToPct(volumeDb); changed = HostMicPct != pct; HostMicPct = pct; }
            }
            else if (string.Equals(function, "speaker", StringComparison.OrdinalIgnoreCase))
            {
                if (isMute) { changed = HostSpeakerMuted != muteValue; HostSpeakerMuted = muteValue; }
                else
                {
                    int pct = MapHostSpeakerDbToPct(volumeDb);
                    changed = !HasHostSpeakerVolume || HostSpeakerPct != pct;
                    HasHostSpeakerVolume = true;
                    HostSpeakerPct = pct;
                }
            }
            else
            {
                changed = true;
            }
            if (changed) ConfigGen++;
            return changed;
        }

        public bool UpdateGameAudioControl(ReadOnlySpan<byte> usbBody47, long nowMs = 0)
        {
            if (usbBody47.Length < 8) return false;
            byte f0 = usbBody47[0];
            bool changed = false;
            if ((f0 & 0x80) != 0)
            {
                sbyte path = (sbyte)((usbBody47[7] >> 4) & 0x03);
                LastGameRouteTickMs = nowMs;
                if (GameOutputPath != path)
                {
                    GameOutputPath = path;
                    changed = true;
                }
            }
            if ((f0 & 0x20) != 0)
            {
                int pct = MapGameSpeakerByteToPct(usbBody47[5]);
                LastGameSpeakerVolTickMs = nowMs;
                if (!HasGameSpeakerVol || GameSpeakerPct != pct)
                {
                    HasGameSpeakerVol = true;
                    GameSpeakerPct = pct;
                    changed = true;
                }
            }
            if (changed) ConfigGen++;
            return changed;
        }

        public bool ResetGameAudioControl()
        {
            if (GameOutputPath < 0 && !HasGameSpeakerVol) return false;
            GameOutputPath = -1;
            LastGameRouteTickMs = 0;
            HasGameSpeakerVol = false;
            GameSpeakerPct = 100;
            LastGameSpeakerVolTickMs = 0;
            ConfigGen++;
            return true;
        }

        public bool TryExpireStaleGameAudio(long nowMs, long lastStreamStopMs, long timeoutMs = GameAudioStaleTimeoutMs)
        {
            if (GameOutputPath < 0 && !HasGameSpeakerVol) return false;
            // Only expire stale game 0x02 audio fields when a prior audio stream already closed and at least timeoutMs
            // elapsed before the new stream starts. Each field checks its OWN last-valid-flag timestamp independently so
            // exit RGB/trigger/rumble resets never renew stale mutes, and partial updates from a new game survive intact.
            if (lastStreamStopMs <= 0 || nowMs < lastStreamStopMs || (nowMs - lastStreamStopMs) < timeoutMs)
                return false;
            bool changed = false;
            if (GameOutputPath >= 0 && LastGameRouteTickMs <= lastStreamStopMs)
            {
                GameOutputPath = -1;
                LastGameRouteTickMs = 0;
                changed = true;
            }
            if (HasGameSpeakerVol && LastGameSpeakerVolTickMs <= lastStreamStopMs)
            {
                HasGameSpeakerVol = false;
                GameSpeakerPct = 100;
                LastGameSpeakerVolTickMs = 0;
                changed = true;
            }
            if (changed) ConfigGen++;
            return changed;
        }

        public void BumpGen() => ConfigGen++;

        public readonly BtAudioConfigSnapshot CaptureSnapshot()
        {
            int effSpeakerVol;
            if (HostSpeakerMuted || CfgSpeakerVol == 0)
            {
                effSpeakerVol = 0;
            }
            else if (CfgSpeakerVol < 0)
            {
                effSpeakerVol = Math.Clamp(HostSpeakerPct, 0, 100);
            }
            else if (HasHostSpeakerVolume)
            {
                effSpeakerVol = HostSpeakerPct <= 0
                    ? 0
                    : Math.Clamp((int)Math.Round(CfgSpeakerVol * HostSpeakerPct / 100.0), 1, 100);
            }
            else
            {
                effSpeakerVol = Math.Clamp(CfgSpeakerVol, 1, 100);
            }

            bool speakerRightOnly = false;
            if (CfgAudioRoute == BtAudioRoute.Speaker)
            {
                if (GameOutputPath is 0 or 1)
                {
                    effSpeakerVol = 0;
                }
                else
                {
                    if (HasGameSpeakerVol && effSpeakerVol > 0)
                    {
                        effSpeakerVol = GameSpeakerPct <= 0
                            ? 0
                            : Math.Clamp((int)Math.Round(effSpeakerVol * GameSpeakerPct / 100.0), 1, 100);
                    }
                    // Per DualSense hardware routing table (hid-playstation.c / DS5_Bridge):
                    //   0 (0x00) = L_R_X (speaker off), 1 (0x10) = L_L_X (speaker off),
                    //   2 (0x20) = L_L_R (Left -> HP, Right -> Speaker), 3 (0x30) = X_X_R (Right -> Speaker).
                    // Only fall back to 0.5*(L+R) downmix when no explicit game route has been sent (GameOutputPath < 0).
                    speakerRightOnly = GameOutputPath is 2 or 3;
                }
            }
            bool effMicMuted = CfgMicMuted || HostMicMuted;
            return new BtAudioConfigSnapshot(CfgAudioRoute, effSpeakerVol, effMicMuted, HostMicPct, ConfigGen, speakerRightOnly);
        }
    }

    internal static bool ShouldBlockIdleForAudioConfig(bool audioActiveOrConfigured, bool hasPendingAudioSync, bool retryReady = true) =>
        audioActiveOrConfigured && hasPendingAudioSync && retryReady;

    internal static byte EncodeDacVolumeByte(BtAudioRoute route, int volPct)
    {
        int v = Math.Clamp(volPct, 0, 100);
        if (v <= 0) return 0;
        return route == BtAudioRoute.Headphone
            ? (byte)(v * 0x7F / 100)
            : (byte)(0x3D + (0x64 - 0x3D) * v / 100);
    }

    internal static byte EncodeMicVolumeByte(bool micMuted, int micVolPct)
    {
        int mVol = micMuted ? 0 : Math.Clamp(micVolPct, 0, 100);
        return mVol > 0 ? (byte)Math.Clamp((int)Math.Round(mVol * 0x40 / 100.0), 1, 0x40) : (byte)0;
    }

    internal static bool TryExtractConfirmedAudioState(
        ReadOnlySpan<byte> body47,
        out BtAudioRoute route,
        out int volPct,
        out byte dacByte,
        out bool micMuted,
        out byte micVolByte)
    {
        route = BtAudioRoute.Speaker;
        volPct = 0;
        dacByte = 0;
        micMuted = false;
        micVolByte = 0;
        if (body47.Length < 38 || (body47[0] & 0xF0) != 0xF0) return false;
        bool isSpeaker = (body47[7] & 0x30) == 0x30 || ((body47[7] & 0x39) == 0x09 && body47[4] == 0 && body47[5] == 0);
        route = isSpeaker ? BtAudioRoute.Speaker : BtAudioRoute.Headphone;
        if (isSpeaker)
        {
            dacByte = body47[5];
            volPct = dacByte == 0 ? 0
                : (dacByte <= 0x3D ? 1 : Math.Clamp((int)Math.Ceiling((dacByte - 0x3D) * 100.0 / (0x64 - 0x3D)), 1, 100));
        }
        else
        {
            dacByte = body47[4];
            volPct = dacByte == 0 ? 0 : Math.Clamp((int)Math.Ceiling(dacByte * 100.0 / 0x7F), 1, 100);
        }
        micMuted = (body47[1] & 0x02) != 0 ? (body47[9] & 0x10) != 0 : body47[6] == 0;
        micVolByte = body47[6];
        return true;
    }

    internal struct BtAudioHardwareState
    {
        public bool Confirmed;
        public BtAudioRoute ConfirmedRoute;
        public int ConfirmedVolPct;
        public byte ConfirmedDacByte;
        public bool ConfirmedMicMuted;
        public byte ConfirmedMicVolByte;
        public long ConfirmedConfigGen;

        public void OnConfirmed(
            BtAudioRoute route,
            int volPct,
            byte dacByte,
            bool micMuted = false,
            byte micVolByte = 0,
            long configGen = 0)
        {
            Confirmed = true;
            ConfirmedRoute = route;
            ConfirmedVolPct = Math.Clamp(volPct, 0, 100);
            ConfirmedDacByte = dacByte;
            ConfirmedMicMuted = micMuted;
            ConfirmedMicVolByte = micVolByte;
            ConfirmedConfigGen = configGen;
        }

        public void Invalidate()
        {
            Confirmed = false;
            ConfirmedConfigGen = 0;
        }

        public readonly bool Matches(
            BtAudioRoute targetRoute,
            int targetVolPct,
            bool targetMicMuted,
            int targetMicPct,
            long currentConfigGen) =>
            Confirmed &&
            ConfirmedRoute == targetRoute &&
            ConfirmedDacByte == EncodeDacVolumeByte(targetRoute, targetVolPct) &&
            ConfirmedMicMuted == targetMicMuted &&
            ConfirmedMicVolByte == EncodeMicVolumeByte(targetMicMuted, targetMicPct) &&
            ConfirmedConfigGen == currentConfigGen;

        public readonly bool Matches(BtAudioRoute targetRoute, int targetVolPct) =>
            Confirmed && ConfirmedRoute == targetRoute && ConfirmedDacByte == EncodeDacVolumeByte(targetRoute, targetVolPct);
    }

    // Computes nominal software PCM stream gain when hardware DAC volume (b[4] headphone / b[5] speaker) is confirmed:
    // - Headphone: hardware DAC b[4] (0x00..0x7F) provides full smooth range, so software PCM stays unity (1.0)
    //   for any vol > 0, preventing quadratic double-attenuation and preserving maximum Opus SNR.
    // - Speaker: hardware DAC b[5] spans 0x3D..0x64 (audible floor at 0x3D), so software PCM holds -2.5 dB
    //   headroom (0.75) for 25..100% (preventing tiny Class-D amp clipping) and tapers smoothly to 0 below 25%.
    internal static double ComputePcmStreamGain(int effectiveVolPct, BtAudioRoute route)
    {
        int v = Math.Clamp(effectiveVolPct, 0, 100);
        if (v <= 0) return 0.0;
        if (route == BtAudioRoute.Headphone) return 1.0;
        return v >= 25 ? SpeakerHeadroomGain : SpeakerHeadroomGain * (v / 25.0);
    }

    // Hardware-confirmation-aware software PCM stream gain:
    // - While a route switch is unconfirmed (confirmed hardware route != target route), mute PCM (0.0) so
    //   speaker audio cannot blast into 3.5mm headphones (or vice versa) before 0x31 succeeds.
    // - Before initial hardware confirmation, apply conservative software scaling (v / 100, capped at SpeakerHeadroomGain
    //   for speaker) so a failed/delayed initial 0x31 can never blast full-scale audio.
    // - While a volume decrease is pending/retrying (confirmed hardware DAC volume > target volume), attenuate PCM
    //   proportionally by target / confirmed so lowering volume takes effect immediately even during classic rumble or write failure.
    internal static double ComputeSafePcmStreamGain(int targetVolPct, BtAudioRoute targetRoute, in BtAudioHardwareState hwState)
    {
        int v = Math.Clamp(targetVolPct, 0, 100);
        if (v <= 0) return 0.0;
        double baseGain = ComputePcmStreamGain(v, targetRoute);
        if (!hwState.Confirmed)
            return Math.Min(baseGain, v * 0.01);
        if (hwState.ConfirmedRoute != targetRoute)
            return 0.0;
        if (hwState.ConfirmedVolPct > v && hwState.ConfirmedVolPct > 0)
        {
            double ratio = (double)v / hwState.ConfirmedVolPct;
            return targetRoute == BtAudioRoute.Headphone
                ? ratio
                : Math.Min(baseGain, SpeakerHeadroomGain * ratio);
        }
        return baseGain;
    }

    // Smooth -5.2 dBFS knee / -1.8 dBFS ceiling soft limiter dedicated to the internal 1W mono DualSense speaker,
    // keeping peak energy well below Class-D amp saturation even on full-scale game bursts.
    internal static short SoftLimitSpeakerSample(double sample)
    {
        const double knee = 18000.0; // -5.2 dBFS
        const double ceil = 26500.0; // -1.8 dBFS
        const double headroom = ceil - knee;
        double abs = Math.Abs(sample);
        if (abs <= knee) return (short)Math.Round(sample);
        double excess = (abs - knee) / headroom;
        double limited = knee + headroom * Math.Tanh(excess);
        int val = (int)Math.Round(sample >= 0 ? limited : -limited);
        return (short)Math.Clamp(val, -26500, 26500);
    }

    internal struct ResamplerState
    {
        public short Prev0L, Prev0R;
        public short Prev1L, Prev1R;
        public short Prev2L, Prev2R;
        public bool HasHistory;
        public int FadeInRemaining;
        public int FadeInTotal;
        public double LastOutL, LastOutR;
        public double SpkHpX, SpkHpY; // 1st-order ~140 Hz HPF state for internal mono speaker conditioning
        public bool LastSpeakerRightOnly;
    }

    static double CatmullRom(double p0, double p1, double p2, double p3, double t)
    {
        double t2 = t * t;
        double t3 = t2 * t;
        return 0.5 * ((2.0 * p1)
            + (-p0 + p2) * t
            + (2.0 * p0 - 5.0 * p1 + 4.0 * p2 - p3) * t2
            + (-p0 + 3.0 * p1 - 3.0 * p2 + p3) * t3);
    }

    static void ReadSampleWithHistory(ReadOnlySpan<short> cur, int curFrames, in ResamplerState st, int idx, out double l, out double r)
    {
        if (idx >= 0 && idx < curFrames)
        {
            l = cur[idx * 2];
            r = cur[idx * 2 + 1];
        }
        else if (idx == -1) { l = st.Prev2L; r = st.Prev2R; }
        else if (idx == -2) { l = st.Prev1L; r = st.Prev1R; }
        else if (idx <= -3) { l = st.Prev0L; r = st.Prev0R; }
        else { l = cur[(curFrames - 1) * 2]; r = cur[(curFrames - 1) * 2 + 1]; }
    }

    // Continuous cross-block 4-point Catmull-Rom cubic Hermite resampler (inFrames = 506..518 -> 480 Opus frames):
    // Uses a 1-sample lookback shift with 3 historical boundary samples for exact C1 continuity across 10.67 ms ticks,
    // eliminating the 93.75 Hz block-boundary phase discontinuity and linear aliasing of stateless per-block resampling.
    // When speakerConditioning is true (internal DualSense speaker), applies mono (L+R)*0.5 downmix, ~140 Hz sub-bass
    // HPF, and -5.2/-1.8 dBFS soft limiting while leaving 3.5mm Headphone full-range stereo untouched.
    internal static bool ResampleContinuousTo480(
        ReadOnlySpan<short> inStereo,
        int inFrames,
        Span<short> out480Stereo,
        double gain,
        ref ResamplerState st,
        bool speakerConditioning = false,
        bool speakerRightOnly = false)
    {
        if (inFrames < 4 || inStereo.Length < inFrames * 2 || out480Stereo.Length < OpusInputFrames * 2)
        {
            out480Stereo.Clear();
            return false;
        }
        if (!st.HasHistory)
        {
            st.Prev0L = st.Prev1L = st.Prev2L = inStereo[0];
            st.Prev0R = st.Prev1R = st.Prev2R = inStereo[1];
            st.HasHistory = true;
            st.LastSpeakerRightOnly = speakerRightOnly;
        }
        else if (speakerConditioning && st.LastSpeakerRightOnly != speakerRightOnly)
        {
            // Clear speaker HPF memory on stereo-downmix <-> right-only switch so residual Left channel
            // energy cannot bleed transiently into the speaker after routing changes.
            st.SpkHpX = 0;
            st.SpkHpY = 0;
            st.LastSpeakerRightOnly = speakerRightOnly;
        }

        bool active = false;
        double step = (double)inFrames / OpusInputFrames;
        double lastL = 0, lastR = 0;
        for (int i = 0; i < OpusInputFrames; i++)
        {
            double pos = i * step - 1.0;
            int idx = (int)Math.Floor(pos);
            double frac = pos - idx;

            ReadSampleWithHistory(inStereo, inFrames, in st, idx - 1, out double l0, out double r0);
            ReadSampleWithHistory(inStereo, inFrames, in st, idx, out double l1, out double r1);
            ReadSampleWithHistory(inStereo, inFrames, in st, idx + 1, out double l2, out double r2);
            ReadSampleWithHistory(inStereo, inFrames, in st, idx + 2, out double l3, out double r3);

            double fade = 1.0;
            if (st.FadeInRemaining > 0)
            {
                int denom = st.FadeInTotal > 0 ? st.FadeInTotal : AudioFadeInSamples;
                fade = Math.Clamp(1.0 - (double)st.FadeInRemaining / denom, 0.0, 1.0);
                st.FadeInRemaining--;
            }
            double effGain = gain * fade;
            double l = CatmullRom(l0, l1, l2, l3, frac) * effGain;
            double r = CatmullRom(r0, r1, r2, r3, frac) * effGain;
            short sL, sR;
            if (speakerConditioning)
            {
                double mono = speakerRightOnly ? r : 0.5 * (l + r);
                double hp = SpeakerHpfPole * (st.SpkHpY + mono - st.SpkHpX);
                st.SpkHpX = mono;
                st.SpkHpY = hp;
                short sM = SoftLimitSpeakerSample(hp);
                sL = sM;
                sR = sM;
            }
            else
            {
                sL = SoftLimitSample(l);
                sR = SoftLimitSample(r);
            }
            if (Math.Abs(sL) > 8 || Math.Abs(sR) > 8) active = true;
            out480Stereo[i * 2] = sL;
            out480Stereo[i * 2 + 1] = sR;
            lastL = sL;
            lastR = sR;
        }

        st.Prev0L = inStereo[(inFrames - 3) * 2];
        st.Prev0R = inStereo[(inFrames - 3) * 2 + 1];
        st.Prev1L = inStereo[(inFrames - 2) * 2];
        st.Prev1R = inStereo[(inFrames - 2) * 2 + 1];
        st.Prev2L = inStereo[(inFrames - 1) * 2];
        st.Prev2R = inStereo[(inFrames - 1) * 2 + 1];
        st.LastOutL = lastL;
        st.LastOutR = lastR;
        return active;
    }

    internal static void HandleAudioGapOrUnderrun(Span<short> out480Stereo, ref ResamplerState st, bool clearAll = false)
    {
        if (st.LastOutL != 0 || st.LastOutR != 0)
        {
            EmitUnderrunFadeTo480(out480Stereo, ref st);
        }
        else
        {
            out480Stereo.Clear();
            // Unconditionally clear HPF and cubic history even when LastOutL/R already decayed to 0
            // (e.g., DC plateau decayed through HPF with SpkHpX != 0) so silence recovery cannot pop!
            st.SpkHpX = 0;
            st.SpkHpY = 0;
            st.HasHistory = false;
        }
        if (clearAll) st = default;
    }

    internal static void EmitUnderrunFadeTo480(Span<short> out480Stereo, ref ResamplerState st)
    {
        int fadeN = Math.Min(AudioUnderrunFadeSamples, OpusInputFrames);
        for (int i = 0; i < fadeN; i++)
        {
            double k = 1.0 - (double)(i + 1) / fadeN;
            out480Stereo[i * 2] = (short)Math.Clamp((int)Math.Round(st.LastOutL * k), -32768, 32767);
            out480Stereo[i * 2 + 1] = (short)Math.Clamp((int)Math.Round(st.LastOutR * k), -32768, 32767);
        }
        if (fadeN < OpusInputFrames)
            out480Stereo.Slice(fadeN * 2, (OpusInputFrames - fadeN) * 2).Clear();
        st.LastOutL = 0;
        st.LastOutR = 0;
        st.SpkHpX = 0;
        st.SpkHpY = 0;
        st.HasHistory = false;
    }

    // Stateless clock-ratio resampler kept for direct unit-test compatibility (exact 512/480 step).
    public static bool Resample512To480(ReadOnlySpan<short> in512Stereo, Span<short> out480Stereo, double gain)
    {
        ResamplerState st = default;
        return ResampleContinuousTo480(in512Stereo, TickInputFrames, out480Stereo, gain, ref st);
    }

    // M3b: Report 0x32 (142B logical payload, zero-padded to buffer length e.g. 547B for Windows hid.dll).
    // Verified wire format (SAxense / ds5-untethered):
    //   [0]=0x32, [1]=(seq<<4), [2..10]=0x91 0x07 (0xFE/0xFF) 0 0 0 0 <depth=0x20> <counter>,
    //   [11..12]=0x92 0x40, [13..76]=64B 3kHz s8 PCM, [138..141]=CRC32(0xA2).
    public static void BuildReport32(Span<byte> buf, ref int seq, ReadOnlySpan<byte> haptics64, bool duplexMic, byte bufferDepth = DefaultHapticsBufferDepth)
    {
        int audioCounter = (seq - 1) & 0xFF;
        BuildReport32(buf, ref seq, ref audioCounter, haptics64, duplexMic, bufferDepth);
    }

    internal static void BuildReport32(Span<byte> buf, ref int seq, ref int audioCounter, ReadOnlySpan<byte> haptics64, bool duplexMic, byte bufferDepth = DefaultHapticsBufferDepth)
    {
        buf.Clear();
        int s = seq++;
        audioCounter = (audioCounter + 1) & 0xFF;
        buf[0] = 0x32;
        buf[1] = (byte)((s & 0x0F) << 4);
        buf[2] = 0x91;
        buf[3] = 0x07;
        buf[4] = (byte)(duplexMic ? 0xFF : 0xFE);
        buf[9] = bufferDepth; // controller haptics jitter buffer depth (0x20 ~= 50ms; 0 drops all samples!)
        buf[10] = (byte)audioCounter;
        buf[11] = 0x92;
        buf[12] = 0x40;
        haptics64[..64].CopyTo(buf.Slice(13, 64));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(Report32LogicalLen - 4, 4),
            Reports.Crc(0xa2, buf[..(Report32LogicalLen - 4)]));
    }

    // M3b+: Report 0x33 (206B logical payload, zero-padded to 547B for Windows hid.dll).
    // Multiplexes 0x90 0x3F (63B controller state: adaptive triggers, LEDs, audio routing) + 0x92 0x40 (64B haptics)
    // inside ONE atomic BT packet with unified seq so rapid trigger updates NEVER collide with haptics!
    public static void BuildReport33WithState(
        Span<byte> buf,
        ref int seq,
        ReadOnlySpan<byte> state47,
        ReadOnlySpan<byte> haptics64,
        bool duplexMic,
        byte bufferDepth = DefaultHapticsBufferDepth)
    {
        int audioCounter = (seq - 1) & 0xFF;
        BuildReport33WithState(buf, ref seq, ref audioCounter, state47, haptics64, duplexMic, bufferDepth);
    }

    internal static void BuildReport33WithState(
        Span<byte> buf,
        ref int seq,
        ref int audioCounter,
        ReadOnlySpan<byte> state47,
        ReadOnlySpan<byte> haptics64,
        bool duplexMic,
        byte bufferDepth = DefaultHapticsBufferDepth)
    {
        buf.Clear();
        int s = seq++;
        audioCounter = (audioCounter + 1) & 0xFF;
        buf[0] = 0x33;
        buf[1] = (byte)((s & 0x0F) << 4);
        buf[2] = 0x91;
        buf[3] = 0x07;
        buf[4] = (byte)(duplexMic ? 0xFF : 0xFE);
        buf[9] = bufferDepth;
        buf[10] = (byte)audioCounter;
        buf[11] = 0x90; // 0x10 | 0x80 controller state subpacket
        buf[12] = 0x3F; // 63 bytes
        state47[..Math.Min(47, state47.Length)].CopyTo(buf.Slice(13, 47));
        buf[76] = 0x92;
        buf[77] = 0x40;
        haptics64[..64].CopyTo(buf.Slice(78, 64));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(Report33LogicalLen - 4, 4),
            Reports.Crc(0xa2, buf[..(Report33LogicalLen - 4)]));
    }

    // M3c: Report 0x36 (398B logical payload, zero-padded to buffer length e.g. 547B for Windows hid.dll).
    // Supports optional inline 0x90 0x3F (63B) controller state TLV (adaptive triggers, LEDs, audio init) at [11..75],
    // matching official Sony PS5 BT framing (verified in ds5_membrane_sink.c / init_probe.py)!
    public static void BuildReport36(
        Span<byte> buf,
        ref int seq,
        ReadOnlySpan<byte> haptics64,
        ReadOnlySpan<byte> opus200,
        bool headset = false,
        bool duplexMic = false,
        byte bufferDepth = MinAudioBufferDepth,
        ReadOnlySpan<byte> state47 = default)
    {
        buf.Clear();
        int s = seq++;
        buf[0] = 0x36;
        buf[1] = (byte)((s & 0x0F) << 4);
        buf[2] = 0x91;
        buf[3] = 0x07;
        buf[4] = (byte)(duplexMic ? 0xFF : 0xFE);
        byte depth = Math.Max(bufferDepth, MinAudioBufferDepth);
        buf[5] = depth;
        buf[6] = depth;
        buf[7] = depth;
        buf[8] = depth;
        buf[9] = depth;
        buf[10] = (byte)(s & 0xFF);
        int off = 11;
        if (!state47.IsEmpty)
        {
            buf[off++] = 0x90; // 0x10 | 0x80 controller state subpacket
            buf[off++] = 0x3F; // 63 bytes
            state47[..Math.Min(47, state47.Length)].CopyTo(buf.Slice(off, 47));
            off += 63;
        }
        buf[off++] = 0x92;
        buf[off++] = 0x40;
        haptics64[..64].CopyTo(buf.Slice(off, 64));
        off += 64;
        buf[off++] = (byte)(0x80 | (headset ? 0x16 : 0x13));
        buf[off++] = 0xC8;
        opus200[..200].CopyTo(buf.Slice(off, 200));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(Report36LogicalLen - 4, 4),
            Reports.Crc(0xa2, buf[..(Report36LogicalLen - 4)]));
    }

    // M3c+: Official Sony PS5 batched Bluetooth audio+haptics report 0x39 (547B native payload — 0 wasted pad bytes on Windows hidbth!).
    // Carries 2x 10.667ms frames (21.333ms / 46.875 pkt/s, halving BT radio packet rate & bandwidth vs 0x36).
    // Verified wire format (SundayMoments/DS5_Bridge audio.cpp + awalol/DS5Dongle):
    //   [0]=0x39, [1]=(seq<<4), [2..9]=0x91 0x06 (0xFE/0xFF) <depth>x4 <audioCounter+=2>,
    //   [10..11]=0xD2 0x40, [12..139]=2x64B haptics, [140..141]=(0xD6/0xD3) 0xC8, [142..541]=2x200B Opus,
    //   [542]=0x00, [543..546]=CRC32(0xA2, buf[0..543]).
    public static void BuildReport39(
        Span<byte> buf,
        ref int seq,
        ref int audioCounter,
        ReadOnlySpan<byte> haptics0,
        ReadOnlySpan<byte> haptics1,
        ReadOnlySpan<byte> opus0,
        ReadOnlySpan<byte> opus1,
        bool headset = false,
        bool duplexMic = false,
        byte bufferDepth = DefaultAudio39BufferDepth)
    {
        buf.Clear();
        int s = seq++;
        audioCounter = (audioCounter + 2) & 0xFF;
        buf[0] = 0x39;
        buf[1] = (byte)((s & 0x0F) << 4);
        buf[2] = 0x91;
        buf[3] = 0x06;
        // DualSense 0x39 declares 7 audio sections (0x7F): bit 7 MUST remain clear (0xFE misaligns the 6-byte header!);
        // bit 0 controls controller microphone duplex transport.
        buf[4] = (byte)(duplexMic ? 0x7F : 0x7E);
        byte depth = Math.Clamp(bufferDepth, (byte)0x20, (byte)0x80);
        buf[5] = depth;
        buf[6] = depth;
        buf[7] = depth;
        buf[8] = depth;
        buf[9] = (byte)audioCounter;
        buf[10] = 0xD2; // 0x12 | 0x40 (batch 2) | 0x80 (sized)
        buf[11] = 0x40; // 64 bytes per haptics frame -> 128 bytes total
        haptics0[..64].CopyTo(buf.Slice(12, 64));
        haptics1[..64].CopyTo(buf.Slice(76, 64));
        buf[140] = (byte)(0xC0 | (headset ? 0x16 : 0x13)); // 0xD6 headset / 0xD3 speaker
        buf[141] = 0xC8; // 200 bytes per Opus frame -> 400 bytes total
        opus0[..200].CopyTo(buf.Slice(142, 200));
        opus1[..200].CopyTo(buf.Slice(342, 200));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(Report39LogicalLen - 4, 4),
            Reports.Crc(0xa2, buf[..(Report39LogicalLen - 4)]));
    }

    // M3d: Pre-Frame.Parse filter for 0xD4 wireless microphone Opus uplink frames on Bluetooth 0x31 channel.
    // Verified DualSense BT layout (LinuxAudio4Dualsense5):
    //   [0]=0x31, [1]=bt hdr (low nibble != 0x01 for audio sub-frames), [2]=sub hdr, [3]=0xD4 (48 kHz mono Opus TOC),
    //   [3..len-4)=Opus packet (71 bytes), [74..78)=CRC32 (seed 0xA1).
    // Strictly requires non-gamepad low nibble != 0x01, exact 78-byte BT report length, AND valid BT input CRC32
    // so valid gamepad frames (even when LY=0xD4, RX=0xFF, RY=0xFE) and corrupt RF packets never reach Opus.
    public static bool TryExtractBtMicPacket(ReadOnlySpan<byte> rawBtInput, out ReadOnlySpan<byte> opusPacket)
    {
        opusPacket = default;
        if (rawBtInput.Length != 78 || rawBtInput[0] != 0x31) return false;
        if ((rawBtInput[1] & 0x0F) == 0x01 || rawBtInput[3] != MicSubpacketTag) return false;
        uint expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(rawBtInput.Slice(74, 4));
        if (expectedCrc != Reports.Crc(0xa1, rawBtInput[..74])) return false;
        opusPacket = rawBtInput.Slice(3, 71);
        return true;
    }

    public void ObserveNonGamepad31(ReadOnlySpan<byte> rawBtInput)
    {
        if (rawBtInput.Length < 6) return;
        if (Interlocked.Exchange(ref loggedFirstOther31, 1) == 0)
        {
            string hdr = $"{rawBtInput[0]:X2} {rawBtInput[1]:X2} {rawBtInput[2]:X2} {rawBtInput[3]:X2} {rawBtInput[4]:X2} {rawBtInput[5]:X2} (len={rawBtInput.Length})";
            micInfoOverride = "other31: " + hdr;
            Log.Write("蓝牙收到非手柄 0x31 帧：" + hdr);
        }
    }

    public void FeedMicPayload(ReadOnlySpan<byte> opusPacket, ReadOnlySpan<byte> rawHeader = default)
    {
        Interlocked.Increment(ref micPackets);
        if (Interlocked.Exchange(ref loggedFirstMicIn, 1) == 0)
        {
            string hdr = rawHeader.Length >= 6
                ? $"{rawHeader[0]:X2} {rawHeader[1]:X2} {rawHeader[2]:X2} {rawHeader[3]:X2} {rawHeader[4]:X2} {rawHeader[5]:X2}"
                : $"len={opusPacket.Length}";
            Log.Write($"蓝牙复合 DS5 收到首帧 0xD4 无线麦 Opus 包 ({hdr}, opus={opusPacket.Length}B, dec={(decoder.IsAvailable ? "ON" : "OFF")})");
        }
        if (disposed || !IsMicDuplexActive || usbAudio?.Microphone == null || opusPacket.IsEmpty) return;
        try
        {
            int decoded;
            lock (decoderGate)
            {
                if (disposed || !decoder.IsAvailable) return;
                decoded = decoder.Decode48kMono10ms(opusPacket, micMono480);
            }
            if (decoded <= 0)
            {
                micInfoOverride = $"opus_decode=0 (in={opusPacket.Length}B)";
                return;
            }
            Interlocked.Increment(ref micDecoded);
            bool effMuted = cfgMicMuted || hostMicMuted;
            int micPct = hostMicPct;
            double micGain = effMuted ? 0.0 : (micPct * 0.02); // 50% = 1.0x, 100% = 2.0x headroom
            int peak = 0;
            int outCh = Math.Clamp(usbAudio.Microphone.Channels, 1, 2);
            int byteCount = decoded * outCh * 2;
            var dst = micPcmBuf.AsSpan(0, byteCount);
            if (outCh == 2)
            {
                for (int i = 0; i < decoded; i++)
                {
                    short s = effMuted ? (short)0 : (short)Math.Clamp((int)Math.Round(micMono480[i] * micGain), -32768, 32767);
                    int a = Math.Abs((int)s);
                    if (a > peak) peak = a;
                    int off = i * 4;
                    BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(off, 2), s);
                    BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(off + 2, 2), s);
                }
            }
            else
            {
                for (int i = 0; i < decoded; i++)
                {
                    short s = effMuted ? (short)0 : (short)Math.Clamp((int)Math.Round(micMono480[i] * micGain), -32768, 32767);
                    int a = Math.Abs((int)s);
                    if (a > peak) peak = a;
                    BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(i * 2, 2), s);
                }
            }
            micPeakPct = Math.Clamp(peak * 100 / 32767, 0, 100);
            micDiagCh = outCh;
            micDiagRate = usbAudio.Microphone.SampleRateHz;
            micDiagGainPct = effMuted ? 0 : micPct;
            if (micInfoOverride.Length > 0) micInfoOverride = "";
            usbAudio.Microphone.Submit(dst);
        }
        catch (Exception ex)
        {
            micInfoOverride = $"ERR: {ex.GetType().Name}: {ex.Message}";
        }
    }

    readonly object decoderGate = new();
    int resourcesCleaned;

    void CleanupPacerResources()
    {
        if (Interlocked.Exchange(ref resourcesCleaned, 1) != 0) return;
        if (ownsEncoder) { try { encoder.Dispose(); } catch { } }
        try { waitTimer?.Dispose(); } catch { }
        try { wakeEvent.Dispose(); } catch { }
        try { stop.Dispose(); } catch { }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { stop.Set(); } catch { }
        if (usbAudio?.Output != null)
        {
            usbAudio.Output.FramesReceived -= OnUsbAudioFrames;
            usbAudio.Output.StreamingChanged -= OnOutputStreamingChanged;
        }
        if (usbAudio?.Microphone != null)
        {
            usbAudio.Microphone.StreamingChanged -= OnMicStreamingChanged;
        }
        if (usbAudio != null)
        {
            usbAudio.ControlChanged -= OnAudioControlChanged;
        }
        lock (decoderGate)
        {
            if (ownsDecoder) { try { decoder.Dispose(); } catch { } }
        }
        // Only dispose encoder & stop immediately if pacerThread actually exited;
        // otherwise RunLoop's finally cleans them up on exit to prevent native libopus use-after-free.
        if (pacerThread.Join(1500))
        {
            CleanupPacerResources();
        }
        else
        {
            disposeJoinTimedOut = true;
            Log.Write("蓝牙起搏线程关闭超时（将跳过死句柄清理写入并在后台收尾）");
        }
    }
}

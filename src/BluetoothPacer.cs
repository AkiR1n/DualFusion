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
    string LastWriteError);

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
    public const int Report32LogicalLen = 142;
    public const int Report33LogicalLen = 206;
    public const int Report36LogicalLen = 398;
    public const int WindowsBtOutputPadLen = 547;
    public const byte DefaultHapticsBufferDepth = 0x20; // ~50 ms controller DSP jitter buffer
    public const byte MinAudioBufferDepth = 0x50;       // 80 frames for smooth Opus speaker/headset playback
    public const byte MicSubpacketTag = 0xD4;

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

    // Lock-free SPSC stereo PCM rings (16-bit interleaved L/R, capacity 8192 stereo frames = ~170 ms)
    const int RingFrames = 8192;
    const int RingMask = RingFrames - 1;
    readonly short[] hapticRing = new short[RingFrames * 2];
    readonly short[] audioRing = new short[RingFrames * 2];
    int hapWrite, hapRead;
    int audWrite, audRead;

    // Losslessly coalesced 47-byte common state mailbox (never drops adaptive triggers when multiple 0x02 arrive in one tick!)
    readonly object stateGate = new();
    readonly byte[] pendingBody47 = new byte[47];
    readonly byte[] tickState47 = new byte[47];
    bool hasPendingState;
    int stateRetryCount;
    bool loggedStateRetryExhausted;
    long restoreGen;
    long rumbleGen;
    volatile bool needLightbarInit;
    volatile bool lightbarInitSent;
    long lightbarInitNextRetryMs;
    volatile bool needVoiceCoilInit;
    volatile bool explicitVoiceCoilRestore;
    volatile bool voiceCoilActive;
    volatile bool hapticsCoilActive;
    volatile bool classicRumbleLatched;
    volatile bool classicRumbleModeLatched;
    volatile bool touchedTriggers;
    volatile bool touchedLight;
    volatile bool disposeJoinTimedOut;
    volatile int cfgRumblePct = 80;
    volatile int cfgSpeakerVol = -1; // -1 = Auto, 0 = Haptics-only (0x32), 1..100 = Audio+Haptics (0x36)
    volatile int cfgAudioRoute;      // 0 = Speaker, 1 = Headphone
    volatile bool cfgMicMuted;
    volatile bool cfgAllowBtMic;
    volatile bool cfgHidHideActive;
    volatile bool cfgOverrideTriggers;
    volatile bool cfgOverrideLight;
    volatile bool cfgSuppressGameMicLed;
    volatile bool audioStreaming;
    volatile bool micStreaming;
    volatile int hostSpeakerPct = 85;
    volatile bool hostSpeakerMuted;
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

    // Live diagnostics counters (raw values stored lock-free; strings formatted lazily only in GetDebugSnapshot)
    long hid02Count, audioChunks, packets31, packets32, packets36, writeErrors, micPackets, micDecoded;
    long lastHid02Packed;
    volatile int lastAudioChannels, hapticPeakPct, audioPeakPct, micPeakPct;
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
    public bool DisposeJoinTimedOut => disposeJoinTimedOut;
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

    public BluetoothPacer(InputStream outputStream, HMUsbAudio? audio, IOpusFrameEncoder? customEncoder = null, IOpusFrameDecoder? customDecoder = null)
    {
        stream = outputStream;
        usbAudio = audio;
        ownsEncoder = customEncoder == null;
        ownsDecoder = customDecoder == null;
        IOpusFrameEncoder? createdEnc = null;
        IOpusFrameDecoder? createdDec = null;
        HighResTimerWaitHandle? createdTimer = null;
        bool subOutFrames = false, subOutStream = false, subMicStream = false, subCtrl = false;
        try
        {
            createdEnc = customEncoder ?? new NativeOpusEncoder(160000, complexity: 5);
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
                Priority = ThreadPriority.AboveNormal,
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
        LastWriteError: lastWriteError);

    public void InjectHapticsTest(int durationMs = 800)
    {
        testPhaseHap = 0;
        testHapticsTicksLeft = Math.Clamp(durationMs / 10, 10, 300);
        SignalWake();
    }

    public void InjectSpeakerTest(int durationMs = 800)
    {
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
        voiceCoilActive = false;
        needVoiceCoilInit = true;
        SignalWake();
    }

    public void UpdateConfig(Profile p, bool hidHideActive, bool micMuted, bool overrideTriggers = false, bool overrideLight = false, bool suppressGameMicLed = false)
    {
        bool routeOrVolChanged = cfgAudioRoute != (int)p.BtAudio || cfgSpeakerVol != p.Speaker || cfgMicMuted != micMuted || cfgAllowBtMic != p.AllowBtMic;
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
            cfgSpeakerVol = p.Speaker;
            cfgAudioRoute = (int)p.BtAudio;
            cfgMicMuted = micMuted;
            cfgAllowBtMic = p.AllowBtMic;
            cfgHidHideActive = hidHideActive;
            cfgOverrideTriggers = overrideTriggers;
            cfgOverrideLight = overrideLight;
            cfgSuppressGameMicLed = suppressGameMicLed;
        }
        if (routeOrVolChanged && (voiceCoilActive || IsMicDuplexActive))
        {
            needVoiceCoilInit = true;
            SignalWake();
        }
        else if (needZeroClassicRumble)
        {
            SignalWake();
        }
    }

    // Losslessly merges an incoming 47-byte common state body into an accumulated pending body so back-to-back
    // USB 0x02 packets (e.g., adaptive trigger command followed 2 ms later by LED/rumble packet) NEVER drop triggers!
    public static void MergeStateBody47(Span<byte> target47, ReadOnlySpan<byte> incoming47)
    {
        if (incoming47.Length < 4 || target47.Length < 47) return;
        byte f0 = incoming47[0];
        byte f1 = incoming47[1];
        byte f2 = incoming47.Length > 38 ? incoming47[38] : (byte)0;
        target47[0] |= f0;
        target47[1] |= f1;
        target47[38] |= f2;

        if ((f0 & 0x03) != 0 || (f2 & 0x04) != 0)
        {
            target47[2] = incoming47[2];
            target47[3] = incoming47[3];
        }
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

    public void EnqueueStatePassthrough(ReadOnlySpan<byte> usbBody47)
    {
        if (disposed || usbBody47.Length < 4) return;
        Interlocked.Increment(ref hid02Count);
        byte rTrig = usbBody47.Length > 10 ? usbBody47[10] : (byte)0;
        byte lTrig = usbBody47.Length > 21 ? usbBody47[21] : (byte)0;
        long packed = usbBody47[0] | ((long)rTrig << 8) | ((long)lTrig << 16) | ((long)usbBody47[2] << 24) | ((long)usbBody47[3] << 32) | (1L << 40);
        Interlocked.Exchange(ref lastHid02Packed, packed);
        if (Interlocked.Exchange(ref loggedFirstHidOut, 1) == 0)
            Log.Write($"蓝牙复合 DS5 收到首帧游戏 0x02 输出 ({FormatPackedHid02(packed)})");
        bool hasGameRumbleFlag = (usbBody47[0] & 0x03) != 0 || (usbBody47.Length > 38 && (usbBody47[38] & 0x04) != 0);
        bool isZeroFlagRestore = usbBody47[0] == 0 && usbBody47[1] == 0 && (usbBody47.Length <= 38 || usbBody47[38] == 0);
        Span<byte> prepared = stackalloc byte[47];
        bool merged = false;
        bool wakeForVoiceCoilRestore = false;
        lock (stateGate)
        {
            // Per SDL3 SDL_hidapi_ps5.c: a game restores native audio haptics after classic rumble by sending a zero-flag 0x02 report.
            // Bump restoreGen and strip any queued stale classic/enhanced rumble bits from pendingBody47 so OR-merging voice-coil
            // init or requeuing an in-flight failed write never re-latches stale rumble!
            // Keep classicRumbleLatched asserted until the physical voice-coil restore write returns WriteOutcome.Ok so Reset()
            // during the restore window never skips physical motor cleanup; also check classicRumbleModeLatched so a zero-flag
            // restore arriving after a flagged (0,0) stop still exits classic-rumble mode on firmware.
            bool hasPendingRumble = hasPendingState && ((pendingBody47[0] & 0x03) != 0 || (pendingBody47[38] & 0x04) != 0);
            if (isZeroFlagRestore)
            {
                restoreGen++;
                if (classicRumbleLatched || classicRumbleModeLatched || hasPendingRumble)
                {
                    if (hasPendingState)
                    {
                        pendingBody47[0] = (byte)(pendingBody47[0] & ~0x03);
                        pendingBody47[38] = (byte)(pendingBody47[38] & ~0x04);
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
            bool nonZeroRumble = hasGameRumbleFlag && ((usbBody47[2] * scale / 100) != 0 || (usbBody47[3] * scale / 100) != 0);
            if (nonZeroRumble)
            {
                rumbleGen++;
                classicRumbleLatched = true;
                classicRumbleModeLatched = true;
                explicitVoiceCoilRestore = false;
                hapticsCoilActive = false;
                voiceCoilActive = false;
            }
            else if (hasGameRumbleFlag)
            {
                classicRumbleModeLatched = true;
            }
            // Allow (0,0) motor stops whenever classic rumble is latched OR 4ch voice-coil haptics are NOT active
            // (so speaker-only games like Days Gone never strip motor stops while ZZZ's active 4ch haptics still strip idle zeros).
            bool allowStop = classicRumbleLatched || !hapticsCoilActive;
            Reports.PreparePassthroughBody47(prepared, usbBody47, cfgRumblePct,
                voiceCoilActive: voiceCoilActive,
                preserveMic: IsMicDuplexActive && !(cfgMicMuted || hostMicMuted),
                overrideTriggers: cfgOverrideTriggers,
                overrideLight: cfgOverrideLight,
                suppressGameMicLed: cfgSuppressGameMicLed,
                allowMotorStop: allowStop);
            if (prepared[0] != 0 || prepared[1] != 0 || prepared[38] != 0)
            {
                if ((prepared[0] & 0x0C) != 0) touchedTriggers = true;
                if ((prepared[1] & 0x1C) != 0 || (prepared[38] & 0x03) != 0) touchedLight = true;
                if (!hasPendingState) Array.Clear(pendingBody47);
                MergeStateBody47(pendingBody47, prepared);
                hasPendingState = true;
                stateRetryCount = 0;
                loggedStateRetryExhausted = false;
                merged = true;
            }
        }
        if (merged || wakeForVoiceCoilRestore) SignalWake();
    }

    public void EnqueueCustomState31(ReadOnlySpan<byte> btReport78)
    {
        if (disposed || btReport78.Length < 50) return;
        var body = btReport78.Slice(3, 47);
        bool hasCustomRumble = (body[0] & 0x03) != 0 || (body[38] & 0x04) != 0;
        bool nonZeroCustomRumble = hasCustomRumble && (body[2] != 0 || body[3] != 0);
        lock (stateGate)
        {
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

    void OnOutputStreamingChanged(HMAudioOutput sender, bool streaming)
    {
        audioStreaming = streaming;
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
        if (string.Equals(e.Function, "microphone", StringComparison.OrdinalIgnoreCase))
        {
            if (e.IsMute) hostMicMuted = e.MuteValue;
            else hostMicPct = MapHostMicDbToPct(e.VolumeDb);
            needVoiceCoilInit = true;
        }
        else if (string.Equals(e.Function, "speaker", StringComparison.OrdinalIgnoreCase))
        {
            if (e.IsMute) hostSpeakerMuted = e.MuteValue;
            else hostSpeakerPct = MapHostSpeakerDbToPct(e.VolumeDb);
            needVoiceCoilInit = true;
        }
        else
        {
            needVoiceCoilInit = true;
        }
        SignalWake();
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
        int peakA = 0, peakH = 0;
        for (int i = 0; i < frames; i++)
        {
            int off = i * frameBytes;
            short aL = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(off, 2));
            short aR = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(off + 2, 2));
            int aa = Math.Max(Math.Abs((int)aL), Math.Abs((int)aR));
            if (aa > peakA) peakA = aa;

            if (aw - ar < RingFrames)
            {
                int idx = (aw & RingMask) * 2;
                audioRing[idx] = aL;
                audioRing[idx + 1] = aR;
                aw++;
            }

            if (hasHaptics && hw - hr < RingFrames)
            {
                short hL = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(off + 4, 2));
                short hR = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(off + 6, 2));
                int ah = Math.Max(Math.Abs((int)hL), Math.Abs((int)hR));
                if (ah > peakH) peakH = ah;
                int idx = (hw & RingMask) * 2;
                hapticRing[idx] = hL;
                hapticRing[idx + 1] = hR;
                hw++;
            }
        }
        audioPeakPct = Math.Clamp(peakA * 100 / 32767, 0, 100);
        if (hasHaptics) hapticPeakPct = Math.Clamp(peakH * 100 / 32767, 0, 100);
        Volatile.Write(ref audWrite, aw);
        if (hasHaptics) Volatile.Write(ref hapWrite, hw);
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

    enum WriteOutcome { Ok, Busy, Failed }

    WriteOutcome SafeWrite(byte[] data, int count, ref long counter)
    {
        try
        {
            stream.Write(data, count);
            Interlocked.Increment(ref counter);
            return WriteOutcome.Ok;
        }
        catch (WriteBusyException ex)
        {
            lastWriteError = $"{ex.GetType().Name}: {ex.Message} (id=0x{data[0]:X2} len={count})";
            stop.WaitOne(15);
            return WriteOutcome.Busy;
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref writeErrors);
            lastWriteError = $"{ex.GetType().Name}: {ex.Message} (id=0x{data[0]:X2} len={count})";
            if (Interlocked.Exchange(ref loggedFirstWriteErr, 1) == 0)
                Log.Write("蓝牙起搏写入失败：" + lastWriteError);
            stop.WaitOne(20);
            return WriteOutcome.Failed;
        }
    }

    void RunLoop()
    {
        double tickTicks = Stopwatch.Frequency * (TickInputFrames / 48000.0); // exact 10.6667 ms
        long nextTick = Stopwatch.GetTimestamp();

        var hap512 = new short[TickInputFrames * 2];
        var aud512 = new short[TickInputFrames * 2];
        var aud480 = new short[OpusInputFrames * 2];
        var hap64 = new byte[HapticOutFrames * 2];
        var opus200 = new byte[200];
        var scratch47 = new byte[47];
        WaitHandle[] idleWaits = [stop, wakeEvent];
        WaitHandle[]? tickWaits = waitTimer != null ? [stop, waitTimer] : null;
        bool idleSleep = false;
        const int SpeakerHoldoverTicks = 140; // ~1.5 s: keeps 0x36 steady across speaker pauses without flapping to 0x32
        const int HapticsHoldoverTicks = 140; // ~1.5 s: keeps DSP voice-coil buffer warm across hoofbeats/footsteps/sword draws
        int audioHoldTicks = 0;
        int hapHoldTicks = 0;
        bool wasTestingSpeaker = false;
        bool hapFilterActive = false;

        try
        {
            while (!stop.WaitOne(0))
            {
            if (idleSleep)
            {
                int idleWaitMs = 5000;
                if (needLightbarInit)
                {
                    long rem = Volatile.Read(ref lightbarInitNextRetryMs) - Environment.TickCount64;
                    idleWaitMs = (int)Math.Clamp(rem, 1, 5000);
                }
                if (WaitHandle.WaitAny(idleWaits, idleWaitMs) == 0) break;
                idleSleep = false;
                nextTick = Stopwatch.GetTimestamp();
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
                nextTick += (long)Math.Round(tickTicks);
                if (now - nextTick > tickTicks * 4) nextTick = now + (long)Math.Round(tickTicks);
            }

            // 0. If Bluetooth startup lightbar initialization (LIGHT_OUT) is pending, send it as its OWN standalone
            // 0x31 packet BEFORE draining/merging any pending RGB color updates, and only mark complete on physical WriteOutcome.Ok.
            if (needLightbarInit && Environment.TickCount64 >= Volatile.Read(ref lightbarInitNextRetryMs))
            {
                Array.Clear(scratch47);
                scratch47[38] = 0x02; // valid_flag2 bit 1: lightbar_setup_control_enable
                scratch47[41] = 0x02; // lightbar_setup: LIGHT_OUT (fade startup animation out)
                int initLen = Reports.WriteBtState31(txBuf, seqBt++, scratch47);
                var initOutcome = SafeWrite(txBuf, initLen, ref packets31);
                if (initOutcome == WriteOutcome.Ok)
                {
                    lock (stateGate)
                    {
                        needLightbarInit = false;
                        lightbarInitSent = true;
                    }
                }
                else if (initOutcome == WriteOutcome.Failed)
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
                    Array.Clear(scratch47);
                    scratch47[0] = 0x04 | 0x08;
                    scratch47[10] = 0x05;
                    scratch47[21] = 0x05;
                    if (!hasState) Array.Clear(tickState47);
                    MergeStateBody47(tickState47, scratch47);
                    hasState = true;
                }
            }

            // 2. Drain 512 stereo frames of haptics & audio (paired trim keeps speaker/haptics aligned within ~42ms jitter budget)
            bool gotHap, gotAud;
            PopPairedFrames(hapticRing, ref hapRead, ref hapWrite, hap512, audioRing, ref audRead, ref audWrite, aud512, TickInputFrames, out gotHap, out gotAud);
            if (!gotHap) Array.Clear(hap512);
            if (!gotAud) Array.Clear(aud512);

            bool testingHaptics = testHapticsTicksLeft > 0;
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

            bool testingSpeaker = testSpeakerTicksLeft > 0;
            if (testingSpeaker)
            {
                testSpeakerTicksLeft--;
                for (int i = 0; i < TickInputFrames; i++)
                {
                    short sample = (short)(Math.Sin(testPhaseAud) * 20000);
                    testPhaseAud += 2.0 * Math.PI * 440.0 / 48000.0;
                    aud512[i * 2] = sample;
                    aud512[i * 2 + 1] = sample;
                }
                gotAud = true;
                audioPeakPct = 60;
            }
            if (wasTestingSpeaker && !testingSpeaker)
            {
                // Restore configured speaker routing/volume after temporary 85% speaker self-test completes.
                needVoiceCoilInit = true;
            }
            wasTestingSpeaker = testingSpeaker;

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

            // Implicit bandwidth switch: Effective Speaker == 0% => Haptics-only (0x32/0x33), > 0% => Audio+Haptics (0x36).
            // When DualFusion slider is "Auto" (-1), follow Windows UAC speaker volume/mute seamlessly!
            int effSpeakerVol = cfgSpeakerVol >= 0 ? Math.Clamp(cfgSpeakerVol, 0, 100) : (hostSpeakerMuted ? 0 : hostSpeakerPct);
            bool effMicMuted = cfgMicMuted || hostMicMuted;
            bool wantAudio = (testingSpeaker || effSpeakerVol > 0) && encoder.IsAvailable && (gotAud || audioStreaming);
            bool audNonSilent = false;
            if (wantAudio && gotAud)
            {
                double volGain = (testingSpeaker && effSpeakerVol == 0 ? 85 : effSpeakerVol) * 0.01;
                audNonSilent = Resample512To480(aud512, aud480, volGain);
            }
            else
            {
                Array.Clear(aud480);
            }
            bool duplexMic = IsMicDuplexActive;

            if (!wantAudio) audioHoldTicks = 0;
            else if (audNonSilent || testingSpeaker) audioHoldTicks = SpeakerHoldoverTicks;
            else if (audioHoldTicks > 0) audioHoldTicks--;

            if (hapNonSilent || testingHaptics) hapHoldTicks = HapticsHoldoverTicks;
            else if (hapHoldTicks > 0) hapHoldTicks--;

            // 3. Merge voice-coil & audio routing init into the same atomic state block when HD haptics/audio activates.
            // Keep hapticsCoilActive strictly bounded to active 4ch voice-coil haptics (expiring once hapHoldTicks==0),
            // never sticky from speaker-only or mic audio! Audio/mic/volume callbacks (needVoiceCoilInit) defer until
            // active classic rumble ends (!classicRumbleLatched); only an explicit zero-flag restore (explicitVoiceCoilRestore)
            // preempts classicRumbleLatched to exit classic-rumble mode immediately.
            hapticsCoilActive = hapNonSilent || testingHaptics || hapHoldTicks > 0;
            bool tickHasLiveRumble = hasState && ((tickState47[0] & 0x03) != 0 || (tickState47[38] & 0x04) != 0);
            bool allowVoiceCoilNow = (!classicRumbleLatched && (!voiceCoilActive || needVoiceCoilInit)) || explicitVoiceCoilRestore;
            if ((hapNonSilent || audNonSilent || duplexMic || needVoiceCoilInit || explicitVoiceCoilRestore) && allowVoiceCoilNow)
            {
                bool restoredSinceDrain;
                lock (stateGate)
                {
                    restoredSinceDrain = restoreGen != drainedRestoreGen;
                }
                if (tickHasLiveRumble && restoredSinceDrain)
                {
                    tickState47[0] = (byte)(tickState47[0] & ~0x03);
                    tickState47[38] = (byte)(tickState47[38] & ~0x04);
                    tickState47[2] = 0;
                    tickState47[3] = 0;
                    tickHasLiveRumble = false;
                }
                // Never strip or clobber a legitimate live non-zero classic rumble command (e.g., UI rumble test or active game rumble);
                // only merge voice-coil init when no non-zero rumble is active on this tick.
                if (!tickHasLiveRumble || (tickState47[2] == 0 && tickState47[3] == 0))
                {
                    if (tickHasLiveRumble)
                    {
                        tickState47[0] = (byte)(tickState47[0] & ~0x03);
                        tickState47[38] = (byte)(tickState47[38] & ~0x04);
                        tickState47[2] = 0;
                        tickState47[3] = 0;
                    }
                    // Clear needVoiceCoilInit BEFORE reading live audio/mic routing parameters so any concurrent
                    // UAC volume/mute callback arriving after our read reasserts needVoiceCoilInit for the next tick.
                    voiceCoilActive = true;
                    needVoiceCoilInit = false;
                    explicitVoiceCoilRestore = false;
                    int liveSpeakerVol = cfgSpeakerVol >= 0 ? Math.Clamp(cfgSpeakerVol, 0, 100) : (hostSpeakerMuted ? 0 : hostSpeakerPct);
                    bool liveMicMuted = cfgMicMuted || hostMicMuted;
                    Reports.FillBtVoiceCoilInitBody(
                        scratch47,
                        (BtAudioRoute)cfgAudioRoute,
                        testingSpeaker && liveSpeakerVol == 0 ? 85 : liveSpeakerVol,
                        liveMicMuted,
                        hostMicPct);
                    if (!hasState) Array.Clear(tickState47);
                    MergeStateBody47(tickState47, scratch47);
                    hasState = true;
                }
            }

            void HandleStateWriteOutcome(WriteOutcome outcome)
            {
                if (!hasState) return;
                bool stateHadRumbleFlag = (tickState47[0] & 0x03) != 0 || (tickState47[38] & 0x04) != 0;
                bool stateWasMotorStop = stateHadRumbleFlag && tickState47[2] == 0 && tickState47[3] == 0;
                bool stateWasVoiceCoilInit = !stateHadRumbleFlag && (tickState47[0] & 0xF0) == 0xF0;
                if (outcome == WriteOutcome.Ok)
                {
                    lock (stateGate)
                    {
                        stateRetryCount = 0;
                        loggedStateRetryExhausted = false;
                        bool newerRumbleArrived = rumbleGen != drainedRumbleGen || (hasPendingState
                            && ((pendingBody47[0] & 0x03) != 0 || (pendingBody47[38] & 0x04) != 0)
                            && (pendingBody47[2] != 0 || pendingBody47[3] != 0));
                        if (stateWasVoiceCoilInit && !newerRumbleArrived)
                        {
                            classicRumbleLatched = false;
                            classicRumbleModeLatched = false;
                        }
                        else if (stateWasMotorStop && !newerRumbleArrived)
                        {
                            classicRumbleLatched = false;
                        }
                    }
                }
                else if (outcome == WriteOutcome.Busy && !disposed)
                {
                    // Previous I/O is still completing: preserve pending stop/state WITHOUT consuming retry budget,
                    // stripping stale classic/enhanced rumble if a newer zero-flag restore arrived while in flight.
                    lock (stateGate)
                    {
                        if (restoreGen != drainedRestoreGen)
                        {
                            tickState47[0] = (byte)(tickState47[0] & ~0x03);
                            tickState47[38] = (byte)(tickState47[38] & ~0x04);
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
                        if (restoreGen != drainedRestoreGen)
                        {
                            tickState47[0] = (byte)(tickState47[0] & ~0x03);
                            tickState47[38] = (byte)(tickState47[38] & ~0x04);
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

            // 4. Send ONE unified Bluetooth output packet with a single monotonic seq (multiplexing 0x90 state inside 0x36/0x33!)
            // Keep pure haptics (when speaker channels are quiet) on low-latency Report 0x32/0x33 (bufferDepth=0x20)
            // instead of wrapping silent Opus in Report 0x36 (bufferDepth=0x50), and hold steady across brief gaps
            // so rhythmic micro-haptics (horse hooves, sword unsheathing, wind) never hit a flushed DSP buffer.
            bool useAudioReport36 = wantAudio && (audioHoldTicks > 0 || duplexMic);
            if (useAudioReport36)
            {
                silentTicks = 0;
                int encoded = encoder.Encode48kStereo10ms(aud480, opus200);
                if (encoded > 0)
                {
                    BuildReport36(txBuf, ref seqBt, hap64, opus200, (BtAudioRoute)cfgAudioRoute == BtAudioRoute.Headphone, duplexMic,
                        state47: hasState ? tickState47 : default);
                    var outcome = SafeWrite(txBuf, btWriteLen, ref packets36);
                    HandleStateWriteOutcome(outcome);
                    continue;
                }
            }

            if (hapNonSilent || hapHoldTicks > 0 || duplexMic)
            {
                silentTicks = 0;
                if (hasState)
                    BuildReport33WithState(txBuf, ref seqBt, tickState47, hap64, duplexMic);
                else
                    BuildReport32(txBuf, ref seqBt, hap64, duplexMic);
                var outcome = SafeWrite(txBuf, btWriteLen, ref packets32);
                HandleStateWriteOutcome(outcome);
            }
            else if (hasState)
            {
                int stateLen = Reports.WriteBtState31(txBuf, seqBt++, tickState47);
                var outcome = SafeWrite(txBuf, stateLen, ref packets31);
                HandleStateWriteOutcome(outcome);
            }
            else if (silentTicks < 12 && (packets32 > 0 || packets36 > 0))
            {
                // Trailing zero frames let voice coils settle cleanly before pausing BT traffic.
                silentTicks++;
                Array.Clear(hap64);
                BuildReport32(txBuf, ref seqBt, hap64, duplexMic: false);
                SafeWrite(txBuf, btWriteLen, ref packets32);
            }
            else
            {
                if (hapticPeakPct > 0 && !gotHap)
                {
                    hapticPeakPct = 0;
                    audioPeakPct = 0;
                }
                // Enter zero-CPU event-driven sleep once silent, with instant wake on new audio/haptics/state/mic.
                if (!audioStreaming && !duplexMic && !explicitVoiceCoilRestore && !(needVoiceCoilInit && !classicRumbleLatched) &&
                    !(needLightbarInit && Environment.TickCount64 >= Volatile.Read(ref lightbarInitNextRetryMs)) &&
                    audioHoldTicks == 0 && hapHoldTicks == 0 &&
                    testHapticsTicksLeft == 0 && testSpeakerTicksLeft == 0 && testTriggerTicksLeft == 0 &&
                    Volatile.Read(ref hapWrite) == Volatile.Read(ref hapRead) &&
                    Volatile.Read(ref audWrite) == Volatile.Read(ref audRead))
                {
                    bool pendingNow;
                    lock (stateGate) pendingNow = hasPendingState;
                    if (!pendingNow)
                    {
                        if (hapFilterActive) { lpfL = default; lpfR = default; hapFilterActive = false; }
                        idleSleep = true;
                    }
                }
            }
            }
        }
        finally
        {
            if (disposed) CleanupPacerResources();
        }
    }

    // Paired ring consumer: trims audio & haptics rings coherently against a ~42.6ms (4*512) max backlog budget
    // so speaker audio and 4ch voice-coil haptics stay in sync without growing latency.
    static void PopPairedFrames(
        short[] hapRing, ref int hapR, ref int hapW, short[] hapDest,
        short[] audRing, ref int audR, ref int audW, short[] audDest,
        int needed, out bool gotHap, out bool gotAud)
    {
        int hr = Volatile.Read(ref hapR);
        int hw = Volatile.Read(ref hapW);
        int ar = Volatile.Read(ref audR);
        int aw = Volatile.Read(ref audW);
        int hAvail = hw - hr;
        int aAvail = aw - ar;
        int maxBacklog = needed * 4;
        if (hAvail > maxBacklog || aAvail > maxBacklog)
        {
            if (hAvail > needed) { hr = hw - needed; hAvail = needed; }
            if (aAvail > needed) { ar = aw - needed; aAvail = needed; }
        }
        gotHap = DrainRingSlice(hapRing, hr, hAvail, ref hapR, hapDest, needed);
        gotAud = DrainRingSlice(audRing, ar, aAvail, ref audR, audDest, needed);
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

    // Clock-ratio linear resampler: maps 512 stereo input frames (10.667 ms) -> 480 stereo output frames (10.0 ms Opus frame).
    public static bool Resample512To480(ReadOnlySpan<short> in512Stereo, Span<short> out480Stereo, double gain)
    {
        bool active = false;
        const double ratio = (double)(TickInputFrames - 1) / (OpusInputFrames - 1);
        for (int i = 0; i < OpusInputFrames; i++)
        {
            double src = i * ratio;
            int idx0 = (int)src;
            int idx1 = Math.Min(idx0 + 1, TickInputFrames - 1);
            double frac = src - idx0;

            double l = (in512Stereo[idx0 * 2] * (1.0 - frac) + in512Stereo[idx1 * 2] * frac) * gain;
            double r = (in512Stereo[idx0 * 2 + 1] * (1.0 - frac) + in512Stereo[idx1 * 2 + 1] * frac) * gain;
            short sL = SoftLimitSample(l);
            short sR = SoftLimitSample(r);
            if (Math.Abs(sL) > 16 || Math.Abs(sR) > 16) active = true;
            out480Stereo[i * 2] = sL;
            out480Stereo[i * 2 + 1] = sR;
        }
        return active;
    }

    // M3b: Report 0x32 (142B logical payload, zero-padded to buffer length e.g. 547B for Windows hid.dll).
    // Verified wire format (SAxense / ds5-untethered):
    //   [0]=0x32, [1]=(seq<<4), [2..10]=0x91 0x07 (0xFE/0xFF) 0 0 0 0 <depth=0x20> <counter>,
    //   [11..12]=0x92 0x40, [13..76]=64B 3kHz s8 PCM, [138..141]=CRC32(0xA2).
    public static void BuildReport32(Span<byte> buf, ref int seq, ReadOnlySpan<byte> haptics64, bool duplexMic, byte bufferDepth = DefaultHapticsBufferDepth)
    {
        buf.Clear();
        int s = seq++;
        buf[0] = 0x32;
        buf[1] = (byte)((s & 0x0F) << 4);
        buf[2] = 0x91;
        buf[3] = 0x07;
        buf[4] = (byte)(duplexMic ? 0xFF : 0xFE);
        buf[9] = bufferDepth; // controller haptics jitter buffer depth (0x20 ~= 50ms; 0 drops all samples!)
        buf[10] = (byte)(s & 0xFF);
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
        buf.Clear();
        int s = seq++;
        buf[0] = 0x33;
        buf[1] = (byte)((s & 0x0F) << 4);
        buf[2] = 0x91;
        buf[3] = 0x07;
        buf[4] = (byte)(duplexMic ? 0xFF : 0xFE);
        buf[9] = bufferDepth;
        buf[10] = (byte)(s & 0xFF);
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

using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Threading;
using HIDMaestro;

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
    public const int Report36LogicalLen = 398;
    public const int WindowsBtOutputPadLen = 547;
    public const byte DefaultHapticsBufferDepth = 0x20; // ~50 ms controller DSP jitter buffer
    public const byte MinAudioBufferDepth = 0x50;       // 80 frames for smooth Opus speaker/headset playback
    public const byte MicSubpacketTag = 0xD4;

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
    readonly ManualResetEventSlim stop = new(false);

    // Lock-free SPSC stereo PCM rings (16-bit interleaved L/R, capacity 8192 stereo frames = ~170 ms)
    const int RingFrames = 8192;
    const int RingMask = RingFrames - 1;
    readonly short[] hapticRing = new short[RingFrames * 2];
    readonly short[] audioRing = new short[RingFrames * 2];
    int hapWrite, hapRead;
    int audWrite, audRead;

    // Pending 0x31 state passthrough / control mailbox
    byte[]? pendingState31;
    volatile bool needVoiceCoilInit;
    volatile bool voiceCoilActive;
    volatile int cfgRumblePct = 80;
    volatile int cfgSpeakerVol = -1; // -1 = Auto, 0 = Haptics-only (0x32), 1..100 = Audio+Haptics (0x36)
    volatile int cfgAudioRoute;      // 0 = Speaker, 1 = Headphone
    volatile bool cfgMicMuted;
    volatile bool cfgAllowBtMic;
    volatile bool cfgHidHideActive;
    volatile bool audioStreaming;
    volatile bool micStreaming;
    volatile int hostSpeakerPct = 85;
    volatile bool hostSpeakerMuted;
    volatile int hostMicPct = 80;
    volatile bool hostMicMuted;

    // Built-in test generators (runs inside pacer thread so tests bypass game audio & verify BT wire directly)
    volatile int testHapticsTicksLeft;
    volatile int testSpeakerTicksLeft;
    double testPhaseHap, testPhaseAud;

    // 2nd-order Butterworth LPF state (fc = 1150 Hz @ 48 kHz) for stereo HD haptics decimation
    BiquadState lpfL, lpfR;

    // Live diagnostics counters
    long hid02Count, audioChunks, packets31, packets32, packets36, writeErrors, micPackets, micDecoded;
    volatile int lastAudioChannels, hapticPeakPct, audioPeakPct, micPeakPct;
    volatile string lastHid02 = "--";
    volatile string lastWriteError = "";
    volatile string micInfo = "--";
    int loggedFirstHidOut, loggedFirstAudioOut, loggedFirstWriteErr, loggedFirstMicIn, loggedFirstOther31;
    int seq31, seqAudio;
    int silentTicks;
    bool disposed;

    public bool IsOpusAvailable => encoder.IsAvailable;
    public bool IsAudioStreaming => audioStreaming;
    public bool IsMicDuplexActive => cfgAllowBtMic && cfgHidHideActive && micStreaming;
    public long Packets31Sent => Interlocked.Read(ref packets31);
    public long Packets32Sent => Interlocked.Read(ref packets32);
    public long Packets36Sent => Interlocked.Read(ref packets36);

    public BluetoothPacer(InputStream outputStream, HMUsbAudio? audio, IOpusFrameEncoder? customEncoder = null, IOpusFrameDecoder? customDecoder = null)
    {
        stream = outputStream;
        usbAudio = audio;
        encoder = customEncoder ?? new NativeOpusEncoder(160000, complexity: 5);
        ownsEncoder = customEncoder == null;
        decoder = customDecoder ?? new NativeOpusDecoder();
        ownsDecoder = customDecoder == null;
        btWriteLen = Math.Max(WindowsBtOutputPadLen, stream.MaxOutputReportLength);
        txBuf = new byte[btWriteLen];

        if (usbAudio?.Output != null)
        {
            audioStreaming = usbAudio.Output.IsStreaming;
            usbAudio.Output.FramesReceived += OnUsbAudioFrames;
            usbAudio.Output.StreamingChanged += OnOutputStreamingChanged;
        }
        if (usbAudio?.Microphone != null)
        {
            micStreaming = usbAudio.Microphone.IsStreaming;
            usbAudio.Microphone.StreamingChanged += OnMicStreamingChanged;
        }
        if (usbAudio != null)
        {
            usbAudio.ControlChanged += OnAudioControlChanged;
        }

        pacerThread = new Thread(RunLoop)
        {
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
            Name = "DualSense BT Pacer"
        };
        pacerThread.Start();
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
        LastHid02: lastHid02,
        AudioChunks: Interlocked.Read(ref audioChunks),
        AudioChannels: lastAudioChannels,
        HapticPeakPct: hapticPeakPct,
        AudioPeakPct: audioPeakPct,
        MicPackets: Interlocked.Read(ref micPackets),
        MicDecoded: Interlocked.Read(ref micDecoded),
        MicPeakPct: micPeakPct,
        MicInfo: micInfo,
        Packets31: Interlocked.Read(ref packets31),
        Packets32: Interlocked.Read(ref packets32),
        Packets36: Interlocked.Read(ref packets36),
        WriteErrors: Interlocked.Read(ref writeErrors),
        LastWriteError: lastWriteError);

    public void InjectHapticsTest(int durationMs = 800)
    {
        testPhaseHap = 0;
        testHapticsTicksLeft = Math.Clamp(durationMs / 10, 10, 300);
    }

    public void InjectSpeakerTest(int durationMs = 800)
    {
        testPhaseAud = 0;
        testSpeakerTicksLeft = Math.Clamp(durationMs / 10, 10, 300);
    }

    public void ForceVoiceCoilInit()
    {
        voiceCoilActive = false;
        needVoiceCoilInit = true;
    }

    public void UpdateConfig(Profile p, bool hidHideActive, bool micMuted)
    {
        bool routeOrVolChanged = cfgAudioRoute != (int)p.BtAudio || cfgSpeakerVol != p.Speaker || cfgMicMuted != micMuted || cfgAllowBtMic != p.AllowBtMic;
        cfgRumblePct = Math.Clamp(p.Rumble, 0, 100);
        cfgSpeakerVol = p.Speaker;
        cfgAudioRoute = (int)p.BtAudio;
        cfgMicMuted = micMuted;
        cfgAllowBtMic = p.AllowBtMic;
        cfgHidHideActive = hidHideActive;
        if (routeOrVolChanged && (voiceCoilActive || IsMicDuplexActive))
            needVoiceCoilInit = true;
    }

    public void EnqueueStatePassthrough(byte[] usbBody47)
    {
        if (disposed || usbBody47.Length == 0) return;
        Interlocked.Increment(ref hid02Count);
        lastHid02 = $"f0=0x{usbBody47[0]:X2} f1=0x{usbBody47[1]:X2} m={usbBody47[2]},{usbBody47[3]}";
        if (Interlocked.Exchange(ref loggedFirstHidOut, 1) == 0)
            Log.Write($"蓝牙复合 DS5 收到首帧游戏 0x02 输出 ({lastHid02})");
        if ((usbBody47[0] & 0x03) != 0 && (usbBody47[2] != 0 || usbBody47[3] != 0))
            voiceCoilActive = false;
        var pkt = Reports.MakePassthrough(Interlocked.Increment(ref seq31) & 0x0F, usbBody47, cfgRumblePct,
            preserveMic: IsMicDuplexActive && !cfgMicMuted);
        Interlocked.Exchange(ref pendingState31, pkt);
    }

    public void EnqueueCustomState31(byte[] btReport78)
    {
        if (disposed || btReport78.Length < 78) return;
        Interlocked.Exchange(ref pendingState31, btReport78);
    }

    void OnOutputStreamingChanged(HMAudioOutput sender, bool streaming)
    {
        audioStreaming = streaming;
        if (streaming) needVoiceCoilInit = true;
    }

    void OnMicStreamingChanged(HMMicrophoneInput sender, bool streaming)
    {
        micStreaming = streaming;
        if (streaming)
        {
            needVoiceCoilInit = true;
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
    }

    void SafeWrite(byte[] data, int count, ref long counter)
    {
        try
        {
            stream.Write(data, count);
            Interlocked.Increment(ref counter);
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref writeErrors);
            lastWriteError = $"{ex.GetType().Name}: {ex.Message} (id=0x{data[0]:X2} len={count})";
            if (Interlocked.Exchange(ref loggedFirstWriteErr, 1) == 0)
                Log.Write("蓝牙起搏写入失败：" + lastWriteError);
            stop.Wait(20);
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

        while (!stop.IsSet)
        {
            long now = Stopwatch.GetTimestamp();
            double remainMs = (nextTick - now) * 1000.0 / Stopwatch.Frequency;
            if (remainMs > 2.0)
            {
                stop.Wait((int)(remainMs - 1.5));
                continue;
            }
            if (remainMs > 0.05)
            {
                Thread.SpinWait(64);
                continue;
            }
            nextTick += (long)Math.Round(tickTicks);
            if (now - nextTick > tickTicks * 4) nextTick = now + (long)Math.Round(tickTicks);

            // 1. Game 0x02 -> 0x31 state passthrough (classic rumble, adaptive triggers, lightbar, LEDs)
            var statePkt = Interlocked.Exchange(ref pendingState31, null);
            if (statePkt != null)
                SafeWrite(statePkt, statePkt.Length, ref packets31);

            // 2. Drain 512 stereo frames of haptics & audio (or synthesize built-in hardware self-test waveforms)
            bool gotHap = PopFrames(hapticRing, ref hapRead, ref hapWrite, hap512, TickInputFrames);
            bool gotAud = PopFrames(audioRing, ref audRead, ref audWrite, aud512, TickInputFrames);
            if (!gotHap) Array.Clear(hap512);
            if (!gotAud) Array.Clear(aud512);

            if (testHapticsTicksLeft > 0)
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

            int rumbleScale = testHapticsTicksLeft > 0 ? Math.Max(cfgRumblePct, 80) : cfgRumblePct;
            bool hapNonSilent = gotHap && rumbleScale > 0 &&
                DownsampleHaptics512To32(hap512, hap64, rumbleScale * 0.01, ref lpfL, ref lpfR);
            if (!hapNonSilent) Array.Clear(hap64);

            // Implicit bandwidth switch: Effective Speaker == 0% => Haptics-only (0x32), > 0% => Audio+Haptics (0x36).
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

            // 3. Send 0x31 voice-coil & audio routing activation ONLY when HD haptics/audio is active (or forced)
            if ((hapNonSilent || audNonSilent || duplexMic || needVoiceCoilInit) && (!voiceCoilActive || needVoiceCoilInit))
            {
                voiceCoilActive = true;
                needVoiceCoilInit = false;
                var initPkt = Reports.MakeBtVoiceCoilInit(
                    Interlocked.Increment(ref seq31) & 0x0F,
                    (BtAudioRoute)cfgAudioRoute,
                    testingSpeaker && effSpeakerVol == 0 ? 85 : effSpeakerVol,
                    effMicMuted,
                    hostMicPct);
                SafeWrite(initPkt, initPkt.Length, ref packets31);
            }

            if (wantAudio && (audNonSilent || testingSpeaker || (hapNonSilent && audioStreaming) || duplexMic))
            {
                silentTicks = 0;
                int encoded = encoder.Encode48kStereo10ms(aud480, opus200);
                if (encoded > 0)
                {
                    BuildReport36(txBuf, ref seqAudio, hap64, opus200, (BtAudioRoute)cfgAudioRoute == BtAudioRoute.Headphone, duplexMic);
                    SafeWrite(txBuf, btWriteLen, ref packets36);
                    continue;
                }
            }

            if (hapNonSilent || duplexMic)
            {
                silentTicks = 0;
                BuildReport32(txBuf, ref seqAudio, hap64, duplexMic);
                SafeWrite(txBuf, btWriteLen, ref packets32);
            }
            else if (silentTicks < 12 && (packets32 > 0 || packets36 > 0))
            {
                // Trailing zero frames let voice coils settle cleanly before pausing BT traffic.
                silentTicks++;
                Array.Clear(hap64);
                BuildReport32(txBuf, ref seqAudio, hap64, duplexMic: false);
                SafeWrite(txBuf, btWriteLen, ref packets32);
            }
            else if (hapticPeakPct > 0 && !gotHap)
            {
                hapticPeakPct = 0;
                audioPeakPct = 0;
            }
        }
    }

    static bool PopFrames(short[] ring, ref int readIdx, ref int writeIdx, short[] dest, int needed)
    {
        int r = Volatile.Read(ref readIdx);
        int w = Volatile.Read(ref writeIdx);
        int avail = w - r;
        if (avail <= 0) return false;
        if (avail > needed * 3)
        {
            r = w - needed;
            avail = needed;
        }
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
        public double X1, X2, Y1, Y2;
    }

    // 2nd-order Butterworth LPF (fc = 1150 Hz @ 48 kHz, Q = 0.7071) + 16:1 decimation -> 32 stereo 8-bit signed PCM frames.
    public static bool DownsampleHaptics512To32(
        ReadOnlySpan<short> pcm512Stereo,
        Span<byte> out64,
        double gain,
        ref BiquadState stL,
        ref BiquadState stR)
    {
        const double b0 = 0.00512927, b1 = 0.01025853, b2 = 0.00512927;
        const double a1 = -1.78731102, a2 = 0.80782809;

        bool active = false;
        int outIdx = 0;
        for (int i = 0; i < TickInputFrames; i++)
        {
            double inL = pcm512Stereo[i * 2] / 32768.0;
            double yL = b0 * inL + b1 * stL.X1 + b2 * stL.X2 - a1 * stL.Y1 - a2 * stL.Y2;
            stL.X2 = stL.X1; stL.X1 = inL; stL.Y2 = stL.Y1; stL.Y1 = yL;

            double inR = pcm512Stereo[i * 2 + 1] / 32768.0;
            double yR = b0 * inR + b1 * stR.X1 + b2 * stR.X2 - a1 * stR.Y1 - a2 * stR.Y2;
            stR.X2 = stR.X1; stR.X1 = inR; stR.Y2 = stR.Y1; stR.Y1 = yR;

            if ((i & 15) == 15)
            {
                int qL = (int)Math.Round(Math.Clamp(yL * gain, -1.0, 1.0) * 127.0);
                int qR = (int)Math.Round(Math.Clamp(yR * gain, -1.0, 1.0) * 127.0);
                if (qL != 0 || qR != 0) active = true;
                out64[outIdx++] = unchecked((byte)(sbyte)qL);
                out64[outIdx++] = unchecked((byte)(sbyte)qR);
            }
        }
        return active;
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
            short sL = (short)Math.Clamp((int)Math.Round(l), -32768, 32767);
            short sR = (short)Math.Clamp((int)Math.Round(r), -32768, 32767);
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

    // M3c: Report 0x36 (398B logical payload, zero-padded to buffer length e.g. 547B for Windows hid.dll).
    //   [2..10]=0x91 0x07 (0xFE/0xFF) <depth x5=0x50> <counter>,
    //   [11..76]=0x92 0x40 + 64B haptics, [77..278]=(0x93 speaker / 0x96 headset) 0xC8 + 200B Opus CBR, [394..397]=CRC32(0xA2).
    public static void BuildReport36(Span<byte> buf, ref int seq, ReadOnlySpan<byte> haptics64, ReadOnlySpan<byte> opus200, bool headset = false, bool duplexMic = false, byte bufferDepth = MinAudioBufferDepth)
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
        buf[11] = 0x92;
        buf[12] = 0x40;
        haptics64[..64].CopyTo(buf.Slice(13, 64));
        buf[77] = (byte)(0x80 | (headset ? 0x16 : 0x13));
        buf[78] = 0xC8;
        opus200[..200].CopyTo(buf.Slice(79, 200));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(Report36LogicalLen - 4, 4),
            Reports.Crc(0xa2, buf[..(Report36LogicalLen - 4)]));
    }

    // M3d: Pre-Frame.Parse filter for 0xD4 wireless microphone Opus uplink frames on Bluetooth 0x31 channel.
    // Verified DualSense BT layout (LinuxAudio4Dualsense5):
    //   [0]=0x31, [1]=bt hdr (low nibble != 0x01 for audio sub-frames), [2]=sub hdr, [3]=0xD4 (48 kHz mono Opus TOC),
    //   [3..len-4)=Opus packet (~71 bytes), [len-4..len)=CRC32.
    public static bool TryExtractBtMicPacket(ReadOnlySpan<byte> rawBtInput, out ReadOnlySpan<byte> opusPacket)
    {
        opusPacket = default;
        if (rawBtInput.Length < 16 || rawBtInput[0] != 0x31) return false;
        // Guard against real gamepad reports where LY (raw[3]) equals 0xD4 (212):
        // real gamepad 0x31 frames have (raw[1] & 0x0F) == 0x01 (and random non-Opus bytes at [4..5]).
        if (rawBtInput[3] == MicSubpacketTag &&
            ((rawBtInput[1] & 0x0F) != 0x01 || (rawBtInput[4] == 0xFF && rawBtInput[5] == 0xFE)))
        {
            int payloadLen = rawBtInput.Length - 3 - 4;
            if (payloadLen > 0)
            {
                opusPacket = rawBtInput.Slice(3, payloadLen);
                return true;
            }
        }
        return false;
    }

    public void ObserveNonGamepad31(ReadOnlySpan<byte> rawBtInput)
    {
        if (rawBtInput.Length < 6) return;
        if (Interlocked.Exchange(ref loggedFirstOther31, 1) == 0)
        {
            string hdr = $"{rawBtInput[0]:X2} {rawBtInput[1]:X2} {rawBtInput[2]:X2} {rawBtInput[3]:X2} {rawBtInput[4]:X2} {rawBtInput[5]:X2} (len={rawBtInput.Length})";
            micInfo = "other31: " + hdr;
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
        if (!IsMicDuplexActive || usbAudio?.Microphone == null || opusPacket.IsEmpty || !decoder.IsAvailable) return;
        try
        {
            int decoded = decoder.Decode48kMono10ms(opusPacket, micMono480);
            if (decoded <= 0)
            {
                micInfo = $"opus_decode=0 (in={opusPacket.Length}B)";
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
            micInfo = $"{outCh}ch {usbAudio.Microphone.SampleRateHz}Hz · gain={(effMuted ? 0 : micPct)}%";
            usbAudio.Microphone.Submit(dst);
        }
        catch (Exception ex)
        {
            micInfo = $"ERR: {ex.GetType().Name}: {ex.Message}";
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        stop.Set();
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
        pacerThread.Join(500);
        if (ownsEncoder) encoder.Dispose();
        if (ownsDecoder) decoder.Dispose();
        stop.Dispose();
    }
}

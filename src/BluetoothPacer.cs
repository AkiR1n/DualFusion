using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Threading;
using HIDMaestro;

namespace DualFusion;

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
    public const byte MicSubpacketTag = 0xD4;

    readonly InputStream stream;
    readonly HMUsbAudio? usbAudio;
    readonly IOpusFrameEncoder encoder;
    readonly bool ownsEncoder;
    readonly int btWriteLen;
    readonly byte[] txBuf;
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
    int loggedFirstHidOut, loggedFirstAudioOut;

    // 2nd-order Butterworth LPF state (fc = 1150 Hz @ 48 kHz) for stereo HD haptics decimation
    BiquadState lpfL, lpfR;

    // Telemetry counters
    long packets31, packets32, packets36;
    int seq31, seqAudio;
    int silentTicks;
    bool disposed;

    public bool IsOpusAvailable => encoder.IsAvailable;
    public bool IsAudioStreaming => audioStreaming;
    public bool IsMicDuplexActive => cfgAllowBtMic && cfgHidHideActive && micStreaming;
    public long Packets31Sent => Interlocked.Read(ref packets31);
    public long Packets32Sent => Interlocked.Read(ref packets32);
    public long Packets36Sent => Interlocked.Read(ref packets36);

    public BluetoothPacer(InputStream outputStream, HMUsbAudio? audio, IOpusFrameEncoder? customEncoder = null)
    {
        stream = outputStream;
        usbAudio = audio;
        encoder = customEncoder ?? new NativeOpusEncoder(160000, complexity: 5);
        ownsEncoder = customEncoder == null;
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

    public void UpdateConfig(Profile p, bool hidHideActive, bool micMuted)
    {
        bool routeOrVolChanged = cfgAudioRoute != (int)p.BtAudio || cfgSpeakerVol != p.Speaker || cfgMicMuted != micMuted;
        cfgRumblePct = Math.Clamp(p.Rumble, 0, 100);
        cfgSpeakerVol = p.Speaker;
        cfgAudioRoute = (int)p.BtAudio;
        cfgMicMuted = micMuted;
        cfgAllowBtMic = p.AllowBtMic;
        cfgHidHideActive = hidHideActive;
        if (routeOrVolChanged && voiceCoilActive)
            needVoiceCoilInit = true;
    }

    public void EnqueueStatePassthrough(byte[] usbBody47)
    {
        if (disposed || usbBody47.Length == 0) return;
        if (Interlocked.Exchange(ref loggedFirstHidOut, 1) == 0)
            Log.Write($"蓝牙复合 DS5 收到首帧游戏 0x02 输出 (f0=0x{usbBody47[0]:X2} f1=0x{usbBody47[1]:X2} m={usbBody47[2]},{usbBody47[3]})");
        // If game actively drives classic rumble motors, mark voice-coil init needed again when HD audio resumes.
        if ((usbBody47[0] & 0x03) != 0 && (usbBody47[2] != 0 || usbBody47[3] != 0))
            voiceCoilActive = false;
        var pkt = Reports.MakePassthrough(Interlocked.Increment(ref seq31) & 0x0F, usbBody47, cfgRumblePct);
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
    }

    void OnAudioControlChanged(object? sender, HMAudioControlChangedEventArgs e)
    {
        needVoiceCoilInit = true;
    }

    // Receives 4-channel 16-bit LE 48 kHz PCM from HIDMaestro's virtual DualSense USB Audio endpoint:
    // ch0/ch1 = Speaker/Headphone L/R, ch2/ch3 = HD Voice-Coil Haptics L/R.
    void OnUsbAudioFrames(HMAudioOutput sender, ReadOnlyMemory<byte> pcmBytes)
    {
        int channels = Math.Max(2, sender.Channels);
        int frameBytes = channels * 2; // 16-bit LE per channel
        var span = pcmBytes.Span;
        int frames = span.Length / frameBytes;
        if (frames <= 0) return;
        if (Interlocked.Exchange(ref loggedFirstAudioOut, 1) == 0)
            Log.Write($"蓝牙复合 DS5 收到首帧 4ch 音频/触觉流 (ch={channels} rate={sender.SampleRateHz} bytes={span.Length})");

        int hw = Volatile.Read(ref hapWrite);
        int hr = Volatile.Read(ref hapRead);
        int aw = Volatile.Read(ref audWrite);
        int ar = Volatile.Read(ref audRead);

        bool hasHaptics = channels >= 4;
        for (int i = 0; i < frames; i++)
        {
            int off = i * frameBytes;
            short aL = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(off, 2));
            short aR = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(off + 2, 2));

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
                int idx = (hw & RingMask) * 2;
                hapticRing[idx] = hL;
                hapticRing[idx + 1] = hR;
                hw++;
            }
        }
        Volatile.Write(ref audWrite, aw);
        if (hasHaptics) Volatile.Write(ref hapWrite, hw);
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

            try
            {
                // 1. Game 0x02 -> 0x31 state passthrough (classic rumble, adaptive triggers, lightbar, LEDs)
                var statePkt = Interlocked.Exchange(ref pendingState31, null);
                if (statePkt != null)
                {
                    stream.Write(statePkt, statePkt.Length);
                    Interlocked.Increment(ref packets31);
                }

                // 2. Drain 512 stereo frames of haptics & audio
                bool gotHap = PopFrames(hapticRing, ref hapRead, ref hapWrite, hap512, TickInputFrames);
                bool gotAud = PopFrames(audioRing, ref audRead, ref audWrite, aud512, TickInputFrames);
                if (!gotHap) Array.Clear(hap512);
                if (!gotAud) Array.Clear(aud512);

                int rumbleScale = cfgRumblePct;
                bool hapNonSilent = gotHap && rumbleScale > 0 &&
                    DownsampleHaptics512To32(hap512, hap64, rumbleScale * 0.01, ref lpfL, ref lpfR);
                if (!hapNonSilent) Array.Clear(hap64);

                // Implicit bandwidth switch: Speaker == 0% => Haptics-only (0x32), Speaker != 0 => Audio+Haptics (0x36)
                bool wantAudio = cfgSpeakerVol != 0 && encoder.IsAvailable && (gotAud || audioStreaming);
                bool audNonSilent = false;
                if (wantAudio && gotAud)
                {
                    double volGain = (cfgSpeakerVol < 0 ? 85 : Math.Clamp(cfgSpeakerVol, 0, 100)) * 0.01;
                    audNonSilent = Resample512To480(aud512, aud480, volGain);
                }
                else
                {
                    Array.Clear(aud480);
                }
                bool duplexMic = IsMicDuplexActive;

                // 3. Send 0x31 voice-coil activation ONLY when HD haptics/audio is actually active (preserves classic rumble for games that don't stream audio!)
                if ((hapNonSilent || audNonSilent || duplexMic) && (!voiceCoilActive || needVoiceCoilInit))
                {
                    voiceCoilActive = true;
                    needVoiceCoilInit = false;
                    var initPkt = Reports.MakeBtVoiceCoilInit(
                        Interlocked.Increment(ref seq31) & 0x0F,
                        (BtAudioRoute)cfgAudioRoute,
                        cfgSpeakerVol,
                        cfgMicMuted);
                    stream.Write(initPkt, initPkt.Length);
                    Interlocked.Increment(ref packets31);
                }

                if (wantAudio && (audNonSilent || hapNonSilent || duplexMic))
                {
                    silentTicks = 0;
                    int encoded = encoder.Encode48kStereo10ms(aud480, opus200);
                    if (encoded > 0)
                    {
                        BuildReport36(txBuf, ref seqAudio, hap64, opus200, duplexMic);
                        stream.Write(txBuf, btWriteLen);
                        Interlocked.Increment(ref packets36);
                        continue;
                    }
                }

                if (hapNonSilent || duplexMic)
                {
                    silentTicks = 0;
                    BuildReport32(txBuf, ref seqAudio, hap64, duplexMic);
                    stream.Write(txBuf, btWriteLen);
                    Interlocked.Increment(ref packets32);
                }
                else if (silentTicks < 8 && (packets32 > 0 || packets36 > 0))
                {
                    // Send a few trailing zero frames so voice coils settle cleanly before pausing radio traffic.
                    silentTicks++;
                    Array.Clear(hap64);
                    BuildReport32(txBuf, ref seqAudio, hap64, duplexMic: false);
                    stream.Write(txBuf, btWriteLen);
                    Interlocked.Increment(ref packets32);
                }
            }
            catch
            {
                // Transient BT write hiccup: back off briefly without killing the pacer thread.
                stop.Wait(20);
            }
        }
    }

    static bool PopFrames(short[] ring, ref int readIdx, ref int writeIdx, short[] dest, int needed)
    {
        int r = Volatile.Read(ref readIdx);
        int w = Volatile.Read(ref writeIdx);
        int avail = w - r;
        if (avail <= 0) return false;
        // Drop oldest excess if producer ran way ahead (> 3 ticks) to keep latency ultra-low (~15 ms).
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
    // Returns true if output contains non-zero haptic energy.
    public static bool DownsampleHaptics512To32(
        ReadOnlySpan<short> pcm512Stereo,
        Span<byte> out64,
        double gain,
        ref BiquadState stL,
        ref BiquadState stR)
    {
        // Precomputed Butterworth LPF coefficients (fs = 48000, fc = 1150 Hz, Q = 0.70710678)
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

    // Clock-ratio linear resampler: maps 512 stereo input frames (10.667 ms) -> 480 stereo output frames (10.0 ms Opus frame)
    // to prevent the 6.67% buffer drift between USB 48 kHz audio clock and DualSense BT DSP pacing.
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
    // Sony TLV wire format uses tag | 0x80:
    //   [0]=0x32, [1]=(seq<<4), [2..10]=0x91 0x07 (0xFE/0xFF) <queue/seq>, [11..12]=0x92 0x40, [13..76]=64B 3kHz s8 PCM, [138..141]=CRC32(0xA2).
    public static void BuildReport32(Span<byte> buf, ref int seq, ReadOnlySpan<byte> haptics64, bool duplexMic)
    {
        buf.Clear();
        int s = seq++;
        buf[0] = 0x32;
        buf[1] = (byte)((s & 0x0F) << 4);
        // Subpacket 0x11 -> wire tag 0x91 (0x11 | 0x80), len 7 bytes (bytes 2..10 inclusive)
        buf[2] = 0x91;
        buf[3] = 0x07;
        buf[4] = (byte)(duplexMic ? 0xFF : 0xFE);
        buf[10] = (byte)(s & 0xFF);
        // Subpacket 0x12 -> wire tag 0x92 (0x12 | 0x80), len 64 bytes (bytes 11..76 inclusive)
        buf[11] = 0x92;
        buf[12] = 0x40;
        haptics64[..64].CopyTo(buf.Slice(13, 64));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(Report32LogicalLen - 4, 4),
            Reports.Crc(0xa2, buf[..(Report32LogicalLen - 4)]));
    }

    // M3c: Report 0x36 (398B logical payload, zero-padded to buffer length e.g. 547B for Windows hid.dll).
    //   [2..10]=0x91 0x07, [11..76]=0x92 0x40 + 64B haptics, [77..278]=0x93 0xC8 + 200B Opus CBR, [394..397]=CRC32(0xA2).
    public static void BuildReport36(Span<byte> buf, ref int seq, ReadOnlySpan<byte> haptics64, ReadOnlySpan<byte> opus200, bool duplexMic)
    {
        buf.Clear();
        int s = seq++;
        buf[0] = 0x36;
        buf[1] = (byte)((s & 0x0F) << 4);
        // Subpacket 0x11 -> wire tag 0x91, len 7 bytes
        buf[2] = 0x91;
        buf[3] = 0x07;
        buf[4] = (byte)(duplexMic ? 0xFF : 0xFE);
        buf[10] = (byte)(s & 0xFF);
        // Subpacket 0x12 -> wire tag 0x92, len 64 bytes
        buf[11] = 0x92;
        buf[12] = 0x40;
        haptics64[..64].CopyTo(buf.Slice(13, 64));
        // Subpacket 0x13 -> wire tag 0x93, len 200 bytes (0xC8)
        buf[77] = 0x93;
        buf[78] = 0xC8;
        opus200[..200].CopyTo(buf.Slice(79, 200));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(Report36LogicalLen - 4, 4),
            Reports.Crc(0xa2, buf[..(Report36LogicalLen - 4)]));
    }

    // M3d: Pre-Frame.Parse filter for 0xD4 wireless microphone uplink frames on Bluetooth 0x31 channel.
    // Returns true if the packet is a dedicated 0xD4 mic audio packet (caller MUST NOT pass it to Frame.Parse!).
    public static bool TryExtractBtMicPacket(ReadOnlySpan<byte> rawBtInput, out ReadOnlySpan<byte> micPayload)
    {
        micPayload = default;
        if (rawBtInput.Length < 10) return false;
        // Dedicated BT mic uplink report tagged 0xD4 at byte 1 (sub-header) under report ID 0x31
        if (rawBtInput[0] == 0x31 && rawBtInput[1] == MicSubpacketTag)
        {
            int payloadLen = Math.Max(0, rawBtInput.Length - 6); // strip 2B header + 4B CRC
            micPayload = payloadLen > 0 ? rawBtInput.Slice(2, payloadLen) : default;
            return true;
        }
        return false;
    }

    public void FeedMicPayload(ReadOnlySpan<byte> micPayload)
    {
        if (!IsMicDuplexActive || usbAudio?.Microphone == null || micPayload.IsEmpty) return;
        try { usbAudio.Microphone.Submit(micPayload); }
        catch { }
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
        stop.Dispose();
    }
}

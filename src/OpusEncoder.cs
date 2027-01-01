using System;
using System.IO;
using System.Runtime.InteropServices;

namespace DualFusion;

// Thin abstraction over Opus 48 kHz stereo 10 ms CBR encoding (200-byte frames for DualSense BT 0x36).
internal interface IOpusFrameEncoder : IDisposable
{
    bool IsAvailable { get; }
    string Version { get; }
    int Encode48kStereo10ms(ReadOnlySpan<short> pcm480Stereo, Span<byte> out200);
}

// Thin abstraction over Opus 48 kHz mono 10 ms decoding (DualSense BT 0xD4 wireless microphone uplink).
internal interface IOpusFrameDecoder : IDisposable
{
    bool IsAvailable { get; }
    int Decode48kMono10ms(ReadOnlySpan<byte> opusPacket, Span<short> out480Mono);
}

// Native libopus (opus.dll, BSD-3-Clause) P/Invoke encoder: ~0.1 ms per 10 ms frame with SIMD/AVX2, zero managed GC.
internal sealed class NativeOpusEncoder : IOpusFrameEncoder
{
    const int SampleRate = 48000;
    const int Channels = 2;
    const int FrameSamples = 480; // 10.0 ms @ 48 kHz
    const int OpusApplicationAudio = 2049;
    const int OpusApplicationRestrictedLowdelay = 2051; // Pure CELT with zero SILK lookahead/delay buffer (matches DS5_Bridge)
    const int OpusSetBitrateRequest = 4002;
    const int OpusSetVbrRequest = 4006;
    const int OpusSetComplexityRequest = 4010;
    const int OpusSetInbandFecRequest = 4012;
    const int OpusSetDtxRequest = 4016;
    const int OpusSetExpertFrameDurationRequest = 4040;
    const int OpusFramesize10Ms = 5003;
    const int OpusSetForceModeRequest = 11002;
    const int ModeCeltOnly = 1002;

    static int probeState; // 0 = unknown, 1 = loaded, -1 = missing
    static string cachedVersion = "";

    [DllImport("opus", CallingConvention = CallingConvention.Cdecl)]
    static extern nint opus_encoder_create(int fs, int channels, int application, out int error);

    [DllImport("opus", CallingConvention = CallingConvention.Cdecl)]
    static extern void opus_encoder_destroy(nint st);

    [DllImport("opus", CallingConvention = CallingConvention.Cdecl)]
    static extern int opus_encoder_ctl(nint st, int request, int value);

    [DllImport("opus", CallingConvention = CallingConvention.Cdecl)]
    static extern int opus_encode(nint st, ref short pcm, int frameSize, ref byte data, int maxDataBytes);

    [DllImport("opus", CallingConvention = CallingConvention.Cdecl)]
    static extern nint opus_get_version_string();

    nint handle;
    bool disposed;

    public bool IsAvailable => handle != 0 && !disposed;
    public string Version => cachedVersion;

    public static bool EnsureLoaded()
    {
        if (probeState != 0) return probeState == 1;
        string localPath = Path.Combine(AppContext.BaseDirectory, "opus.dll");
        bool ok = (File.Exists(localPath) && NativeLibrary.TryLoad(localPath, out _))
            || NativeLibrary.TryLoad("opus", typeof(NativeOpusEncoder).Assembly, DllImportSearchPath.ApplicationDirectory, out _);
        if (ok)
        {
            try
            {
                nint ptr = opus_get_version_string();
                cachedVersion = ptr != 0 ? (Marshal.PtrToStringAnsi(ptr) ?? "libopus") : "libopus";
                probeState = 1;
                return true;
            }
            catch
            {
                probeState = -1;
                return false;
            }
        }
        probeState = -1;
        return false;
    }

    public NativeOpusEncoder(int bitrateBps = 160000, int complexity = 4)
    {
        if (!EnsureLoaded()) return;
        try
        {
            handle = opus_encoder_create(SampleRate, Channels, OpusApplicationRestrictedLowdelay, out int err);
            if (handle == 0 || err != 0)
            {
                if (handle != 0) { opus_encoder_destroy(handle); handle = 0; }
                handle = opus_encoder_create(SampleRate, Channels, OpusApplicationAudio, out err);
                if (handle == 0 || err != 0)
                {
                    if (handle != 0) { opus_encoder_destroy(handle); handle = 0; }
                    return;
                }
            }
            // DualSense BT DSP expects strict 200-byte CBR 160 kbps 48 kHz stereo CELT 10 ms frames.
            int rcFrame = opus_encoder_ctl(handle, OpusSetExpertFrameDurationRequest, OpusFramesize10Ms);
            int rcRate = opus_encoder_ctl(handle, OpusSetBitrateRequest, bitrateBps);
            int rcVbr = opus_encoder_ctl(handle, OpusSetVbrRequest, 0); // Strict CBR
            int rcCplx = opus_encoder_ctl(handle, OpusSetComplexityRequest, Math.Clamp(complexity, 0, 10));
            _ = opus_encoder_ctl(handle, OpusSetDtxRequest, 0);
            _ = opus_encoder_ctl(handle, OpusSetInbandFecRequest, 0);
            _ = opus_encoder_ctl(handle, OpusSetForceModeRequest, ModeCeltOnly);
            if (rcFrame != 0 || rcRate != 0 || rcVbr != 0 || rcCplx != 0)
            {
                opus_encoder_destroy(handle);
                handle = 0;
            }
        }
        catch
        {
            if (handle != 0) { try { opus_encoder_destroy(handle); } catch { } handle = 0; }
        }
    }

    public int Encode48kStereo10ms(ReadOnlySpan<short> pcm480Stereo, Span<byte> out200)
    {
        if (handle == 0 || disposed) return 0;
        if (pcm480Stereo.Length < FrameSamples * Channels || out200.Length < 200) return 0;
        int len = opus_encode(handle, ref MemoryMarshal.GetReference(pcm480Stereo), FrameSamples, ref MemoryMarshal.GetReference(out200), 200);
        if (len <= 0) return 0;
        if (len < 200) out200[len..200].Clear();
        return len;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (handle != 0)
        {
            try { opus_encoder_destroy(handle); } catch { }
            handle = 0;
        }
    }
}

// Native libopus (opus.dll) 48 kHz mono decoder for DualSense BT 0xD4 microphone uplink packets.
internal sealed class NativeOpusDecoder : IOpusFrameDecoder
{
    const int SampleRate = 48000;
    const int Channels = 1;
    const int FrameSamples = 480; // 10.0 ms @ 48 kHz

    [DllImport("opus", CallingConvention = CallingConvention.Cdecl)]
    static extern nint opus_decoder_create(int fs, int channels, out int error);

    [DllImport("opus", CallingConvention = CallingConvention.Cdecl)]
    static extern void opus_decoder_destroy(nint st);

    [DllImport("opus", CallingConvention = CallingConvention.Cdecl)]
    static extern int opus_decode(nint st, ref byte data, int len, ref short pcm, int frameSize, int decodeFec);

    nint handle;
    bool disposed;

    public bool IsAvailable => handle != 0 && !disposed;

    public NativeOpusDecoder()
    {
        if (!NativeOpusEncoder.EnsureLoaded()) return;
        try
        {
            handle = opus_decoder_create(SampleRate, Channels, out int err);
            if (handle == 0 || err != 0)
            {
                if (handle != 0) { opus_decoder_destroy(handle); handle = 0; }
            }
        }
        catch
        {
            if (handle != 0) { try { opus_decoder_destroy(handle); } catch { } handle = 0; }
        }
    }

    public int Decode48kMono10ms(ReadOnlySpan<byte> opusPacket, Span<short> out480Mono)
    {
        if (handle == 0 || disposed || opusPacket.IsEmpty || out480Mono.Length < FrameSamples) return 0;
        int decoded = opus_decode(handle, ref MemoryMarshal.GetReference(opusPacket), opusPacket.Length,
            ref MemoryMarshal.GetReference(out480Mono), FrameSamples, 0);
        return decoded > 0 ? decoded : 0;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (handle != 0)
        {
            try { opus_decoder_destroy(handle); } catch { }
            handle = 0;
        }
    }
}

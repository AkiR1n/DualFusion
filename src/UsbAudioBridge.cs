using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Threading;
using HIDMaestro;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace DualFusion;

// Dedicated-worker ultra-low-latency lossless 48 kHz 4-channel PCM bridge for wired USB Composite DualSense / Edge.
// - HIDMaestro audio callbacks ONLY copy into a bounded lock-free queue (zero blocking COM/WASAPI calls on callback thread).
// - Worker thread owns WASAPI lifecycle, resamples non-48 kHz streams with persistent per-stream state, prefills before Play(),
//   monitors PlaybackStopped for async WASAPI failures, drops only excess whole frames on drift, and reports IsHapticsActive
//   strictly after successful 4-channel Quad enqueue.
internal sealed class UsbAudioBridge : IDisposable
{
    const int TargetRate = 48000;
    const int MaxQueueChunks = 16;
    const int MaxBufferMs = 70;
    const int TargetTrimMs = 35;
    const int PrefillMinMs = 15;
    const int RetryCooldownMs = 600;
    const int HapticHoldMs = 350;

    readonly record struct AudioChunk(byte[] Data, int Channels, int SampleRate, bool HasContent, bool HasHaptics);

    readonly HMUsbAudio? usbAudio;
    readonly ConcurrentQueue<AudioChunk> queue = new();
    readonly AutoResetEvent wake = new(false);
    readonly ManualResetEvent stop = new(false);
    readonly Thread worker;

    MMDevice? physicalDevice;
    WasapiOut? wasapiOut;
    BufferedWaveProvider? buffer;
    int physicalChannels;
    bool physicalQuad;
    bool playbackStarted;
    volatile bool outputStoppedByError;
    volatile bool closeRequested;
    volatile bool reopenRequested;
    long lastRetryTick;
    long lastHapticTick;
    long bridgedChunks;
    byte[]? scratchOut;
    bool loggedBridgeStart;
    bool loggedStereoFallback;
    volatile bool disposed;

    // Persistent linear resampler state for non-48 kHz input streams
    int resampleSrcRate;
    int resampleSrcCh;
    double resamplePhase;
    readonly short[] resamplePrev = new short[4];
    bool resampleHasPrev;

    public bool IsPhysicalQuad => physicalQuad;
    public bool IsStreaming => usbAudio?.Output?.IsStreaming == true;
    public bool IsHapticsActive => !disposed && physicalQuad && Environment.TickCount64 - Interlocked.Read(ref lastHapticTick) <= HapticHoldMs;
    public long BridgedChunks => Interlocked.Read(ref bridgedChunks);

    public UsbAudioBridge(HMUsbAudio? virtualUsbAudio)
    {
        usbAudio = virtualUsbAudio;
        worker = new Thread(WorkerLoop) { IsBackground = true, Name = "DualSense USB Audio Bridge" };
        worker.Start();
        if (usbAudio?.Output != null)
        {
            usbAudio.Output.FramesReceived += OnVirtualAudioFrames;
            usbAudio.Output.StreamingChanged += OnStreamingChanged;
        }
    }

    void SignalWake()
    {
        if (disposed) return;
        try { wake.Set(); } catch { }
    }

    public void RequestReopen()
    {
        if (disposed) return;
        reopenRequested = true;
        SignalWake();
    }

    void OnStreamingChanged(HMAudioOutput sender, bool streaming)
    {
        if (disposed) return;
        if (!streaming)
        {
            closeRequested = true;
            SignalWake();
        }
    }

    void OnVirtualAudioFrames(HMAudioOutput sender, ReadOnlyMemory<byte> pcmBytes)
    {
        if (disposed) return;
        int srcCh = Math.Max(2, sender.Channels);
        int srcRate = sender.SampleRateHz > 0 ? sender.SampleRateHz : TargetRate;
        int srcFrameBytes = srcCh * 2;
        var span = pcmBytes.Span;
        int frames = span.Length / srcFrameBytes;
        if (frames <= 0) return;

        bool hasContent = false;
        bool hasHaptics = false;
        for (int i = 0; i < frames; i++)
        {
            int off = i * srcFrameBytes;
            short s0 = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(off, 2));
            short s1 = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(off + 2, 2));
            if (Math.Abs((int)s0) > 8 || Math.Abs((int)s1) > 8) hasContent = true;
            if (srcCh >= 4)
            {
                short h0 = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(off + 4, 2));
                short h1 = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(off + 6, 2));
                if (Math.Abs((int)h0) > 16 || Math.Abs((int)h1) > 16)
                {
                    hasHaptics = true;
                    hasContent = true;
                }
            }
            if (hasHaptics && hasContent) break;
        }

        // Fast non-blocking bounded handoff to worker thread
        while (queue.Count >= MaxQueueChunks)
            queue.TryDequeue(out _);

        int byteLen = frames * srcFrameBytes;
        var copy = new byte[byteLen];
        span[..byteLen].CopyTo(copy);
        queue.Enqueue(new AudioChunk(copy, srcCh, srcRate, hasContent, hasHaptics));
        SignalWake();
    }

    void WorkerLoop()
    {
        WaitHandle[] waits = [stop, wake];
        try
        {
            while (!stop.WaitOne(0))
            {
                if (reopenRequested)
                {
                    reopenRequested = false;
                    while (queue.TryDequeue(out _)) { }
                    CloseOutput();
                    lastRetryTick = 0;
                }
                if (outputStoppedByError)
                {
                    outputStoppedByError = false;
                    CloseOutput();
                    lastRetryTick = Environment.TickCount64;
                }
                if (closeRequested && queue.IsEmpty)
                {
                    closeRequested = false;
                    CloseOutput();
                }

                bool processed = false;
                while (!stop.WaitOne(0) && queue.TryDequeue(out var chunk))
                {
                    processed = true;
                    if (reopenRequested)
                    {
                        reopenRequested = false;
                        while (queue.TryDequeue(out _)) { }
                        CloseOutput();
                        lastRetryTick = 0;
                        break;
                    }
                    if (outputStoppedByError)
                    {
                        outputStoppedByError = false;
                        CloseOutput();
                        lastRetryTick = Environment.TickCount64;
                    }
                    ProcessChunk(chunk);
                }

                if (!processed)
                {
                    if (WaitHandle.WaitAny(waits, wasapiOut != null ? 500 : 2000) == 0) break;
                }
            }
        }
        finally
        {
            CloseOutput();
        }
    }

    void ProcessChunk(AudioChunk chunk)
    {
        if (wasapiOut == null)
        {
            if (!chunk.HasContent) return;
            if (!TryOpenPhysical()) return;
        }
        var buf = buffer;
        var outDev = wasapiOut;
        if (buf == null || outDev == null) return;

        try
        {
            int dstCh = physicalQuad && physicalChannels == 4 ? 4 : 2;
            int dstFrameBytes = dstCh * 2;
            int srcFrames = chunk.Data.Length / (chunk.Channels * 2);
            if (srcFrames <= 0) return;

            // Trim only excess whole frames when clock drift accumulates above MaxBufferMs (avoid hard silence glitches).
            int maxBytes = (TargetRate * MaxBufferMs / 1000) * dstFrameBytes;
            int targetBytes = (TargetRate * TargetTrimMs / 1000) * dstFrameBytes;
            if (buf.BufferedBytes > maxBytes)
            {
                int drop = ((buf.BufferedBytes - targetBytes) / dstFrameBytes) * dstFrameBytes;
                if (drop > 0)
                {
                    byte[] sink = EnsureScratch(ref scratchOut, Math.Min(drop, 8192));
                    while (drop > 0)
                    {
                        int n = buf.Read(sink, 0, Math.Min(drop, sink.Length));
                        if (n <= 0) break;
                        drop -= n;
                    }
                }
            }

            int outBytes;
            byte[] dst;
            if (chunk.SampleRate == TargetRate)
            {
                outBytes = srcFrames * dstFrameBytes;
                dst = EnsureScratch(ref scratchOut, outBytes);
                if (dstCh == 4)
                    PackToQuad(chunk.Data, chunk.Channels, srcFrames, dst.AsSpan(0, outBytes));
                else
                    PackToStereo(chunk.Data, chunk.Channels, srcFrames, dst.AsSpan(0, outBytes));
            }
            else
            {
                int estFrames = (int)Math.Ceiling(srcFrames * (double)TargetRate / chunk.SampleRate) + 4;
                dst = EnsureScratch(ref scratchOut, estFrames * dstFrameBytes);
                int outFrames = ResampleLinear(chunk.Data, chunk.Channels, chunk.SampleRate, srcFrames, dstCh, dst);
                outBytes = outFrames * dstFrameBytes;
            }

            if (outBytes <= 0) return;
            buf.AddSamples(dst, 0, outBytes);

            // Prefill at least PrefillMinMs before starting playback to prevent startup underrun clicks.
            int prefillBytes = (TargetRate * PrefillMinMs / 1000) * dstFrameBytes;
            if (!playbackStarted && buf.BufferedBytes >= prefillBytes)
            {
                outDev.Play();
                playbackStarted = true;
            }

            // Report active voice-coil haptics strictly AFTER successful 4-channel Quad enqueue.
            if (physicalQuad && chunk.HasHaptics)
                Interlocked.Exchange(ref lastHapticTick, Environment.TickCount64);

            Interlocked.Increment(ref bridgedChunks);
        }
        catch (Exception ex)
        {
            Log.Write("有线 DS5 音频直通写入异常，将重试：" + ex.Message);
            CloseOutput();
            lastRetryTick = Environment.TickCount64;
        }
    }

    int ResampleLinear(ReadOnlySpan<byte> src, int srcCh, int srcRate, int srcFrames, int dstCh, Span<byte> dst)
    {
        if (srcRate <= 0 || srcFrames <= 0) return 0;
        if (resampleSrcRate != srcRate || resampleSrcCh != srcCh)
        {
            resampleSrcRate = srcRate;
            resampleSrcCh = srcCh;
            resamplePhase = 0.0;
            Array.Clear(resamplePrev);
            resampleHasPrev = false;
        }

        double step = (double)srcRate / TargetRate;
        int srcStride = srcCh * 2;
        int dstStride = dstCh * 2;
        int maxDstFrames = dst.Length / dstStride;
        int outIdx = 0;

        static short ReadSample(ReadOnlySpan<byte> data, short[] prev, bool hasPrev, int chCount, int stride, int frameIdx, int ch)
        {
            if (ch >= chCount) return 0;
            if (frameIdx < 0) return hasPrev ? prev[ch] : (short)0;
            int off = frameIdx * stride + ch * 2;
            return BinaryPrimitives.ReadInt16LittleEndian(data.Slice(off, 2));
        }

        double pos = resamplePhase;
        while (pos < srcFrames && outIdx < maxDstFrames)
        {
            int i0 = (int)Math.Floor(pos);
            double frac = pos - i0;
            int i1 = i0 + 1;
            if (i1 >= srcFrames) break;

            int dOff = outIdx * dstStride;
            for (int c = 0; c < dstCh; c++)
            {
                short a = ReadSample(src, resamplePrev, resampleHasPrev, srcCh, srcStride, i0, c);
                short b = ReadSample(src, resamplePrev, resampleHasPrev, srcCh, srcStride, i1, c);
                int interp = (int)Math.Round(a + (b - a) * frac);
                BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(dOff + c * 2, 2), (short)Math.Clamp(interp, short.MinValue, short.MaxValue));
            }
            outIdx++;
            pos += step;
        }

        // Save last frame for seamless phase continuity into the next chunk
        int lastOff = (srcFrames - 1) * srcStride;
        for (int c = 0; c < Math.Min(4, srcCh); c++)
            resamplePrev[c] = BinaryPrimitives.ReadInt16LittleEndian(src.Slice(lastOff + c * 2, 2));
        resampleHasPrev = true;
        resamplePhase = Math.Max(-1.0, pos - srcFrames);
        return outIdx;
    }

    internal static void PackToQuad(ReadOnlySpan<byte> src, int srcChannels, int frames, Span<byte> dstQuad)
    {
        if (srcChannels == 4)
        {
            src[..(frames * 8)].CopyTo(dstQuad);
            return;
        }
        int srcStride = srcChannels * 2;
        for (int i = 0; i < frames; i++)
        {
            int sOff = i * srcStride;
            int dOff = i * 8;
            src.Slice(sOff, 4).CopyTo(dstQuad.Slice(dOff, 4));
            if (srcChannels >= 4)
                src.Slice(sOff + 4, 4).CopyTo(dstQuad.Slice(dOff + 4, 4));
            else
                dstQuad.Slice(dOff + 4, 4).Clear();
        }
    }

    internal static void PackToStereo(ReadOnlySpan<byte> src, int srcChannels, int frames, Span<byte> dstStereo)
    {
        if (srcChannels == 2)
        {
            src[..(frames * 4)].CopyTo(dstStereo);
            return;
        }
        int srcStride = srcChannels * 2;
        for (int i = 0; i < frames; i++)
            src.Slice(i * srcStride, 4).CopyTo(dstStereo.Slice(i * 4, 4));
    }

    static byte[] EnsureScratch(ref byte[]? buf, int needed)
    {
        if (buf == null || buf.Length < needed)
            buf = new byte[Math.Max(needed, 4096)];
        return buf;
    }

    bool TryOpenPhysical()
    {
        long now = Environment.TickCount64;
        if (now - lastRetryTick < RetryCooldownMs) return false;
        lastRetryTick = now;

        MMDevice? dev = null;
        WasapiOut? output = null;
        try
        {
            dev = AudioGuard.OpenPhysicalRenderEndpointForBridge(out int ch, out uint mask, out string? err);
            if (dev == null)
            {
                if (!loggedBridgeStart && !string.IsNullOrEmpty(err))
                {
                    loggedBridgeStart = true;
                    Log.Write("有线 DS5 音频直通未找到实体 USB 声卡：" + err);
                }
                return false;
            }

            bool quad = AudioGuard.IsQuadraphonic(ch, mask);
            WaveFormat waveFmt;
            int outChannels;
            if (quad)
            {
                uint playMask = (mask == 0u || (mask & 0x33u) == 0x33u) ? 0x33u : 0x603u;
                waveFmt = new AudioGuard.QuadPcmWaveFormat(TargetRate, 16, 4, playMask);
                outChannels = 4;
            }
            else
            {
                waveFmt = new WaveFormat(TargetRate, 16, 2);
                outChannels = 2;
            }

            var prov = new BufferedWaveProvider(waveFmt)
            {
                BufferDuration = TimeSpan.FromMilliseconds(140),
                DiscardOnBufferOverflow = true,
                ReadFully = true
            };

            try
            {
                output = new WasapiOut(dev, AudioClientShareMode.Shared, useEventSync: true, latency: 20);
                output.Init(prov);
            }
            catch
            {
                output?.Dispose();
                output = new WasapiOut(dev, AudioClientShareMode.Shared, useEventSync: false, latency: 25);
                output.Init(prov);
            }

            var capturedOut = output;
            capturedOut.PlaybackStopped += (_, e) =>
            {
                if (disposed || !ReferenceEquals(wasapiOut, capturedOut)) return;
                if (e.Exception != null)
                    Log.Write("有线 DS5 音频直通播放线程异常，准备重连：" + e.Exception.Message);
                outputStoppedByError = true;
                SignalWake();
            };

            physicalDevice = dev;
            wasapiOut = output;
            buffer = prov;
            physicalChannels = outChannels;
            physicalQuad = quad;
            playbackStarted = false;
            dev = null;
            output = null;

            if (!loggedBridgeStart)
            {
                loggedBridgeStart = true;
                Log.Write($"有线复合 DS5 音频直通已启动（实体 USB 声卡 {outChannels}ch, quad={quad}）");
            }
            if (!quad && !loggedStereoFallback)
            {
                loggedStereoFallback = true;
                Log.Write($"有线复合 DS5 实体 USB 声卡当前为 {ch} 声道，已先直通扬声器（设四声道可启用完整 4ch 触觉）");
            }
            return true;
        }
        catch (Exception ex)
        {
            Log.Write("有线复合 DS5 音频直通初始化失败：" + ex.Message);
            output?.Dispose();
            dev?.Dispose();
            return false;
        }
    }

    void CloseOutput()
    {
        Interlocked.Exchange(ref lastHapticTick, 0);
        physicalQuad = false;
        playbackStarted = false;
        resampleHasPrev = false;
        resamplePhase = 0.0;
        var outDev = wasapiOut;
        var dev = physicalDevice;
        wasapiOut = null;
        physicalDevice = null;
        buffer = null;
        try { outDev?.Stop(); } catch { }
        try { outDev?.Dispose(); } catch { }
        try { dev?.Dispose(); } catch { }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (usbAudio?.Output != null)
        {
            usbAudio.Output.FramesReceived -= OnVirtualAudioFrames;
            usbAudio.Output.StreamingChanged -= OnStreamingChanged;
        }
        stop.Set();
        try { wake.Set(); } catch { }
        if (worker.Join(1500))
        {
            stop.Dispose();
            wake.Dispose();
        }
    }
}

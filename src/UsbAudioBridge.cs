using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Threading;
using HIDMaestro;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace DualFusion;

// Dedicated-worker ultra-low-latency lossless 48 kHz 4-channel PCM bridge for wired USB Composite DualSense / Edge.
// - HIDMaestro audio callbacks ONLY copy into a bounded ArrayPool-backed lock-free queue (zero blocking COM/WASAPI calls, zero steady-state heap allocations).
// - Worker thread owns WASAPI lifecycle, resamples non-48 kHz streams with persistent per-stream state, prefills before Play() with short-pulse flush/drain,
//   monitors generation-tagged PlaybackStopped for async WASAPI failures, drops only excess whole frames on drift, and reports IsHapticsActive
//   strictly after successful 4-channel Quad enqueue.
internal sealed class UsbAudioBridge : IDisposable
{
    internal const int TargetRate = 48000;
    internal const int MaxQueueChunks = 16;
    internal const int MaxBufferMs = 70;
    internal const int TargetTrimMs = 35;
    internal const int PrefillMinMs = 15;
    internal const int PrefillFlushTimeoutMs = 18;
    internal const int DrainTailMs = 35;
    internal const int DrainPollMs = 10;
    internal const int MaxDrainMs = 160;
    internal const int RetryCooldownMs = 600;
    internal const int HapticHoldMs = 350;

    internal readonly record struct AudioChunk(byte[] Buffer, int Length, int Channels, int SampleRate, bool HasContent, bool HasHaptics);

    internal enum IdleAction
    {
        Wait,
        StartPlayback,
        CloseOutput
    }

    internal readonly record struct IdleDecision(IdleAction Action, int WaitMs);

    internal struct StreamLifecycle
    {
        bool outputOpen;
        bool playbackStarted;
        bool hasRetryCooldown;
        long retryUntilTick;
        bool hasPrefillWait;
        long prefillStartTick;
        bool hasAudioActivity;
        long lastAudioActivityTick;
        bool isDraining;
        long drainStartTick;

        public readonly bool OutputOpen => outputOpen;
        public readonly bool PlaybackStarted => playbackStarted;
        public readonly bool IsDraining => isDraining;

        public readonly bool CanAttemptOpen(long now) => !hasRetryCooldown || now >= retryUntilTick;

        public void OnOpenSucceeded()
        {
            outputOpen = true;
            playbackStarted = false;
            hasRetryCooldown = false;
            hasPrefillWait = false;
            hasAudioActivity = false;
            isDraining = false;
        }

        public void OnOpenFailed(long now)
        {
            outputOpen = false;
            playbackStarted = false;
            hasRetryCooldown = true;
            retryUntilTick = now + RetryCooldownMs;
            hasPrefillWait = false;
            hasAudioActivity = false;
            isDraining = false;
        }

        public void OnClosed(bool byError, long now)
        {
            outputOpen = false;
            playbackStarted = false;
            hasPrefillWait = false;
            hasAudioActivity = false;
            isDraining = false;
            if (byError)
            {
                hasRetryCooldown = true;
                retryUntilTick = now + RetryCooldownMs;
            }
        }

        public void OnReopenRequested()
        {
            hasRetryCooldown = false;
        }

        public bool OnSamplesAdded(int bufferedBytes, int prefillBytes, long now)
        {
            isDraining = false;
            hasAudioActivity = true;
            lastAudioActivityTick = now;

            if (playbackStarted) return false;
            if (bufferedBytes >= prefillBytes)
            {
                playbackStarted = true;
                hasPrefillWait = false;
                return true;
            }
            if (bufferedBytes > 0 && !hasPrefillWait)
            {
                hasPrefillWait = true;
                prefillStartTick = now;
            }
            return false;
        }

        public IdleDecision EvaluateIdle(bool closeRequested, bool queueEmpty, int bufferedBytes, long now)
        {
            if (!outputOpen) return new IdleDecision(IdleAction.Wait, 2000);
            if (!queueEmpty) return new IdleDecision(IdleAction.Wait, 0);

            if (closeRequested)
            {
                if (!playbackStarted)
                {
                    if (bufferedBytes > 0)
                    {
                        playbackStarted = true;
                        hasPrefillWait = false;
                        hasAudioActivity = true;
                        lastAudioActivityTick = now;
                        isDraining = true;
                        drainStartTick = now;
                        return new IdleDecision(IdleAction.StartPlayback, DrainPollMs);
                    }
                    return new IdleDecision(IdleAction.CloseOutput, 0);
                }

                if (!isDraining)
                {
                    isDraining = true;
                    drainStartTick = now;
                }

                long drainElapsed = Math.Max(0, now - drainStartTick);
                if (drainElapsed >= MaxDrainMs)
                    return new IdleDecision(IdleAction.CloseOutput, 0);

                if (bufferedBytes > 0)
                {
                    hasAudioActivity = true;
                    lastAudioActivityTick = now;
                    int wait = (int)Math.Min(DrainPollMs, MaxDrainMs - drainElapsed);
                    return new IdleDecision(IdleAction.Wait, Math.Max(1, wait));
                }

                long sinceAudio = hasAudioActivity ? Math.Max(0, now - lastAudioActivityTick) : DrainTailMs;
                if (sinceAudio >= DrainTailMs)
                    return new IdleDecision(IdleAction.CloseOutput, 0);

                long tailRem = DrainTailMs - sinceAudio;
                long capRem = MaxDrainMs - drainElapsed;
                return new IdleDecision(IdleAction.Wait, Math.Max(1, (int)Math.Min(tailRem, capRem)));
            }

            isDraining = false;
            if (!playbackStarted && bufferedBytes > 0)
            {
                if (!hasPrefillWait)
                {
                    hasPrefillWait = true;
                    prefillStartTick = now;
                }

                long elapsed = Math.Max(0, now - prefillStartTick);
                if (elapsed >= PrefillFlushTimeoutMs)
                {
                    playbackStarted = true;
                    hasPrefillWait = false;
                    hasAudioActivity = true;
                    lastAudioActivityTick = now;
                    return new IdleDecision(IdleAction.StartPlayback, 500);
                }

                int wait = (int)Math.Clamp(PrefillFlushTimeoutMs - elapsed, 1, PrefillFlushTimeoutMs);
                return new IdleDecision(IdleAction.Wait, wait);
            }

            return new IdleDecision(IdleAction.Wait, 500);
        }
    }

    internal sealed class PooledChunkQueue
    {
        readonly ConcurrentQueue<AudioChunk> queue = new();
        readonly ArrayPool<byte> pool;
        readonly int maxChunks;

        public PooledChunkQueue(int maxChunks = MaxQueueChunks, ArrayPool<byte>? pool = null)
        {
            this.maxChunks = Math.Max(1, maxChunks);
            this.pool = pool ?? ArrayPool<byte>.Shared;
        }

        public bool IsEmpty => queue.IsEmpty;
        public int Count => queue.Count;

        public bool EnqueueCopy(ReadOnlySpan<byte> pcm, int channels, int sampleRate, bool hasContent, bool hasHaptics)
        {
            if (pcm.IsEmpty) return false;
            while (queue.Count >= maxChunks && queue.TryDequeue(out var dropped))
                Return(dropped);

            byte[] rented = pool.Rent(pcm.Length);
            bool enqueued = false;
            try
            {
                pcm.CopyTo(rented);
                queue.Enqueue(new AudioChunk(rented, pcm.Length, channels, sampleRate, hasContent, hasHaptics));
                enqueued = true;
                return true;
            }
            finally
            {
                if (!enqueued) pool.Return(rented, clearArray: false);
            }
        }

        public bool TryDequeue(out AudioChunk chunk) => queue.TryDequeue(out chunk);

        public void Return(AudioChunk chunk)
        {
            if (chunk.Buffer != null)
                pool.Return(chunk.Buffer, clearArray: false);
        }

        public int Clear()
        {
            int cleared = 0;
            while (queue.TryDequeue(out var chunk))
            {
                Return(chunk);
                cleared++;
            }
            return cleared;
        }
    }

    internal struct LinearResampler
    {
        int srcRate;
        int srcCh;
        double phase;
        short prev0, prev1, prev2, prev3;
        bool hasPrev;

        public readonly bool IsActive => hasPrev || srcRate != 0;

        public void Reset()
        {
            srcRate = 0;
            srcCh = 0;
            phase = 0.0;
            prev0 = prev1 = prev2 = prev3 = 0;
            hasPrev = false;
        }

        readonly short GetPrev(int ch) => ch switch
        {
            0 => prev0,
            1 => prev1,
            2 => prev2,
            3 => prev3,
            _ => 0
        };

        void SetPrev(int ch, short val)
        {
            switch (ch)
            {
                case 0: prev0 = val; break;
                case 1: prev1 = val; break;
                case 2: prev2 = val; break;
                case 3: prev3 = val; break;
            }
        }

        public int Resample(ReadOnlySpan<byte> src, int inCh, int inRate, int srcFrames, int dstCh, Span<byte> dst)
        {
            if (inRate <= 0 || srcFrames <= 0 || inCh <= 0 || dstCh <= 0) return 0;
            int srcStride = inCh * 2;
            int dstStride = dstCh * 2;
            if ((long)srcFrames * srcStride > src.Length || dst.Length < dstStride) return 0;

            if (srcRate != inRate || srcCh != inCh)
            {
                srcRate = inRate;
                srcCh = inCh;
                phase = 0.0;
                prev0 = prev1 = prev2 = prev3 = 0;
                hasPrev = false;
            }

            double step = (double)inRate / TargetRate;
            int maxDstFrames = dst.Length / dstStride;
            int outIdx = 0;

            double pos = phase;
            while (pos < srcFrames && outIdx < maxDstFrames)
            {
                int i0 = (int)Math.Floor(pos);
                double frac = pos - i0;
                int i1 = i0 + 1;
                if (i1 >= srcFrames) break;

                int dOff = outIdx * dstStride;
                for (int c = 0; c < dstCh; c++)
                {
                    short a = c >= inCh
                        ? (short)0
                        : (i0 < 0
                            ? (hasPrev ? GetPrev(c) : (short)0)
                            : BinaryPrimitives.ReadInt16LittleEndian(src.Slice(i0 * srcStride + c * 2, 2)));
                    short b = c >= inCh
                        ? (short)0
                        : BinaryPrimitives.ReadInt16LittleEndian(src.Slice(i1 * srcStride + c * 2, 2));
                    int interp = (int)Math.Round(a + (b - a) * frac);
                    BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(dOff + c * 2, 2), (short)Math.Clamp(interp, short.MinValue, short.MaxValue));
                }
                outIdx++;
                pos += step;
            }

            // Save last frame for seamless phase continuity into the next chunk
            int lastOff = (srcFrames - 1) * srcStride;
            int saveCh = Math.Min(4, inCh);
            for (int c = 0; c < saveCh; c++)
                SetPrev(c, BinaryPrimitives.ReadInt16LittleEndian(src.Slice(lastOff + c * 2, 2)));
            hasPrev = true;
            phase = Math.Max(-1.0, pos - srcFrames);
            return outIdx;
        }
    }

    readonly HMUsbAudio? usbAudio;
    readonly PooledChunkQueue chunks;
    readonly AutoResetEvent wake = new(false);
    readonly ManualResetEvent stop = new(false);
    readonly Thread worker;

    MMDevice? physicalDevice;
    WasapiOut? wasapiOut;
    BufferedWaveProvider? buffer;
    int physicalChannels;
    volatile bool physicalQuad;
    StreamLifecycle lifecycle;
    LinearResampler resampler;
    long outputGenSeq;
    long activeOutputGen;
    long erroredOutputGen;
    bool closeRequested;
    int reopenRequestedFlag;
    long lastHapticTick;
    long bridgedChunks;
    byte[]? scratchOut;
    bool loggedBridgeStart;
    bool loggedStereoFallback;
    int disposedFlag;
    int handleParticipantsDone;

    bool IsDisposed => Volatile.Read(ref disposedFlag) != 0;

    public bool IsPhysicalQuad => physicalQuad;
    public bool IsStreaming => usbAudio?.Output?.IsStreaming == true;
    public bool IsHapticsActive
    {
        get
        {
            if (IsDisposed || !physicalQuad) return false;
            long tick = Interlocked.Read(ref lastHapticTick);
            return tick > 0 && Environment.TickCount64 - tick <= HapticHoldMs;
        }
    }
    public long BridgedChunks => Interlocked.Read(ref bridgedChunks);
    internal bool IsCloseRequested => Volatile.Read(ref closeRequested);

    public UsbAudioBridge(HMUsbAudio? virtualUsbAudio, ArrayPool<byte>? bufferPool = null)
    {
        usbAudio = virtualUsbAudio;
        chunks = new PooledChunkQueue(MaxQueueChunks, bufferPool);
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
        if (IsDisposed) return;
        try { wake.Set(); } catch { }
    }

    public void RequestReopen()
    {
        if (IsDisposed) return;
        Interlocked.Exchange(ref reopenRequestedFlag, 1);
        SignalWake();
    }

    void OnStreamingChanged(HMAudioOutput sender, bool streaming) => HandleStreamingChanged(streaming);

    internal void HandleStreamingChanged(bool streaming)
    {
        if (IsDisposed) return;
        Volatile.Write(ref closeRequested, !streaming);
        SignalWake();
    }

    void OnVirtualAudioFrames(HMAudioOutput sender, ReadOnlyMemory<byte> pcmBytes)
    {
        int srcCh = Math.Clamp(sender.Channels, 2, 16);
        int srcRate = sender.SampleRateHz > 0 ? sender.SampleRateHz : TargetRate;
        HandleFrames(pcmBytes.Span, srcCh, srcRate);
    }

    internal void HandleFrames(ReadOnlySpan<byte> span, int srcCh, int srcRate)
    {
        if (IsDisposed) return;
        srcCh = Math.Clamp(srcCh, 2, 16);
        if (srcRate <= 0) srcRate = TargetRate;
        int srcFrameBytes = srcCh * 2;
        int frames = span.Length / srcFrameBytes;
        if (frames <= 0) return;

        var (hasContent, hasHaptics) = DetectContent(span, srcCh, frames);

        // Clear any stale stop request before enqueueing so a newly resumed stream is never closed on an empty-queue gap.
        Volatile.Write(ref closeRequested, false);
        int byteLen = frames * srcFrameBytes;
        if (!chunks.EnqueueCopy(span[..byteLen], srcCh, srcRate, hasContent, hasHaptics)) return;
        if (IsDisposed)
        {
            chunks.Clear();
            return;
        }
        SignalWake();
    }

    internal static (bool HasContent, bool HasHaptics) DetectContent(ReadOnlySpan<byte> pcm, int channels, int frames)
    {
        if (channels < 2 || frames <= 0) return (false, false);
        int frameBytes = channels * 2;
        if ((long)frames * frameBytes > pcm.Length) return (false, false);

        bool hasContent = false;
        bool hasHaptics = false;
        for (int i = 0; i < frames; i++)
        {
            int off = i * frameBytes;
            short s0 = BinaryPrimitives.ReadInt16LittleEndian(pcm.Slice(off, 2));
            short s1 = BinaryPrimitives.ReadInt16LittleEndian(pcm.Slice(off + 2, 2));
            if (Math.Abs((int)s0) > 8 || Math.Abs((int)s1) > 8) hasContent = true;
            if (channels >= 4)
            {
                short h0 = BinaryPrimitives.ReadInt16LittleEndian(pcm.Slice(off + 4, 2));
                short h1 = BinaryPrimitives.ReadInt16LittleEndian(pcm.Slice(off + 6, 2));
                if (Math.Abs((int)h0) > 16 || Math.Abs((int)h1) > 16)
                {
                    hasHaptics = true;
                    hasContent = true;
                }
            }
            if (hasContent && (hasHaptics || channels < 4)) break;
        }
        return (hasContent, hasHaptics);
    }

    bool CheckPlaybackError()
    {
        long activeGen = Volatile.Read(ref activeOutputGen);
        if (activeGen != 0 && Volatile.Read(ref erroredOutputGen) == activeGen)
        {
            CloseOutput(byError: true, Environment.TickCount64);
            return true;
        }
        return false;
    }

    void WorkerLoop()
    {
        WaitHandle[] waits = [stop, wake];
        try
        {
            while (!stop.WaitOne(0))
            {
                if (Interlocked.Exchange(ref reopenRequestedFlag, 0) != 0)
                {
                    chunks.Clear();
                    CloseOutput(byError: false, Environment.TickCount64);
                    lifecycle.OnReopenRequested();
                }

                CheckPlaybackError();

                bool reopenedDuringDrain = false;
                while (!stop.WaitOne(0) && chunks.TryDequeue(out var chunk))
                {
                    try
                    {
                        if (Interlocked.Exchange(ref reopenRequestedFlag, 0) != 0)
                        {
                            chunks.Clear();
                            CloseOutput(byError: false, Environment.TickCount64);
                            lifecycle.OnReopenRequested();
                            reopenedDuringDrain = true;
                            break;
                        }
                        CheckPlaybackError();
                        ProcessChunk(chunk);
                    }
                    finally
                    {
                        chunks.Return(chunk);
                    }
                }

                if (stop.WaitOne(0)) break;
                if (reopenedDuringDrain) continue;
                if (CheckPlaybackError()) continue;

                long now = Environment.TickCount64;
                bool wantClose = Volatile.Read(ref closeRequested);
                bool queueEmpty = chunks.IsEmpty;

                if (!lifecycle.OutputOpen)
                {
                    if (wantClose && queueEmpty)
                        Volatile.Write(ref closeRequested, false);
                    if (!queueEmpty) continue;
                    if (WaitHandle.WaitAny(waits, 2000) == 0) break;
                    continue;
                }

                int bufferedBytes = buffer?.BufferedBytes ?? 0;
                var decision = lifecycle.EvaluateIdle(wantClose, queueEmpty, bufferedBytes, now);

                if (decision.Action == IdleAction.StartPlayback)
                {
                    var outDev = wasapiOut;
                    if (outDev != null)
                    {
                        try
                        {
                            outDev.Play();
                        }
                        catch (Exception ex)
                        {
                            Log.Write("有线 DS5 音频直通启动播放异常，将重试：" + ex.Message);
                            CloseOutput(byError: true, Environment.TickCount64);
                            continue;
                        }
                    }
                }
                else if (decision.Action == IdleAction.CloseOutput)
                {
                    if (Volatile.Read(ref closeRequested) && chunks.IsEmpty)
                    {
                        Volatile.Write(ref closeRequested, false);
                        CloseOutput(byError: false, now);
                    }
                    continue;
                }

                if (decision.WaitMs > 0)
                {
                    if (WaitHandle.WaitAny(waits, decision.WaitMs) == 0) break;
                }
            }
        }
        finally
        {
            chunks.Clear();
            CloseOutput(byError: false, Environment.TickCount64);
            CompleteHandleParticipant();
        }
    }

    void ProcessChunk(AudioChunk chunk)
    {
        if (wasapiOut == null)
        {
            if (!chunk.HasContent) return;
            if (!TryOpenPhysical(Environment.TickCount64)) return;
        }
        var buf = buffer;
        var outDev = wasapiOut;
        if (buf == null || outDev == null) return;

        try
        {
            int dstCh = physicalQuad && physicalChannels == 4 ? 4 : 2;
            int dstFrameBytes = dstCh * 2;
            int srcFrames = chunk.Length / (chunk.Channels * 2);
            if (srcFrames <= 0) return;

            var srcSpan = chunk.Buffer.AsSpan(0, srcFrames * chunk.Channels * 2);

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
                if (resampler.IsActive) resampler.Reset();
                outBytes = srcFrames * dstFrameBytes;
                dst = EnsureScratch(ref scratchOut, outBytes);
                if (dstCh == 4)
                    PackToQuad(srcSpan, chunk.Channels, srcFrames, dst.AsSpan(0, outBytes));
                else
                    PackToStereo(srcSpan, chunk.Channels, srcFrames, dst.AsSpan(0, outBytes));
            }
            else
            {
                int estFrames = (int)Math.Ceiling(srcFrames * (double)TargetRate / chunk.SampleRate) + 4;
                dst = EnsureScratch(ref scratchOut, estFrames * dstFrameBytes);
                int outFrames = resampler.Resample(srcSpan, chunk.Channels, chunk.SampleRate, srcFrames, dstCh, dst);
                outBytes = outFrames * dstFrameBytes;
            }

            if (outBytes <= 0) return;
            buf.AddSamples(dst, 0, outBytes);

            // Prefill at least PrefillMinMs before starting playback to prevent startup underrun clicks;
            // shorter bursts (< PrefillMinMs) are flushed by WorkerLoop via PrefillFlushTimeoutMs or closeRequested.
            long now = Environment.TickCount64;
            int prefillBytes = (TargetRate * PrefillMinMs / 1000) * dstFrameBytes;
            if (lifecycle.OnSamplesAdded(buf.BufferedBytes, prefillBytes, now))
                outDev.Play();

            // Report active voice-coil haptics strictly AFTER successful 4-channel Quad enqueue.
            if (physicalQuad && chunk.HasHaptics)
                Interlocked.Exchange(ref lastHapticTick, now);

            Interlocked.Increment(ref bridgedChunks);
        }
        catch (Exception ex)
        {
            Log.Write("有线 DS5 音频直通写入异常，将重试：" + ex.Message);
            CloseOutput(byError: true, Environment.TickCount64);
        }
    }

    internal static void PackToQuad(ReadOnlySpan<byte> src, int srcChannels, int frames, Span<byte> dstQuad)
    {
        if (frames <= 0) return;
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
        if (frames <= 0) return;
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

    bool TryOpenPhysical(long now)
    {
        if (!lifecycle.CanAttemptOpen(now)) return false;

        MMDevice? dev = null;
        WasapiOut? output = null;
        try
        {
            dev = AudioGuard.OpenPhysicalRenderEndpointForBridge(out int ch, out uint mask, out string? err);
            if (dev == null)
            {
                lifecycle.OnOpenFailed(Environment.TickCount64);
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

            long myGen = Interlocked.Increment(ref outputGenSeq);
            var capturedOut = output;
            capturedOut.PlaybackStopped += (_, e) =>
            {
                if (IsDisposed || Volatile.Read(ref activeOutputGen) != myGen) return;
                if (e.Exception != null)
                    Log.Write("有线 DS5 音频直通播放线程异常，准备重连：" + e.Exception.Message);
                Volatile.Write(ref erroredOutputGen, myGen);
                SignalWake();
            };

            physicalDevice = dev;
            wasapiOut = output;
            buffer = prov;
            physicalChannels = outChannels;
            physicalQuad = quad;
            Volatile.Write(ref erroredOutputGen, 0);
            Volatile.Write(ref activeOutputGen, myGen);
            lifecycle.OnOpenSucceeded();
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
            lifecycle.OnOpenFailed(Environment.TickCount64);
            return false;
        }
    }

    void CloseOutput(bool byError, long now)
    {
        Volatile.Write(ref activeOutputGen, 0);
        Volatile.Write(ref erroredOutputGen, 0);
        Interlocked.Exchange(ref lastHapticTick, 0);
        physicalQuad = false;
        resampler.Reset();
        lifecycle.OnClosed(byError, now);
        var outDev = wasapiOut;
        var dev = physicalDevice;
        wasapiOut = null;
        physicalDevice = null;
        buffer = null;
        try { outDev?.Stop(); } catch { }
        try { outDev?.Dispose(); } catch { }
        try { dev?.Dispose(); } catch { }
    }

    void CompleteHandleParticipant()
    {
        if (Interlocked.Increment(ref handleParticipantsDone) == 2)
        {
            try { stop.Dispose(); } catch { }
            try { wake.Dispose(); } catch { }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposedFlag, 1) != 0) return;
        if (usbAudio?.Output != null)
        {
            usbAudio.Output.FramesReceived -= OnVirtualAudioFrames;
            usbAudio.Output.StreamingChanged -= OnStreamingChanged;
        }
        try { stop.Set(); } catch { }
        try { wake.Set(); } catch { }
        worker.Join(1500);
        chunks.Clear();
        CompleteHandleParticipant();
    }
}

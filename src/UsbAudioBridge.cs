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
// - HIDMaestro audio callbacks ONLY copy into a bounded ArrayPool-backed queue (zero blocking COM/WASAPI calls, avoids per-chunk byte[] heap allocations).
// - Worker thread owns WASAPI lifecycle, resamples non-48 kHz streams with persistent per-stream state, prefills before Play() with short-pulse flush/drain,
//   monitors per-instance OutputFaultBox for async WASAPI failures, drops only excess whole frames on drift, and reports IsHapticsActive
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

    internal readonly record struct AudioChunk(byte[] Buffer, int Length, int Channels, int SampleRate, bool HasContent, bool HasHaptics, long Epoch = 0);

    internal sealed class OutputFaultBox
    {
        public volatile bool Faulted;
    }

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
        bool isDraining;
        long drainStartTick;
        bool drainEmptyObserved;
        long drainEmptySinceTick;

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
            drainEmptyObserved = false;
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
            drainEmptyObserved = false;
        }

        public void OnClosed(bool byError, long now)
        {
            outputOpen = false;
            playbackStarted = false;
            hasPrefillWait = false;
            hasAudioActivity = false;
            isDraining = false;
            drainEmptyObserved = false;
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
            drainEmptyObserved = false;
            hasAudioActivity = true;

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
                        isDraining = true;
                        drainStartTick = now;
                        drainEmptyObserved = false;
                        return new IdleDecision(IdleAction.StartPlayback, DrainPollMs);
                    }
                    return new IdleDecision(IdleAction.CloseOutput, 0);
                }

                if (!isDraining)
                {
                    isDraining = true;
                    drainStartTick = now;
                    drainEmptyObserved = false;
                }

                long drainElapsed = Math.Max(0, now - drainStartTick);
                if (drainElapsed >= MaxDrainMs)
                    return new IdleDecision(IdleAction.CloseOutput, 0);

                if (bufferedBytes > 0)
                {
                    hasAudioActivity = true;
                    drainEmptyObserved = false;
                    int wait = (int)Math.Min(DrainPollMs, MaxDrainMs - drainElapsed);
                    return new IdleDecision(IdleAction.Wait, Math.Max(1, wait));
                }

                if (!hasAudioActivity)
                    return new IdleDecision(IdleAction.CloseOutput, 0);

                // Measure the WASAPI hardware tail from the first observation that the provider drained to 0,
                // so a delayed worker wakeup cannot prematurely truncate audio that just finished feeding WASAPI.
                if (!drainEmptyObserved)
                {
                    drainEmptyObserved = true;
                    drainEmptySinceTick = now;
                }

                long emptyElapsed = Math.Max(0, now - drainEmptySinceTick);
                if (emptyElapsed >= DrainTailMs)
                    return new IdleDecision(IdleAction.CloseOutput, 0);

                long tailRem = DrainTailMs - emptyElapsed;
                long capRem = MaxDrainMs - drainElapsed;
                return new IdleDecision(IdleAction.Wait, Math.Max(1, (int)Math.Min(tailRem, capRem)));
            }

            isDraining = false;
            drainEmptyObserved = false;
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

        public bool EnqueueCopy(ReadOnlySpan<byte> pcm, int channels, int sampleRate, bool hasContent, bool hasHaptics, long epoch = 0)
        {
            if (pcm.IsEmpty) return false;
            while (queue.Count >= maxChunks && queue.TryDequeue(out var dropped))
                Return(dropped);

            byte[] rented = pool.Rent(pcm.Length);
            bool enqueued = false;
            try
            {
                pcm.CopyTo(rented);
                queue.Enqueue(new AudioChunk(rented, pcm.Length, channels, sampleRate, hasContent, hasHaptics, epoch));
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
    readonly HMAudioOutput? audioOutput;
    readonly PooledChunkQueue chunks;
    readonly AutoResetEvent wake = new(false);
    readonly ManualResetEvent stop = new(false);
    readonly Thread worker;
    readonly bool workerStarted;
    readonly object ctrlGate = new();

    MMDevice? physicalDevice;
    WasapiOut? wasapiOut;
    BufferedWaveProvider? buffer;
    int physicalChannels;
    volatile bool physicalQuad;
    volatile int rumblePct = 100;
    volatile int hostSpeakerPct = 100;
    volatile bool hostSpeakerMuted;
    StreamLifecycle lifecycle;
    LinearResampler resampler;
    OutputFaultBox? activeFaultBox;
    bool closeRequested;
    bool altStreaming = true;
    int inFlightFrames;
    long controlSeq;
    long reopenEpoch;
    long handledReopenEpoch;
    long lastHapticTick;
    long bridgedChunks;
    byte[]? scratchOut;
    bool loggedBridgeStart;
    bool loggedStereoFallback;
    int disposedFlag;
    int handleParticipantsDone;

    bool IsDisposed => Volatile.Read(ref disposedFlag) != 0;

    public bool IsPhysicalQuad => physicalQuad;
    public bool IsStreaming => audioOutput?.IsStreaming == true;
    public void SetRumblePct(int pct) => rumblePct = Math.Clamp(pct, 0, 100);
    internal int EffectiveSpeakerPctForTesting => hostSpeakerMuted ? 0 : hostSpeakerPct;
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
    internal bool IsCloseRequested { get { lock (ctrlGate) return closeRequested; } }
    internal long ControlSeq { get { lock (ctrlGate) return controlSeq; } }
    internal int InFlightFrames { get { lock (ctrlGate) return inFlightFrames; } }

    public UsbAudioBridge(HMUsbAudio? virtualUsbAudio, ArrayPool<byte>? bufferPool = null)
        : this(virtualUsbAudio, bufferPool, startWorker: true) { }

    internal UsbAudioBridge(HMUsbAudio? virtualUsbAudio, ArrayPool<byte>? bufferPool, bool startWorker)
    {
        usbAudio = virtualUsbAudio;
        audioOutput = virtualUsbAudio?.Output;
        chunks = new PooledChunkQueue(MaxQueueChunks, bufferPool);
        worker = new Thread(WorkerLoop) { IsBackground = true, Name = "DualSense USB Audio Bridge" };
        bool subFrames = false, subStream = false, subCtrl = false;
        try
        {
            if (audioOutput != null)
            {
                altStreaming = audioOutput.IsStreaming;
                audioOutput.FramesReceived += OnVirtualAudioFrames;
                subFrames = true;
                audioOutput.StreamingChanged += OnStreamingChanged;
                subStream = true;
            }
            if (usbAudio != null)
            {
                usbAudio.ControlChanged += OnAudioControlChanged;
                subCtrl = true;
            }
            if (startWorker)
            {
                worker.Start();
                workerStarted = true;
            }
        }
        catch
        {
            Interlocked.Exchange(ref disposedFlag, 1);
            if (subCtrl && usbAudio != null) try { usbAudio.ControlChanged -= OnAudioControlChanged; } catch { }
            if (subStream && audioOutput != null) try { audioOutput.StreamingChanged -= OnStreamingChanged; } catch { }
            if (subFrames && audioOutput != null) try { audioOutput.FramesReceived -= OnVirtualAudioFrames; } catch { }
            chunks.Clear();
            try { stop.Dispose(); } catch { }
            try { wake.Dispose(); } catch { }
            throw;
        }
    }

    void OnAudioControlChanged(object? sender, HMAudioControlChangedEventArgs e) =>
        HandleAudioControlChanged(e.Function, e.IsMute, e.MuteValue, e.VolumeDb);

    internal void HandleAudioControlChanged(string? function, bool isMute, bool muteValue, double volumeDb)
    {
        if (IsDisposed) return;
        if (string.Equals(function, "speaker", StringComparison.OrdinalIgnoreCase))
        {
            if (isMute) hostSpeakerMuted = muteValue;
            else hostSpeakerPct = BluetoothPacer.MapHostSpeakerDbToPct(volumeDb);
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
        lock (ctrlGate)
        {
            reopenEpoch++;
            controlSeq++;
            closeRequested = false;
        }
        SignalWake();
    }

    void OnStreamingChanged(HMAudioOutput sender, bool streaming) => HandleStreamingChanged(streaming);

    internal void HandleStreamingChanged(bool streaming)
    {
        if (IsDisposed) return;
        lock (ctrlGate)
        {
            altStreaming = streaming;
            closeRequested = !streaming;
            controlSeq++;
        }
        SignalWake();
    }

    internal bool TryCommitIdleClose(long observedSeq)
    {
        lock (ctrlGate)
        {
            if (!closeRequested || controlSeq != observedSeq || inFlightFrames > 0 || !chunks.IsEmpty)
                return false;
            closeRequested = false;
            return true;
        }
    }

    void OnVirtualAudioFrames(HMAudioOutput sender, ReadOnlyMemory<byte> pcmBytes)
    {
        int srcCh = Math.Clamp(sender.Channels, 2, 16);
        int srcRate = sender.SampleRateHz > 0 ? sender.SampleRateHz : TargetRate;
        HandleFrames(pcmBytes.Span, srcCh, srcRate);
    }

    internal void HandleFrames(ReadOnlySpan<byte> span, int srcCh, int srcRate, bool? streamActiveOverride = null)
    {
        if (IsDisposed) return;
        srcCh = Math.Clamp(srcCh, 2, 16);
        if (srcRate <= 0) srcRate = TargetRate;
        int srcFrameBytes = srcCh * 2;
        int frames = span.Length / srcFrameBytes;
        if (frames <= 0) return;

        // Register in-flight producer + capture epoch at entry BEFORE DetectContent/Rent/Copy
        // so the worker can never commit an idle close while this callback is still mid-enqueue.
        long entrySeq;
        long epoch;
        lock (ctrlGate)
        {
            if (IsDisposed) return;
            inFlightFrames++;
            entrySeq = controlSeq;
            epoch = reopenEpoch;
        }

        bool enqueued = false;
        try
        {
            var (hasContent, hasHaptics) = DetectContent(span, srcCh, frames);
            int byteLen = frames * srcFrameBytes;
            enqueued = chunks.EnqueueCopy(span[..byteLen], srcCh, srcRate, hasContent, hasHaptics, epoch);
        }
        finally
        {
            lock (ctrlGate)
            {
                inFlightFrames--;
                if (enqueued)
                {
                    // When the live audio stream is stopped (audioOutput.IsStreaming == false, or explicit stopped test override),
                    // a late trailing frame arriving AFTER worker already consumed closeRequested must re-arm closeRequested
                    // (without clobbering a newer StreamingChanged(true) -> altStreaming == true) so WASAPI drains & closes cleanly!
                    bool liveStopped = streamActiveOverride.HasValue
                        ? !streamActiveOverride.Value
                        : (audioOutput != null && !audioOutput.IsStreaming);
                    if (liveStopped)
                    {
                        if (!altStreaming) closeRequested = true;
                    }
                    else if (!closeRequested || (controlSeq == entrySeq && (audioOutput == null || altStreaming)))
                    {
                        closeRequested = false;
                    }
                    controlSeq++;
                }
            }
            if (IsDisposed)
                chunks.Clear();
            else
                SignalWake();
        }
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
        var box = Volatile.Read(ref activeFaultBox);
        if (box != null && box.Faulted)
        {
            CloseOutput(byError: true, Environment.TickCount64);
            return true;
        }
        return false;
    }

    bool HandlePendingReopen()
    {
        long targetEpoch;
        lock (ctrlGate) targetEpoch = reopenEpoch;
        if (targetEpoch == handledReopenEpoch) return false;
        handledReopenEpoch = targetEpoch;
        // Do NOT peek-purge concurrently (can race with producer eviction); the dequeue loop skips chunk.Epoch < handledReopenEpoch safely.
        CloseOutput(byError: false, Environment.TickCount64);
        lifecycle.OnReopenRequested();
        return true;
    }

    void WorkerLoop()
    {
        WaitHandle[] waits = [stop, wake];
        try
        {
            while (!stop.WaitOne(0))
            {
                HandlePendingReopen();
                CheckPlaybackError();

                bool reopenedDuringDrain = false;
                while (!stop.WaitOne(0) && chunks.TryDequeue(out var chunk))
                {
                    try
                    {
                        if (HandlePendingReopen())
                        {
                            reopenedDuringDrain = true;
                            if (chunk.Epoch < handledReopenEpoch) break;
                        }
                        if (chunk.Epoch < handledReopenEpoch) continue;
                        CheckPlaybackError();
                        ProcessChunk(chunk);
                        if (reopenedDuringDrain) break;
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
                bool wantClose;
                long observedSeq;
                bool producerInFlight;
                lock (ctrlGate)
                {
                    wantClose = closeRequested;
                    observedSeq = controlSeq;
                    producerInFlight = inFlightFrames > 0;
                }
                bool queueEmpty = !producerInFlight && chunks.IsEmpty;

                if (!lifecycle.OutputOpen)
                {
                    if (wantClose && queueEmpty)
                        TryCommitIdleClose(observedSeq);
                    if (!chunks.IsEmpty) continue;
                    int waitMs = producerInFlight ? 1 : 2000;
                    if (WaitHandle.WaitAny(waits, waitMs) == 0) break;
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
                    if (TryCommitIdleClose(observedSeq))
                        CloseOutput(byError: false, now);
                    continue;
                }

                int idleWaitMs = decision.WaitMs > 0 ? decision.WaitMs : (producerInFlight && chunks.IsEmpty ? 1 : 0);
                if (idleWaitMs > 0)
                {
                    if (WaitHandle.WaitAny(waits, idleWaitMs) == 0) break;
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
        int spkPct = hostSpeakerMuted ? 0 : hostSpeakerPct;
        if (wasapiOut == null)
        {
            if (!chunk.HasContent || (spkPct == 0 && !chunk.HasHaptics)) return;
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
            int scalePct = rumblePct;
            if (chunk.SampleRate == TargetRate)
            {
                if (resampler.IsActive) resampler.Reset();
                outBytes = srcFrames * dstFrameBytes;
                dst = EnsureScratch(ref scratchOut, outBytes);
                if (dstCh == 4)
                    PackToQuad(srcSpan, chunk.Channels, srcFrames, dst.AsSpan(0, outBytes), scalePct, spkPct);
                else
                    PackToStereo(srcSpan, chunk.Channels, srcFrames, dst.AsSpan(0, outBytes), spkPct);
            }
            else
            {
                int estFrames = (int)Math.Ceiling(srcFrames * (double)TargetRate / chunk.SampleRate) + 4;
                dst = EnsureScratch(ref scratchOut, estFrames * dstFrameBytes);
                int outFrames = resampler.Resample(srcSpan, chunk.Channels, chunk.SampleRate, srcFrames, dstCh, dst);
                outBytes = outFrames * dstFrameBytes;
                if (spkPct < 100 && outFrames > 0)
                    ScaleSpeakerInPlace(dst.AsSpan(0, outBytes), dstCh, outFrames, spkPct);
                if (dstCh == 4 && scalePct < 100 && outFrames > 0)
                    ScaleQuadHapticsInPlace(dst.AsSpan(0, outBytes), outFrames, scalePct);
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
            if (physicalQuad && chunk.HasHaptics && scalePct > 0)
                Interlocked.Exchange(ref lastHapticTick, now);

            Interlocked.Increment(ref bridgedChunks);
        }
        catch (Exception ex)
        {
            Log.Write("有线 DS5 音频直通写入异常，将重试：" + ex.Message);
            CloseOutput(byError: true, Environment.TickCount64);
        }
    }

    internal static void ScaleSpeakerInPlace(Span<byte> pcm, int channels, int frames, int speakerPct)
    {
        int pct = Math.Clamp(speakerPct, 0, 100);
        if (pct >= 100 || frames <= 0 || channels < 2) return;
        int stride = channels * 2;
        for (int i = 0; i < frames; i++)
        {
            int off = i * stride;
            if (pct == 0)
            {
                pcm.Slice(off, 4).Clear();
                continue;
            }
            short s0 = BinaryPrimitives.ReadInt16LittleEndian(pcm.Slice(off, 2));
            short s1 = BinaryPrimitives.ReadInt16LittleEndian(pcm.Slice(off + 2, 2));
            BinaryPrimitives.WriteInt16LittleEndian(pcm.Slice(off, 2), (short)(s0 * pct / 100));
            BinaryPrimitives.WriteInt16LittleEndian(pcm.Slice(off + 2, 2), (short)(s1 * pct / 100));
        }
    }

    internal static void ScaleQuadHapticsInPlace(Span<byte> quadPcm, int frames, int hapticPct)
    {
        int pct = Math.Clamp(hapticPct, 0, 100);
        if (pct >= 100 || frames <= 0) return;
        for (int i = 0; i < frames; i++)
        {
            int off = i * 8;
            if (pct == 0)
            {
                quadPcm.Slice(off + 4, 4).Clear();
                continue;
            }
            short h0 = BinaryPrimitives.ReadInt16LittleEndian(quadPcm.Slice(off + 4, 2));
            short h1 = BinaryPrimitives.ReadInt16LittleEndian(quadPcm.Slice(off + 6, 2));
            BinaryPrimitives.WriteInt16LittleEndian(quadPcm.Slice(off + 4, 2), (short)(h0 * pct / 100));
            BinaryPrimitives.WriteInt16LittleEndian(quadPcm.Slice(off + 6, 2), (short)(h1 * pct / 100));
        }
    }

    internal static void PackToQuad(ReadOnlySpan<byte> src, int srcChannels, int frames, Span<byte> dstQuad, int hapticPct = 100, int speakerPct = 100)
    {
        if (frames <= 0) return;
        int pct = Math.Clamp(hapticPct, 0, 100);
        int spkPct = Math.Clamp(speakerPct, 0, 100);
        if (srcChannels == 4 && pct >= 100 && spkPct >= 100)
        {
            src[..(frames * 8)].CopyTo(dstQuad);
            return;
        }
        int srcStride = srcChannels * 2;
        for (int i = 0; i < frames; i++)
        {
            int sOff = i * srcStride;
            int dOff = i * 8;
            if (spkPct >= 100)
            {
                src.Slice(sOff, 4).CopyTo(dstQuad.Slice(dOff, 4));
            }
            else if (spkPct == 0)
            {
                dstQuad.Slice(dOff, 4).Clear();
            }
            else
            {
                short s0 = BinaryPrimitives.ReadInt16LittleEndian(src.Slice(sOff, 2));
                short s1 = BinaryPrimitives.ReadInt16LittleEndian(src.Slice(sOff + 2, 2));
                BinaryPrimitives.WriteInt16LittleEndian(dstQuad.Slice(dOff, 2), (short)(s0 * spkPct / 100));
                BinaryPrimitives.WriteInt16LittleEndian(dstQuad.Slice(dOff + 2, 2), (short)(s1 * spkPct / 100));
            }
            if (srcChannels >= 4 && pct > 0)
            {
                if (pct >= 100)
                {
                    src.Slice(sOff + 4, 4).CopyTo(dstQuad.Slice(dOff + 4, 4));
                }
                else
                {
                    short h0 = BinaryPrimitives.ReadInt16LittleEndian(src.Slice(sOff + 4, 2));
                    short h1 = BinaryPrimitives.ReadInt16LittleEndian(src.Slice(sOff + 6, 2));
                    BinaryPrimitives.WriteInt16LittleEndian(dstQuad.Slice(dOff + 4, 2), (short)(h0 * pct / 100));
                    BinaryPrimitives.WriteInt16LittleEndian(dstQuad.Slice(dOff + 6, 2), (short)(h1 * pct / 100));
                }
            }
            else
            {
                dstQuad.Slice(dOff + 4, 4).Clear();
            }
        }
    }

    internal static void PackToStereo(ReadOnlySpan<byte> src, int srcChannels, int frames, Span<byte> dstStereo, int speakerPct = 100)
    {
        if (frames <= 0) return;
        int spkPct = Math.Clamp(speakerPct, 0, 100);
        if (spkPct == 0)
        {
            dstStereo[..(frames * 4)].Clear();
            return;
        }
        if (srcChannels == 2 && spkPct >= 100)
        {
            src[..(frames * 4)].CopyTo(dstStereo);
            return;
        }
        int srcStride = srcChannels * 2;
        for (int i = 0; i < frames; i++)
        {
            int sOff = i * srcStride;
            int dOff = i * 4;
            if (spkPct >= 100)
            {
                src.Slice(sOff, 4).CopyTo(dstStereo.Slice(dOff, 4));
            }
            else
            {
                short s0 = BinaryPrimitives.ReadInt16LittleEndian(src.Slice(sOff, 2));
                short s1 = BinaryPrimitives.ReadInt16LittleEndian(src.Slice(sOff + 2, 2));
                BinaryPrimitives.WriteInt16LittleEndian(dstStereo.Slice(dOff, 2), (short)(s0 * spkPct / 100));
                BinaryPrimitives.WriteInt16LittleEndian(dstStereo.Slice(dOff + 2, 2), (short)(s1 * spkPct / 100));
            }
        }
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
                try { output?.Dispose(); } catch { }
                output = null;
                output = new WasapiOut(dev, AudioClientShareMode.Shared, useEventSync: false, latency: 25);
                output.Init(prov);
            }

            var faultBox = new OutputFaultBox();
            var capturedOut = output;
            capturedOut.PlaybackStopped += (_, e) =>
            {
                bool isCurrent = !IsDisposed && ReferenceEquals(Volatile.Read(ref activeFaultBox), faultBox);
                if (isCurrent && e.Exception != null)
                    Log.Write("有线 DS5 音频直通播放线程异常，准备重连：" + e.Exception.Message);
                faultBox.Faulted = true;
                if (isCurrent) SignalWake();
            };

            physicalDevice = dev;
            wasapiOut = output;
            buffer = prov;
            physicalChannels = outChannels;
            physicalQuad = quad;
            Volatile.Write(ref activeFaultBox, faultBox);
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
            try { output?.Dispose(); } catch { }
            try { dev?.Dispose(); } catch { }
            lifecycle.OnOpenFailed(Environment.TickCount64);
            return false;
        }
    }

    void CloseOutput(bool byError, long now)
    {
        Volatile.Write(ref activeFaultBox, null);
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
        try
        {
            if (usbAudio != null)
            {
                try { usbAudio.ControlChanged -= OnAudioControlChanged; } catch { }
            }
            if (audioOutput != null)
            {
                try { audioOutput.FramesReceived -= OnVirtualAudioFrames; } catch { }
                try { audioOutput.StreamingChanged -= OnStreamingChanged; } catch { }
            }
            try { stop.Set(); } catch { }
            try { wake.Set(); } catch { }
            if (workerStarted)
            {
                try
                {
                    if (!worker.Join(1500))
                        Log.Write("有线 DS5 音频直通工作线程关闭超时（将在后台收尾）");
                }
                catch { }
            }
            else
            {
                CompleteHandleParticipant();
            }
        }
        finally
        {
            chunks.Clear();
            CompleteHandleParticipant();
        }
    }
}

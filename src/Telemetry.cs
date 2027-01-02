using System;
using System.Diagnostics;
using System.Threading;

namespace DualFusion;

// Zero-GC hardware telemetry ring & precision diagnostics aggregator.
// Populated ONLY when Telemetry diagnostics UI is open (Engine.DiagnosticsRequested == true).
sealed class TelemetryCollector
{
    public const int Sectors = 64;
    public const int IntervalWindow = 300;
    public const int ScatterWindow = 48;
    public const int TrailWindow = 48;
    public const int ImuWindow = 128;
    public const int ButtonCount = 25;
    public const double ChatterThresholdMs = 15.0;

    readonly object gate = new();

    // Stick circularity envelopes & recenter scatter (0 = Left, 1 = Right)
    readonly float[] leftSectors = new float[Sectors];
    readonly float[] rightSectors = new float[Sectors];
    readonly float[] leftScatterX = new float[ScatterWindow];
    readonly float[] leftScatterY = new float[ScatterWindow];
    readonly float[] rightScatterX = new float[ScatterWindow];
    readonly float[] rightScatterY = new float[ScatterWindow];
    int leftScatterCount, leftScatterHead;
    int rightScatterCount, rightScatterHead;
    bool leftWasPushed, rightWasPushed;
    double leftMaxRestPct, rightMaxRestPct;
    double leftLastRestPct, rightLastRestPct;

    // 256-step native trigger linearity coverage (4 x 64 bits = 256 values)
    readonly ulong[] ltSeen = new ulong[4];
    readonly ulong[] rtSeen = new ulong[4];
    byte ltMax, rtMax;

    // Polling interval window (ms), sliding QPC frame-rate window & 3 MHz onboard sensor clock loss tracking
    struct RateCheckpoint { public long QpcTicks; public long TotalFrames; }
    const int RateRingCapacity = 16;
    readonly RateCheckpoint[] rateRing = new RateCheckpoint[RateRingCapacity];
    int rateRingHead, rateRingCount;
    long rateLastCpQpc, rateFirstQpc, rateLastQpc;
    double rateFreq;
    long lastSampleWallMs;
    readonly double[] intervalsMs = new double[IntervalWindow];
    readonly double[] sortScratch = new double[IntervalWindow];
    int intervalCount, intervalHead;
    long prevQpcTicks;
    bool hasPrevSensorTs;
    uint prevSensorTs;
    readonly double[] sensorDeltaUs = new double[64];
    int sensorDeltaCount, sensorDeltaHead;
    long expectedFrames, droppedFrames;
    long totalSamples;

    // Pipeline conversion latency (honest internal processing time in microseconds)
    double pipelineSumUs, pipelineMaxUs;
    long pipelineCount;

    // Button chatter & minimum pulse width tracking
    int prevBits;
    readonly double[] btnDownMs = new double[ButtonCount];
    readonly double[] btnUpMs = new double[ButtonCount];
    readonly double[] btnMinPulseMs = new double[ButtonCount];
    readonly int[] btnPressCount = new int[ButtonCount];
    int chatterMask;

    // Touchpad dual-finger trails
    readonly short[] trail1X = new short[TrailWindow];
    readonly short[] trail1Y = new short[TrailWindow];
    readonly short[] trail2X = new short[TrailWindow];
    readonly short[] trail2Y = new short[TrailWindow];
    int trail1Count, trail1Head, lastTrailId1 = -1;
    int trail2Count, trail2Head, lastTrailId2 = -1;

    // 6-axis IMU resting noise rolling buffer
    readonly short[] gyroX = new short[ImuWindow];
    readonly short[] gyroY = new short[ImuWindow];
    readonly short[] gyroZ = new short[ImuWindow];
    readonly short[] accX = new short[ImuWindow];
    readonly short[] accY = new short[ImuWindow];
    readonly short[] accZ = new short[ImuWindow];
    int imuCount, imuHead;

    Frame latestFrame;
    bool hasFrame;
    long deviceGeneration;

    public TelemetryCollector()
    {
        Reset();
    }

    public void BindDeviceGeneration(long devGen)
    {
        if (devGen <= 0) return;
        lock (gate)
        {
            if (deviceGeneration == devGen) return;
            ResetLocked();
            deviceGeneration = devGen;
        }
    }

    public void Reset()
    {
        lock (gate)
        {
            ResetLocked();
            deviceGeneration = 0;
        }
    }

    void ResetLocked()
    {
            Array.Clear(leftSectors);
            Array.Clear(rightSectors);
            Array.Clear(leftScatterX);
            Array.Clear(leftScatterY);
            Array.Clear(rightScatterX);
            Array.Clear(rightScatterY);
            leftScatterCount = leftScatterHead = 0;
            rightScatterCount = rightScatterHead = 0;
            leftWasPushed = rightWasPushed = false;
            leftMaxRestPct = rightMaxRestPct = 0;
            leftLastRestPct = rightLastRestPct = 0;

            Array.Clear(ltSeen);
            Array.Clear(rtSeen);
            ltMax = rtMax = 0;

            Array.Clear(intervalsMs);
            intervalCount = intervalHead = 0;
            prevQpcTicks = 0;
            rateRingHead = rateRingCount = 0;
            rateLastCpQpc = rateFirstQpc = rateLastQpc = 0;
            rateFreq = 0;
            lastSampleWallMs = 0;
            hasPrevSensorTs = false;
            prevSensorTs = 0;
            Array.Clear(sensorDeltaUs);
            sensorDeltaCount = sensorDeltaHead = 0;
            expectedFrames = droppedFrames = 0;
            totalSamples = 0;

            pipelineSumUs = pipelineMaxUs = 0;
            pipelineCount = 0;

            prevBits = 0;
            for (int i = 0; i < ButtonCount; i++)
            {
                btnDownMs[i] = -1;
                btnUpMs[i] = -1;
                btnMinPulseMs[i] = 0;
                btnPressCount[i] = 0;
            }
            chatterMask = 0;

            trail1Count = trail1Head = 0; lastTrailId1 = -1;
            trail2Count = trail2Head = 0; lastTrailId2 = -1;

            imuCount = imuHead = 0;
            hasFrame = false;
            latestFrame = default;
    }

    // Records a multi-frame kernel batch (e.g. GetRawInputBuffer / RAWHID) without synthesizing uniform
    // timestamps: effective windowed MeasuredHz counts EVERY frame in the batch, while arrival intervals,
    // jitter sigma, and button pulse widths use ONLY the real arrival QPC timestamp.
    public void RecordBatch(ReadOnlySpan<Frame> frames, long batchQpcTicks, double pipelineUs = 0, double tickFrequency = 0, long deviceGeneration = 0)
    {
        for (int i = 0; i < frames.Length; i++)
            Record(frames[i], batchQpcTicks, i == frames.Length - 1 ? pipelineUs : 0, tickFrequency, isBatchInterior: i > 0, deviceGeneration: deviceGeneration);
    }

    public void Record(Frame f, long qpcTicks, double pipelineUs = 0, double tickFrequency = 0, bool isBatchInterior = false, long deviceGeneration = 0)
    {
        double freq = tickFrequency > 0 ? tickFrequency : Stopwatch.Frequency;
        double nowMs = qpcTicks * 1000.0 / freq;

        lock (gate)
        {
            if (deviceGeneration > 0 && this.deviceGeneration != deviceGeneration)
            {
                ResetLocked();
                this.deviceGeneration = deviceGeneration;
            }
            latestFrame = f;
            hasFrame = true;
            totalSamples++;
            lastSampleWallMs = Environment.TickCount64;

            // 1a. Windowed effective frame rate (counts every valid frame, including batched arrivals, without fake interpolation)
            if (rateLastQpc > 0 && (qpcTicks < rateLastQpc || (qpcTicks - rateLastQpc) * 1000.0 / freq > 2000.0))
            {
                rateRingHead = rateRingCount = 0;
                rateFirstQpc = rateLastCpQpc = 0;
            }
            rateFreq = freq;
            rateLastQpc = qpcTicks;
            if (rateFirstQpc == 0)
            {
                rateFirstQpc = qpcTicks;
                rateLastCpQpc = qpcTicks;
                rateRing[rateRingHead] = new RateCheckpoint { QpcTicks = qpcTicks, TotalFrames = totalSamples };
                rateRingHead = (rateRingHead + 1) % RateRingCapacity;
                if (rateRingCount < RateRingCapacity) rateRingCount++;
            }
            else if (qpcTicks == rateLastCpQpc && rateRingCount > 0)
            {
                // Keep same-timestamp batch checkpoints anchored at the end of the batch (eliminates fencepost inflation).
                int lastIdx = (rateRingHead - 1 + RateRingCapacity) % RateRingCapacity;
                rateRing[lastIdx].TotalFrames = totalSamples;
            }
            else if ((qpcTicks - rateLastCpQpc) * 1000.0 / freq >= 120.0)
            {
                rateLastCpQpc = qpcTicks;
                rateRing[rateRingHead] = new RateCheckpoint { QpcTicks = qpcTicks, TotalFrames = totalSamples };
                rateRingHead = (rateRingHead + 1) % RateRingCapacity;
                if (rateRingCount < RateRingCapacity) rateRingCount++;
            }

            // 1b. Host arrival interval (only true arrival edges; never synthesize sub-batch intervals!)
            if (!isBatchInterior)
            {
                if (prevQpcTicks > 0 && qpcTicks > prevQpcTicks)
                {
                    double dtMs = (qpcTicks - prevQpcTicks) * 1000.0 / freq;
                    if (dtMs > 0.05 && dtMs < 500.0)
                    {
                        intervalsMs[intervalHead] = dtMs;
                        intervalHead = (intervalHead + 1) % IntervalWindow;
                        if (intervalCount < IntervalWindow) intervalCount++;
                    }
                }
                prevQpcTicks = qpcTicks;
            }

            // 2. Pipeline conversion latency (only counted when > 0, i.e., active conversion mode)
            if (pipelineUs > 0)
            {
                pipelineSumUs += pipelineUs;
                if (pipelineUs > pipelineMaxUs) pipelineMaxUs = pipelineUs;
                pipelineCount++;
            }

            // 3. Onboard 3 MHz sensor clock packet-loss estimation (1 tick = 1/3 us).
            // Once a sensor clock is established (hasPrevSensorTs), exact 0u is a valid 32-bit wraparound tick.
            if (f.Full && (f.SensorTimestamp != 0 || hasPrevSensorTs))
            {
                if (hasPrevSensorTs)
                {
                    uint diffTicks = unchecked(f.SensorTimestamp - prevSensorTs);
                    double dtUs = diffTicks / 3.0;
                    if (dtUs >= 200.0 && dtUs <= 250_000.0)
                    {
                        sensorDeltaUs[sensorDeltaHead] = dtUs;
                        sensorDeltaHead = (sensorDeltaHead + 1) % sensorDeltaUs.Length;
                        if (sensorDeltaCount < sensorDeltaUs.Length) sensorDeltaCount++;

                        if (sensorDeltaCount >= 8)
                        {
                            double nominalUs = EstimateNominalUsLocked();
                            if (nominalUs >= 250.0)
                            {
                                int span = Math.Max(1, (int)Math.Round(dtUs / nominalUs));
                                if (span <= 64)
                                {
                                    expectedFrames += span;
                                    if (dtUs > nominalUs * 1.65 && span > 1)
                                        droppedFrames += span - 1;
                                }
                            }
                        }
                    }
                }
                prevSensorTs = f.SensorTimestamp;
                hasPrevSensorTs = true;
            }
            else if (!f.Full)
            {
                hasPrevSensorTs = false;
            }

            // 4. Stick circularity envelopes & recenter drift
            UpdateStickLocked(f.LX, f.LY, leftSectors, leftScatterX, leftScatterY,
                ref leftScatterCount, ref leftScatterHead, ref leftWasPushed, ref leftMaxRestPct, ref leftLastRestPct);
            UpdateStickLocked(f.RX, f.RY, rightSectors, rightScatterX, rightScatterY,
                ref rightScatterCount, ref rightScatterHead, ref rightWasPushed, ref rightMaxRestPct, ref rightLastRestPct);

            // 5. 256-step native trigger linearity
            MarkTriggerLocked(ltSeen, f.LT, ref ltMax);
            MarkTriggerLocked(rtSeen, f.RT, ref rtMax);

            // 6. Button chatter & pulse width
            int changed = f.Bits ^ prevBits;
            if (changed != 0)
            {
                for (int i = 0; i < ButtonCount; i++)
                {
                    int bit = 1 << i;
                    if ((changed & bit) == 0) continue;
                    bool down = (f.Bits & bit) != 0;
                    if (down)
                    {
                        btnPressCount[i]++;
                        if (btnUpMs[i] >= 0)
                        {
                            double gap = nowMs - btnUpMs[i];
                            if (gap > 0 && gap < ChatterThresholdMs)
                                chatterMask |= bit;
                        }
                        btnDownMs[i] = nowMs;
                    }
                    else
                    {
                        if (btnDownMs[i] >= 0)
                        {
                            double pulse = nowMs - btnDownMs[i];
                            if (pulse > 0)
                            {
                                if (btnMinPulseMs[i] == 0 || pulse < btnMinPulseMs[i])
                                    btnMinPulseMs[i] = pulse;
                                if (pulse < ChatterThresholdMs)
                                    chatterMask |= bit;
                            }
                        }
                        btnUpMs[i] = nowMs;
                    }
                }
                prevBits = f.Bits;
            }

            // 7. Touchpad trails
            if (f.Full)
            {
                if (f.Finger >= 0)
                {
                    if (f.Finger != lastTrailId1) { trail1Count = trail1Head = 0; lastTrailId1 = f.Finger; }
                    trail1X[trail1Head] = (short)Math.Clamp(f.TouchX, 0, 1919);
                    trail1Y[trail1Head] = (short)Math.Clamp(f.TouchY, 0, 1079);
                    trail1Head = (trail1Head + 1) % TrailWindow;
                    if (trail1Count < TrailWindow) trail1Count++;
                }
                else lastTrailId1 = -1;

                if (f.Finger2 >= 0)
                {
                    if (f.Finger2 != lastTrailId2) { trail2Count = trail2Head = 0; lastTrailId2 = f.Finger2; }
                    trail2X[trail2Head] = (short)Math.Clamp(f.TouchX2, 0, 1919);
                    trail2Y[trail2Head] = (short)Math.Clamp(f.TouchY2, 0, 1079);
                    trail2Head = (trail2Head + 1) % TrailWindow;
                    if (trail2Count < TrailWindow) trail2Count++;
                }
                else lastTrailId2 = -1;

                // 8. 6-axis IMU buffer
                gyroX[imuHead] = f.Pitch;
                gyroY[imuHead] = f.Yaw;
                gyroZ[imuHead] = f.Roll;
                accX[imuHead] = f.AccelX;
                accY[imuHead] = f.AccelY;
                accZ[imuHead] = f.AccelZ;
                imuHead = (imuHead + 1) % ImuWindow;
                if (imuCount < ImuWindow) imuCount++;
            }
        }
    }

    static void UpdateStickLocked(
        byte rawX, byte rawY,
        float[] sectors, float[] scatterX, float[] scatterY,
        ref int scatterCount, ref int scatterHead,
        ref bool wasPushed, ref double maxRestPct, ref double lastRestPct)
    {
        // DualSense 8-bit neutral sits between 127 and 128 (127.5), full travel radius = 127.5.
        double nx = (rawX - 127.5) / 127.5;
        double ny = (rawY - 127.5) / 127.5;
        double r = Math.Sqrt(nx * nx + ny * ny);
        double pct = r * 100.0;

        if (r >= 0.35)
        {
            wasPushed = true;
            double angle = Math.Atan2(ny, nx);
            if (angle < 0) angle += Math.PI * 2.0;
            int sector = (int)(angle / (Math.PI * 2.0) * Sectors) % Sectors;
            if ((float)r > sectors[sector])
                sectors[sector] = (float)r;
        }
        else if (r <= 0.22)
        {
            lastRestPct = pct;
            if (pct > maxRestPct) maxRestPct = pct;
            if (wasPushed)
            {
                wasPushed = false;
                scatterX[scatterHead] = (float)nx;
                scatterY[scatterHead] = (float)ny;
                scatterHead = (scatterHead + 1) % ScatterWindow;
                if (scatterCount < ScatterWindow) scatterCount++;
            }
        }
    }

    static void MarkTriggerLocked(ulong[] seen, byte val, ref byte maxVal)
    {
        seen[val >> 6] |= 1UL << (val & 63);
        if (val > maxVal) maxVal = val;
    }

    double EstimateNominalUsLocked()
    {
        int n = sensorDeltaCount;
        for (int i = 0; i < n; i++) sortScratch[i] = sensorDeltaUs[i];
        Array.Sort(sortScratch, 0, n);
        // Use lower quartile (~30th percentile) so burst drops don't inflate the nominal interval.
        return sortScratch[Math.Max(0, (n * 3) / 10)];
    }

    int ComputeWindowedHzLocked()
    {
        if (rateRingCount == 0 || rateFreq <= 0 || rateLastQpc <= rateFirstQpc) return 0;
        double spanMs = (rateLastQpc - rateFirstQpc) * 1000.0 / rateFreq;
        if (spanMs < 150.0) return 0;
        int bestIdx = -1;
        double bestDiff = double.MaxValue;
        for (int i = 0; i < rateRingCount; i++)
        {
            double dtMs = (rateLastQpc - rateRing[i].QpcTicks) * 1000.0 / rateFreq;
            if (dtMs < 150.0 || dtMs > 1500.0) continue;
            double diff = Math.Abs(dtMs - 1000.0);
            if (diff < bestDiff) { bestDiff = diff; bestIdx = i; }
        }
        if (bestIdx < 0) return 0;
        double winMs = (rateLastQpc - rateRing[bestIdx].QpcTicks) * 1000.0 / rateFreq;
        long df = totalSamples - rateRing[bestIdx].TotalFrames;
        return winMs > 0.5 && df > 0 ? (int)Math.Round(df * 1000.0 / winMs) : 0;
    }

    public void CopyTo(TelemetrySnapshot dst)
    {
        lock (gate)
        {
            dst.HasFrame = hasFrame;
            dst.Latest = latestFrame;
            dst.TotalSamples = totalSamples;
            dst.LastSampleWallMs = lastSampleWallMs;
            dst.DeviceGeneration = deviceGeneration;

            Array.Copy(leftSectors, dst.LeftSectors, Sectors);
            Array.Copy(rightSectors, dst.RightSectors, Sectors);
            (dst.LeftCircularityErrorPct, dst.LeftCoverageSectors, dst.LeftOverPct) = ComputeCircularity(leftSectors);
            (dst.RightCircularityErrorPct, dst.RightCoverageSectors, dst.RightOverPct) = ComputeCircularity(rightSectors);

            dst.LeftScatterCount = leftScatterCount;
            for (int i = 0; i < leftScatterCount; i++)
            {
                int idx = (leftScatterHead - leftScatterCount + i + ScatterWindow) % ScatterWindow;
                dst.LeftScatterX[i] = leftScatterX[idx];
                dst.LeftScatterY[i] = leftScatterY[idx];
            }
            dst.RightScatterCount = rightScatterCount;
            for (int i = 0; i < rightScatterCount; i++)
            {
                int idx = (rightScatterHead - rightScatterCount + i + ScatterWindow) % ScatterWindow;
                dst.RightScatterX[i] = rightScatterX[idx];
                dst.RightScatterY[i] = rightScatterY[idx];
            }
            dst.LeftRestDriftPct = leftMaxRestPct;
            dst.RightRestDriftPct = rightMaxRestPct;
            dst.RecLeftDeadzone = RecommendDeadzone(leftMaxRestPct);
            dst.RecRightDeadzone = RecommendDeadzone(rightMaxRestPct);

            // Triggers 256-step coverage + 64-bin micro coverage map
            dst.LtMax = ltMax;
            dst.RtMax = rtMax;
            dst.LtUniqueSteps = CountBits256(ltSeen, dst.LtBins);
            dst.RtUniqueSteps = CountBits256(rtSeen, dst.RtBins);

            // Polling rate, jitter, histogram, sparkline
            dst.IntervalCount = intervalCount;
            dst.Bucket1ms = dst.Bucket2ms = dst.Bucket4ms = dst.Bucket8msPlus = 0;
            if (intervalCount > 0)
            {
                double sum = 0, min = double.MaxValue, max = 0;
                for (int i = 0; i < intervalCount; i++)
                {
                    int idx = (intervalHead - intervalCount + i + IntervalWindow) % IntervalWindow;
                    double v = intervalsMs[idx];
                    dst.IntervalsMs[i] = v;
                    sum += v;
                    if (v < min) min = v;
                    if (v > max) max = v;
                    if (v <= 1.5) dst.Bucket1ms++;
                    else if (v <= 3.0) dst.Bucket2ms++;
                    else if (v <= 6.0) dst.Bucket4ms++;
                    else dst.Bucket8msPlus++;
                }
                double avg = sum / intervalCount;
                double sq = 0;
                for (int i = 0; i < intervalCount; i++)
                {
                    double d = dst.IntervalsMs[i] - avg;
                    sq += d * d;
                }
                dst.AvgIntervalMs = avg;
                dst.MinIntervalMs = min;
                dst.MaxIntervalMs = max;
                dst.JitterSigmaMs = Math.Sqrt(sq / intervalCount);
                int winHz = ComputeWindowedHzLocked();
                dst.MeasuredHz = winHz > 0 ? winHz : (avg > 0.05 ? (int)Math.Round(1000.0 / avg) : 0);
            }
            else
            {
                dst.AvgIntervalMs = dst.MinIntervalMs = dst.MaxIntervalMs = dst.JitterSigmaMs = 0;
                dst.MeasuredHz = ComputeWindowedHzLocked();
            }

            dst.ExpectedFrames = expectedFrames;
            dst.DroppedFrames = droppedFrames;
            dst.PacketLossPct = expectedFrames >= 20 ? Math.Min(100.0, droppedFrames * 100.0 / expectedFrames) : 0.0;
            dst.HasSensorClock = expectedFrames >= 20;

            dst.PipelineAvgUs = pipelineCount > 0 ? pipelineSumUs / pipelineCount : 0;
            dst.PipelineMaxUs = pipelineMaxUs;
            dst.HasPipelineTiming = pipelineCount > 0;

            // Buttons & chatter
            dst.ChatterMask = chatterMask;
            Array.Copy(btnMinPulseMs, dst.BtnMinPulseMs, ButtonCount);
            Array.Copy(btnPressCount, dst.BtnPressCount, ButtonCount);
            double minPulse = 0;
            int chatterCount = 0;
            for (int i = 0; i < ButtonCount; i++)
            {
                if (btnMinPulseMs[i] > 0 && (minPulse == 0 || btnMinPulseMs[i] < minPulse))
                    minPulse = btnMinPulseMs[i];
                if ((chatterMask & (1 << i)) != 0) chatterCount++;
            }
            dst.ShortestPulseMs = minPulse;
            dst.ChatterCount = chatterCount;

            // Touchpad trails
            dst.Trail1Count = trail1Count;
            for (int i = 0; i < trail1Count; i++)
            {
                int idx = (trail1Head - trail1Count + i + TrailWindow) % TrailWindow;
                dst.Trail1X[i] = trail1X[idx];
                dst.Trail1Y[i] = trail1Y[idx];
            }
            dst.Trail2Count = trail2Count;
            for (int i = 0; i < trail2Count; i++)
            {
                int idx = (trail2Head - trail2Count + i + TrailWindow) % TrailWindow;
                dst.Trail2X[i] = trail2X[idx];
                dst.Trail2Y[i] = trail2Y[idx];
            }

            // 6-axis IMU resting noise RMS
            dst.ImuSampleCount = imuCount;
            if (imuCount >= 8)
            {
                dst.GyroNoiseRms = Compute3AxisRms(gyroX, gyroY, gyroZ, imuCount);
                dst.AccelNoiseRms = Compute3AxisRms(accX, accY, accZ, imuCount);
            }
            else
            {
                dst.GyroNoiseRms = 0;
                dst.AccelNoiseRms = 0;
            }
        }
    }

    static int RecommendDeadzone(double maxRestPct)
    {
        if (maxRestPct <= 0.1) return 3;
        return Math.Clamp((int)Math.Ceiling(maxRestPct + 2.0), 3, 25);
    }

    static (double rmsErrPct, int covered, double overPct) ComputeCircularity(float[] sectors)
    {
        int covered = 0, over = 0;
        double sumSq = 0;
        for (int i = 0; i < sectors.Length; i++)
        {
            double r = sectors[i];
            if (r < 0.65) continue;
            covered++;
            double err = r - 1.0;
            sumSq += err * err;
            if (r > 1.03) over++;
        }
        if (covered < 8) return (0, covered, 0);
        return (Math.Sqrt(sumSq / covered) * 100.0, covered, over * 100.0 / covered);
    }

    static int CountBits256(ulong[] seen, byte[] bins64)
    {
        int total = 0;
        for (int bin = 0; bin < 64; bin++)
        {
            int count = 0;
            int baseVal = bin * 4;
            for (int k = 0; k < 4; k++)
            {
                int v = baseVal + k;
                if ((seen[v >> 6] & (1UL << (v & 63))) != 0)
                {
                    count++;
                    total++;
                }
            }
            bins64[bin] = (byte)count; // 0..4 steps hit in this bucket
        }
        return total;
    }

    static double Compute3AxisRms(short[] a, short[] b, short[] c, int count)
    {
        double ma = 0, mb = 0, mc = 0;
        for (int i = 0; i < count; i++) { ma += a[i]; mb += b[i]; mc += c[i]; }
        ma /= count; mb /= count; mc /= count;
        double sq = 0;
        for (int i = 0; i < count; i++)
        {
            double da = a[i] - ma, db = b[i] - mb, dc = c[i] - mc;
            sq += da * da + db * db + dc * dc;
        }
        return Math.Sqrt(sq / (count * 3.0));
    }
}

sealed class TelemetrySnapshot
{
    public bool HasFrame;
    public Frame Latest;
    public long TotalSamples;
    public long LastSampleWallMs;
    public long DeviceGeneration;

    public readonly float[] LeftSectors = new float[TelemetryCollector.Sectors];
    public readonly float[] RightSectors = new float[TelemetryCollector.Sectors];
    public double LeftCircularityErrorPct, RightCircularityErrorPct;
    public int LeftCoverageSectors, RightCoverageSectors;
    public double LeftOverPct, RightOverPct;

    public readonly float[] LeftScatterX = new float[TelemetryCollector.ScatterWindow];
    public readonly float[] LeftScatterY = new float[TelemetryCollector.ScatterWindow];
    public readonly float[] RightScatterX = new float[TelemetryCollector.ScatterWindow];
    public readonly float[] RightScatterY = new float[TelemetryCollector.ScatterWindow];
    public int LeftScatterCount, RightScatterCount;
    public double LeftRestDriftPct, RightRestDriftPct;
    public int RecLeftDeadzone = 3, RecRightDeadzone = 3;

    public byte LtMax, RtMax;
    public int LtUniqueSteps, RtUniqueSteps;
    public readonly byte[] LtBins = new byte[64];
    public readonly byte[] RtBins = new byte[64];

    public readonly double[] IntervalsMs = new double[TelemetryCollector.IntervalWindow];
    public int IntervalCount;
    public int MeasuredHz;
    public double AvgIntervalMs, MinIntervalMs, MaxIntervalMs, JitterSigmaMs;
    public int Bucket1ms, Bucket2ms, Bucket4ms, Bucket8msPlus;

    public long ExpectedFrames, DroppedFrames;
    public double PacketLossPct;
    public bool HasSensorClock;

    public double PipelineAvgUs, PipelineMaxUs;
    public bool HasPipelineTiming;

    public int ChatterMask;
    public int ChatterCount;
    public double ShortestPulseMs;
    public readonly double[] BtnMinPulseMs = new double[TelemetryCollector.ButtonCount];
    public readonly int[] BtnPressCount = new int[TelemetryCollector.ButtonCount];

    public readonly short[] Trail1X = new short[TelemetryCollector.TrailWindow];
    public readonly short[] Trail1Y = new short[TelemetryCollector.TrailWindow];
    public readonly short[] Trail2X = new short[TelemetryCollector.TrailWindow];
    public readonly short[] Trail2Y = new short[TelemetryCollector.TrailWindow];
    public int Trail1Count, Trail2Count;

    public int ImuSampleCount;
    public double GyroNoiseRms, AccelNoiseRms;
}

internal enum BtPollingIssue
{
    None = 0,
    DirectBasicReport = 1,
    SuspectedSniff = 2
}

// Pure classifier and bilingual Store-safe troubleshooting advisor for abnormal Bluetooth low polling rates (~30-33 Hz).
internal static class BtPollingAdvisor
{
    internal const int LowRateMinHz = 15;
    internal const int LowRateThresholdHz = 60;

    internal static BtPollingIssue Evaluate(bool connected, bool isBluetooth, int rateHz, bool? isFullReport, bool isDirectMode)
    {
        if (!connected || !isBluetooth || rateHz < LowRateMinHz || rateHz >= LowRateThresholdHz)
            return BtPollingIssue.None;
        return isDirectMode && isFullReport == false
            ? BtPollingIssue.DirectBasicReport
            : BtPollingIssue.SuspectedSniff;
    }

    internal static string QuickFlyoutTooltip(BtPollingIssue issue, int rateHz, bool antiSniffEnabled) => issue switch
    {
        BtPollingIssue.DirectBasicReport => L.F(
            "蓝牙直连处于基础报告 0x01（{0} Hz），部分适配器在此模式下回报率偏低。切至 Xbox / DS5 / DS4 通常可激活 0x31 增强报告与防 Sniff 保活（点击查看排查）",
            "BT Direct is on Basic Report 0x01 ({0} Hz), where some adapters throttle polling. Switching to Xbox / DS5 / DS4 typically enables Enhanced 0x31 & anti-sniff keepalive (click for guide)",
            rateHz),
        BtPollingIssue.SuspectedSniff => L.F(
            "蓝牙回报率偏低（{0} Hz，可能处于蓝牙 Sniff 省电模式，约 30ms 间隔）· 防 Sniff 保活{1} · 点击查看排查建议",
            "Low BT polling ({0} Hz; link may be in Bluetooth Sniff ~30 ms power-saving mode) · Anti-sniff {1} · Click for guide",
            rateHz,
            antiSniffEnabled ? L.T("已开启", "ON") : L.T("已关闭", "OFF")),
        _ => ""
    };

    internal static string TelemetryTransportSuffix(BtPollingIssue issue) => issue switch
    {
        BtPollingIssue.DirectBasicReport => L.T(" · 0x01 基础模式偏低", " · Low (0x01 Basic)"),
        BtPollingIssue.SuspectedSniff => L.T(" · 可能处于 Sniff 省电", " · Possible Sniff Mode"),
        _ => ""
    };

    internal static string BuildTroubleshootingTitle(BtPollingIssue issue) => issue switch
    {
        BtPollingIssue.DirectBasicReport => L.T("蓝牙基础报告回报率偏低排查", "Low BT Polling (Basic Report 0x01)"),
        _ => L.T("蓝牙低回报率（可能处于 Sniff 省电）排查", "Low Bluetooth Polling (Possible Sniff Mode)")
    };

    internal static string BuildTroubleshootingBody(
        BtPollingIssue issue,
        int rateHz,
        bool? isFullReport,
        bool antiSniffEnabled,
        long keepAliveSent,
        string btRadioName,
        bool isStoreBuild = false)
    {
        string radioLine = string.IsNullOrWhiteSpace(btRadioName)
            ? ""
            : L.F("· 蓝牙适配器：{0}\n", "• Bluetooth adapter: {0}\n", btRadioName.Trim());
        string reportLabel = isFullReport switch
        {
            true => L.T("完整报告 0x31 (78B)", "Full Report 0x31 (78B)"),
            false => L.T("基础报告 0x01 (10B)", "Basic Report 0x01 (10B)"),
            null => L.T("待识别报告类型", "Report format pending")
        };
        string kaLabel = antiSniffEnabled
            ? L.F("已开启（本次已确认 {0} 包）", "Enabled ({0} pkts confirmed)", keepAliveSent)
            : L.T("已关闭（可在「设置 → 常规」开启）", "Disabled (enable in Settings → General)");
        string header = L.F(
            "当前检测：{0} Hz · {1}\n{2}· 防 Sniff 活动保活：{3}\n\n",
            "Detected: {0} Hz · {1}\n{2}• Activity anti-sniff keepalive: {3}\n\n",
            rateHz, reportLabel, radioLine, kaLabel);

        if (issue == BtPollingIssue.DirectBasicReport)
        {
            return header + L.T(
                "可能原因：\n直连模式为兼容原生游戏不会主动发送 0x05/0x31 切换，手柄停留在 10B 基础报告 0x01，部分蓝牙网卡在此模式下容易降频至 ~30–60 Hz。\n\n建议操作：\n1. 在主面板切换到 Xbox / DS5 / DS4 任一虚拟模式，可自动激活 0x31 完整报告与活动期防 Sniff 保活（多数适配器可提升至 ~250 Hz）。\n2. 若切到虚拟模式后仍维持在 30–33 Hz，请继续检查系统蓝牙电源管理设置。",
                "Likely cause:\nDirect mode intentionally leaves the controller on Basic Report 0x01 (10B) for native DirectInput compatibility; some Bluetooth adapters throttle 0x01 links to ~30–60 Hz.\n\nSuggested steps:\n1. Switch to Xbox, DS5, or DS4 mode to enable Enhanced Report 0x31 and activity-gated anti-sniff keepalive (most adapters reach ~250 Hz).\n2. If polling still stays near 30–33 Hz in virtual mode, check Windows Bluetooth power management settings.");
        }

        string driverStepZh = isStoreBuild
            ? "4. 更新驱动与硬件差异：打开 Windows「设置」→「Windows 更新」→「高级选项」→「可选更新」安装官方蓝牙驱动更新；部分蓝牙 5.3/5.4 USB 接收器固件可能会强制 30ms 间隔，更换其他蓝牙网卡或改用 USB-C 有线连接（250–1000 Hz）通常可规避。"
            : "4. 更新驱动与硬件差异：优先通过 Windows 更新或主板/网卡官网更新正式蓝牙驱动；部分入门级蓝牙 5.3/5.4 USB 接收器固件可能会强制 30ms 间隔，更换其他蓝牙网卡（如 Intel AX200/AX210）或改用 USB-C 有线连接（250–1000 Hz）通常可规避。";
        string driverStepEn = isStoreBuild
            ? "4. Driver updates & hardware differences: Check Windows Settings → Windows Update → Advanced options → Optional updates for official Bluetooth driver updates. Some BT 5.3/5.4 USB dongles enforce a 30 ms interval in firmware; trying another adapter or wired USB-C (250–1000 Hz) typically avoids it."
            : "4. Driver updates & hardware differences: Update your Bluetooth driver via Windows Update or the hardware vendor's official driver. Some budget BT 5.3/5.4 USB dongles enforce a 30 ms interval in firmware; using another adapter (such as Intel AX200/AX210) or wired USB-C (250–1000 Hz) typically avoids it.";

        return header + L.F(
            "可能原因：\n约 30–33 Hz（~30 ms 间隔）常见于 Classic Bluetooth HID 进入 Sniff 省电模式或适配器连接间隔受限。DualFusion 仅在操作期间发送轻量防 Sniff 保活包；若仍长期处于 30–33 Hz，可能是系统电源策略、无线干扰或适配器固件限制所致。\n\n排查建议：\n1. 检查蓝牙电源管理：打开「设备管理器」→ 展开「蓝牙」→ 右键当前蓝牙适配器 →「属性」→「电源管理」→ 取消勾选「允许计算机关闭此设备以节约电源」（同时检查「人体学输入设备」中的蓝牙手柄项）。\n2. 关闭快速配对：打开 Windows「设置」→「蓝牙和其他设备」→「设备」→ 尝试关闭「使用快速配对连接（Swift Pair）」。\n3. 减少 2.4GHz 干扰：USB 蓝牙接收器建议改插 USB 2.0 接口或配合延长线远离机箱/USB 3.0 接口，Wi-Fi 尽量改连 5GHz。\n{0}",
            "Likely cause:\n~30–33 Hz (~30 ms interval) commonly indicates a Classic Bluetooth HID link entering Sniff power-saving mode or an adapter-enforced interval. DualFusion sends lightweight activity-gated anti-sniff keepalives during active input; if the rate stays near 30–33 Hz, Windows power policy, wireless interference, or adapter firmware may be limiting the link.\n\nSuggested checks:\n1. Check Bluetooth power saving: Open Device Manager → Bluetooth → right-click your adapter → Properties → Power Management → uncheck \"Allow the computer to turn off this device to save power\" (also check Bluetooth HID controller entries under Human Interface Devices).\n2. Disable Swift Pair: Open Windows Settings → Bluetooth & devices → Devices → try turning off \"Show notifications to connect using Swift Pair\".\n3. Reduce 2.4 GHz / USB 3.0 interference: Move USB dongles to a USB 2.0 port or extension away from USB 3.0 ports, and prefer 5 GHz Wi-Fi.\n{1}",
            driverStepZh,
            driverStepEn);
    }
}

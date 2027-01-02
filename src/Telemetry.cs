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

    // Polling interval window (ms) & 3 MHz onboard sensor clock loss tracking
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

    public TelemetryCollector()
    {
        Reset();
    }

    public void Reset()
    {
        lock (gate)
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
    }

    public void Record(Frame f, long qpcTicks, double pipelineUs = 0, double tickFrequency = 0)
    {
        double freq = tickFrequency > 0 ? tickFrequency : Stopwatch.Frequency;
        double nowMs = qpcTicks * 1000.0 / freq;

        lock (gate)
        {
            latestFrame = f;
            hasFrame = true;
            totalSamples++;

            // 1. Host polling interval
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

    public void CopyTo(TelemetrySnapshot dst)
    {
        lock (gate)
        {
            dst.HasFrame = hasFrame;
            dst.Latest = latestFrame;
            dst.TotalSamples = totalSamples;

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
                dst.MeasuredHz = avg > 0.05 ? (int)Math.Round(1000.0 / avg) : 0;
            }
            else
            {
                dst.AvgIntervalMs = dst.MinIntervalMs = dst.MaxIntervalMs = dst.JitterSigmaMs = 0;
                dst.MeasuredHz = 0;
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

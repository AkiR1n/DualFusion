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

    // Distributes QPC timestamps evenly across a drained Raw Input / passive HID batch so multi-frame
    // kernel batches (e.g. 4 frames over 16 ms) preserve true polling rate instead of collapsing frames
    // below the 0.05 ms interval filter and misreporting 32-64 Hz.
    public static long DistributeBatchTimestamp(long prevBatchQpc, long nowQpc, int batchCount, int index, double tickFrequency = 0)
    {
        if (batchCount <= 1 || prevBatchQpc <= 0 || nowQpc <= prevBatchQpc)
            return nowQpc;
        double freq = tickFrequency > 0 ? tickFrequency : Stopwatch.Frequency;
        long dt = nowQpc - prevBatchQpc;
        long maxSpan = (long)(freq * 0.5);
        if (dt <= 0 || dt > maxSpan)
            return nowQpc;
        int clampedIdx = Math.Clamp(index, 0, batchCount - 1);
        return prevBatchQpc + (dt * (clampedIdx + 1)) / batchCount;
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

            // 3. Onboard 3 MHz sensor clock packet-loss estimation (1 tick = 1/3 us)
            if (f.Full && f.SensorTimestamp != 0)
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

    internal static BtPollingIssue Evaluate(bool connected, bool isBluetooth, int rateHz, bool isFullReport, bool isDirectMode)
    {
        if (!connected || !isBluetooth || rateHz < LowRateMinHz || rateHz >= LowRateThresholdHz)
            return BtPollingIssue.None;
        return isDirectMode && !isFullReport
            ? BtPollingIssue.DirectBasicReport
            : BtPollingIssue.SuspectedSniff;
    }

    internal static string QuickFlyoutTooltip(BtPollingIssue issue, int rateHz, bool antiSniffEnabled) => issue switch
    {
        BtPollingIssue.DirectBasicReport => L.F(
            "蓝牙直连处于基础报告 0x01（{0} Hz），部分网卡会限制轮询率。切至 Xbox / DS5 / DS4 可激活 0x31 增强报告与防 Sniff 保活（点击查看排查）",
            "BT Direct is on Basic Report 0x01 ({0} Hz). Switch to Xbox / DS5 / DS4 for Enhanced 0x31 & anti-sniff keepalive (click for guide)",
            rateHz),
        BtPollingIssue.SuspectedSniff => L.F(
            "蓝牙回报率偏低（{0} Hz，疑似蓝牙 Sniff 省电模式，约 30ms 间隔）· 防 Sniff 保活{1} · 点击查看排查建议",
            "Low BT polling ({0} Hz, suspected Sniff ~30 ms power-saving) · Anti-sniff {1} · Click for guide",
            rateHz,
            antiSniffEnabled ? L.T("已开启", "ON") : L.T("已关闭", "OFF")),
        _ => ""
    };

    internal static string TelemetryTransportSuffix(BtPollingIssue issue) => issue switch
    {
        BtPollingIssue.DirectBasicReport => L.T(" · 0x01 基础模式偏低", " · Low (0x01 Basic)"),
        BtPollingIssue.SuspectedSniff => L.T(" · 疑似 Sniff 省电", " · Suspected Sniff"),
        _ => ""
    };

    internal static string BuildTroubleshootingTitle(BtPollingIssue issue) => issue switch
    {
        BtPollingIssue.DirectBasicReport => L.T("蓝牙基础报告回报率偏低排查", "Low BT Polling (Basic Report 0x01)"),
        _ => L.T("蓝牙低回报率（疑似 Sniff 省电）排查", "Low Bluetooth Polling (Suspected Sniff Mode)")
    };

    internal static string BuildTroubleshootingBody(
        BtPollingIssue issue,
        int rateHz,
        bool isFullReport,
        bool antiSniffEnabled,
        long keepAliveSent,
        string btRadioName)
    {
        string radioLine = string.IsNullOrWhiteSpace(btRadioName)
            ? ""
            : L.F("· 蓝牙适配器：{0}\n", "• Bluetooth adapter: {0}\n", btRadioName.Trim());
        string reportLabel = isFullReport ? L.T("完整报告 0x31 (78B)", "Full Report 0x31 (78B)") : L.T("基础报告 0x01 (10B)", "Basic Report 0x01 (10B)");
        string kaLabel = antiSniffEnabled
            ? L.F("已开启（本次已发 {0} 包）", "Enabled ({0} pkts sent)", keepAliveSent)
            : L.T("已关闭", "Disabled");
        string header = L.F(
            "当前检测：{0} Hz · {1}\n{2}· 防 Sniff 活动保活：{3}\n\n",
            "Detected: {0} Hz · {1}\n{2}• Activity anti-sniff keepalive: {3}\n\n",
            rateHz, reportLabel, radioLine, kaLabel);

        if (issue == BtPollingIssue.DirectBasicReport)
        {
            return header + L.T(
                "原因说明：\n直连模式为兼容原生游戏不会主动发送 0x05/0x31 切换，手柄停留在 10B 基础报告 0x01，部分蓝牙网卡会将其降频至 ~30–60 Hz。\n\n建议操作：\n1. 在主面板切换到 Xbox / DS5 / DS4 任一虚拟模式，自动激活 0x31 完整报告与活动防 Sniff 保活（正常可达 ~250 Hz）。\n2. 若切到虚拟模式后仍卡在 30–33 Hz，请按下方网卡电源管理排查。",
                "Why this happens:\nDirect mode intentionally leaves the controller on Basic Report 0x01 (10B) for native DirectInput game compatibility; some Bluetooth adapters throttle 0x01 links to ~30–60 Hz.\n\nRecommended steps:\n1. Switch to Xbox, DS5, or DS4 mode to activate Enhanced Report 0x31 and activity-gated anti-sniff keepalive (typically ~250 Hz).\n2. If polling still stays near 30–33 Hz in virtual mode, check Bluetooth adapter power management in Device Manager.");
        }

        return header + L.T(
            "原因说明：\n30–33 Hz（约 30 ms 间隔）是 Classic Bluetooth HID 掉入 Sniff 省电模式的典型特征。DualFusion 已在操作期间自动发送轻量防 Sniff 保活包；若依然锁在 30–33 Hz，说明系统电源策略或蓝牙网卡固件强制维持了 Sniff 间隔。\n\n逐项排查建议：\n1. 关闭蓝牙电源管理：打开「设备管理器」→ 展开「蓝牙」→ 右键你的蓝牙适配器 →「属性」→「电源管理」→ 取消勾选「允许计算机关闭此设备以节约电源」（同时检查「人体学输入设备」中的蓝牙手柄项）。\n2. 关闭快速配对干扰：打开 Windows「设置」→「蓝牙和其他设备」→「设备」→ 关闭「使用快速配对连接（Swift Pair）」。\n3. 减少 2.4GHz 干扰：USB 蓝牙接收器请插到 USB 2.0 口或使用延长线远离机箱/USB 3.0 口，Wi-Fi 尽量改连 5GHz。\n4. 驱动与适配器差异：安装主板/网卡官网正式蓝牙驱动；部分入门级蓝牙 5.3/5.4 USB 接收器固件会硬锁 30ms Sniff，更换 Intel AX200/AX210 等板载网卡或改用 USB-C 有线（250–1000 Hz）可彻底规避。",
            "Why this happens:\n30–33 Hz (~30 ms interval) is the classic signature of a Bluetooth HID link stuck in Sniff power-saving mode. DualFusion sends lightweight activity-gated anti-sniff keepalives during active play; if the rate stays locked at 30–33 Hz, Windows power policy or the adapter firmware is enforcing Sniff.\n\nTroubleshooting checklist:\n1. Disable Bluetooth power saving: Open Device Manager → Bluetooth → right-click your adapter → Properties → Power Management → uncheck \"Allow the computer to turn off this device to save power\" (also check Bluetooth HID controller entries under Human Interface Devices).\n2. Turn off Swift Pair: Windows Settings → Bluetooth & devices → Devices → turn off \"Show notifications to connect using Swift Pair\".\n3. Reduce 2.4 GHz / USB 3.0 interference: Move USB dongles to a USB 2.0 port or extension away from USB 3.0 ports, and prefer 5 GHz Wi-Fi.\n4. Driver & adapter limits: Install the vendor's official Bluetooth driver. Certain budget BT 5.3/5.4 USB dongles hard-lock 30 ms Sniff in firmware; Intel AX200/AX210 adapters or wired USB-C (250–1000 Hz) bypass this limit.");
    }
}

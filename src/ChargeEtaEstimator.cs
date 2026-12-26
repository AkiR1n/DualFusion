using System;

namespace DualFusion;

internal enum ChargePhase
{
    None = 0,
    ConstantCurrent = 1,
    ConstantVoltage = 2,
    Full = 3
}

internal enum ChargeEtaState
{
    NotCharging = 0,
    Estimating = 1,
    Charged = 2
}

internal readonly record struct ChargeEtaEstimate(
    ChargeEtaState State,
    int RemainingMinutes,
    ChargePhase Phase,
    bool IsCalibrated,
    double RateScale,
    int BatteryPercent)
{
    public static readonly ChargeEtaEstimate None = new(ChargeEtaState.NotCharging, -1, ChargePhase.None, false, 1.0, -1);

    public bool IsCharging => State == ChargeEtaState.Estimating;
    public bool IsCharged => State == ChargeEtaState.Charged;
    public bool HasEta => State == ChargeEtaState.Estimating && RemainingMinutes > 0;
}

// Physics-based DualSense / DualSense Edge charge time estimator.
// Combines segmented Li-ion CC/CV prior curves (0-80% constant current, 80-100% tapered constant voltage)
// with real-time per-session EMA calibration whenever the coarse 10% HID battery step advances.
internal sealed class ChargeEtaEstimator
{
    // Standard DualSense (1560 mAh, typical USB full charge ~139 min in 120-160 min range)
    // CC (0-80%): 1.15 min/%, CV1 (80-90%): 2.07 min/% (1.8x), CV2 (90-100%): 2.65 min/% (2.3x) -> avg CV 2.05x CC.
    public const double Ds5CcMinPerPct = 1.15;
    public const double Ds5Cv1MinPerPct = 2.07;
    public const double Ds5Cv2MinPerPct = 2.65;

    // DualSense Edge (1050 mAh, typical USB full charge ~103 min in 90-120 min range)
    // CC (0-80%): 0.85 min/%, CV1 (80-90%): 1.53 min/% (1.8x), CV2 (90-100%): 1.95 min/% (2.3x) -> avg CV 2.05x CC.
    public const double EdgeCcMinPerPct = 0.85;
    public const double EdgeCv1MinPerPct = 1.53;
    public const double EdgeCv2MinPerPct = 1.95;

    public const double MinRateScale = 0.35;
    public const double MaxRateScale = 3.50;
    public const long InitialBoundaryIgnoreMs = 60_000;
    public const long StepDebounceMs = 3_000;
    public const long DownStepDebounceMs = 6_000;
    public const long ReconnectGraceMs = 8_000;
    public const long SleepGapMs = 120_000;
    public const long MaxStepDurationMs = 90 * 60_000L;
    public const double FirstStepEmaAlpha = 0.45;
    public const double SteadyStepEmaAlpha = 0.55;

    long sessionDeviceGen = -1;
    bool sessionIsEdge;
    bool sessionActive;
    long sessionStartMs = -1;
    long lastSampleMs = -1;
    long stepAnchorMs = -1;
    int stepAnchorBattery = -1;
    int confirmedBattery = -1;
    int pendingStepBattery = -1;
    long pendingStepSinceMs = -1;
    long unpluggedAtMs = -1;
    double rateScale = 1.0;
    int calibratedSteps;

    public bool IsCalibrated => calibratedSteps > 0;
    public double RateScale => rateScale;

    public static bool IsEdgeModel(string? model) =>
        !string.IsNullOrEmpty(model) && model.Contains("Edge", StringComparison.OrdinalIgnoreCase);

    public static double PriorMinutesBetween(bool isEdge, double fromPct, double toPct)
    {
        double a = Math.Clamp(fromPct, 0.0, 100.0);
        double b = Math.Clamp(toPct, 0.0, 100.0);
        if (b <= a) return 0.0;

        double cc = isEdge ? EdgeCcMinPerPct : Ds5CcMinPerPct;
        double cv1 = isEdge ? EdgeCv1MinPerPct : Ds5Cv1MinPerPct;
        double cv2 = isEdge ? EdgeCv2MinPerPct : Ds5Cv2MinPerPct;

        double segCc = Math.Max(0.0, Math.Min(b, 80.0) - Math.Min(a, 80.0));
        double segCv1 = Math.Max(0.0, Math.Min(b, 90.0) - Math.Clamp(a, 80.0, 90.0));
        double segCv2 = Math.Max(0.0, b - Math.Max(a, 90.0));
        return segCc * cc + segCv1 * cv1 + segCv2 * cv2;
    }

    public static double PriorRemainingMinutes(bool isEdge, double currentPct) =>
        PriorMinutesBetween(isEdge, currentPct, 100.0);

    public static ChargePhase PhaseFor(int batteryPercent, bool charged) =>
        charged || batteryPercent >= 100 ? ChargePhase.Full
        : batteryPercent >= 80 ? ChargePhase.ConstantVoltage
        : ChargePhase.ConstantCurrent;

    // Pure stateless prior snapshot for synthetic Status instances (e.g. smoke tests) that did not flow through Engine.
    public static ChargeEtaEstimate FromSnapshot(
        string? model,
        bool connected,
        int batteryPercent,
        bool charging,
        bool batteryFull)
    {
        if (!connected || batteryPercent < 0)
            return ChargeEtaEstimate.None;
        int bat = Math.Clamp(batteryPercent, 0, 100);
        if (batteryFull || (charging && bat >= 100))
            return new ChargeEtaEstimate(ChargeEtaState.Charged, 0, ChargePhase.Full, IsCalibrated: false, RateScale: 1.0, BatteryPercent: 100);
        if (!charging)
            return ChargeEtaEstimate.None;

        bool isEdge = IsEdgeModel(model);
        int mins = Math.Max(1, (int)Math.Round(PriorRemainingMinutes(isEdge, bat)));
        return new ChargeEtaEstimate(
            ChargeEtaState.Estimating,
            mins,
            PhaseFor(bat, charged: false),
            IsCalibrated: false,
            RateScale: 1.0,
            BatteryPercent: bat);
    }

    public void Reset()
    {
        sessionActive = false;
        sessionStartMs = -1;
        lastSampleMs = -1;
        stepAnchorMs = -1;
        stepAnchorBattery = -1;
        confirmedBattery = -1;
        pendingStepBattery = -1;
        pendingStepSinceMs = -1;
        unpluggedAtMs = -1;
        rateScale = 1.0;
        calibratedSteps = 0;
    }

    void ResetForDevice(long deviceGeneration, bool isEdge)
    {
        Reset();
        sessionDeviceGen = deviceGeneration;
        sessionIsEdge = isEdge;
    }

    public ChargeEtaEstimate Observe(
        long deviceGeneration,
        string? model,
        bool connected,
        bool fullReport,
        int batteryPercent,
        bool charging,
        bool batteryFull,
        long nowMs) =>
        Observe(deviceGeneration, IsEdgeModel(model), connected, fullReport, batteryPercent, charging, batteryFull, nowMs);

    public ChargeEtaEstimate Observe(
        long deviceGeneration,
        bool isEdge,
        bool connected,
        bool fullReport,
        int batteryPercent,
        bool charging,
        bool batteryFull,
        long nowMs)
    {
        if (deviceGeneration != sessionDeviceGen || isEdge != sessionIsEdge)
            ResetForDevice(deviceGeneration, isEdge);

        // Abnormal backward monotonic clock jump: reset cleanly to avoid negative elapsed durations.
        if (lastSampleMs >= 0 && nowMs < lastSampleMs)
            ResetForDevice(deviceGeneration, isEdge);

        if (!connected)
        {
            if (sessionActive && unpluggedAtMs < 0)
                unpluggedAtMs = nowMs;
            else if (sessionActive && unpluggedAtMs >= 0 && nowMs - unpluggedAtMs >= ReconnectGraceMs)
                ResetForDevice(deviceGeneration, isEdge);
            lastSampleMs = nowMs;
            return ChargeEtaEstimate.None;
        }

        if (!fullReport || batteryPercent < 0)
        {
            ResetForDevice(deviceGeneration, isEdge);
            lastSampleMs = nowMs;
            return ChargeEtaEstimate.None;
        }

        int bat = Math.Clamp(batteryPercent, 0, 100);
        bool sleepGap = lastSampleMs >= 0 && nowMs - lastSampleMs > SleepGapMs;
        lastSampleMs = nowMs;

        // Status 0x2 (Full) or battery reaching 100% while charging immediately enters Charged state.
        if (batteryFull || (charging && bat >= 100))
        {
            unpluggedAtMs = -1;
            pendingStepBattery = -1;
            pendingStepSinceMs = -1;
            if (sessionActive)
            {
                confirmedBattery = 100;
                stepAnchorBattery = 100;
                stepAnchorMs = nowMs;
            }
            return new ChargeEtaEstimate(ChargeEtaState.Charged, 0, ChargePhase.Full, IsCalibrated, rateScale, 100);
        }

        // Discharging / unplugged: immediately stop displaying charging ETA while keeping brief loose-cable grace.
        if (!charging)
        {
            if (sessionActive)
            {
                if (unpluggedAtMs < 0)
                    unpluggedAtMs = nowMs;
                else if (nowMs - unpluggedAtMs >= ReconnectGraceMs)
                    ResetForDevice(deviceGeneration, isEdge);
            }
            return ChargeEtaEstimate.None;
        }

        // Active charging (< 100%): handle resume after brief loose-cable wiggle or start a new session.
        if (sessionActive && unpluggedAtMs >= 0)
        {
            long pauseMs = nowMs - unpluggedAtMs;
            if (pauseMs < ReconnectGraceMs && bat >= stepAnchorBattery && bat - stepAnchorBattery <= 10)
            {
                sessionStartMs += pauseMs;
                stepAnchorMs += pauseMs;
                unpluggedAtMs = -1;
                pendingStepBattery = -1;
                pendingStepSinceMs = -1;
            }
            else
            {
                ResetForDevice(deviceGeneration, isEdge);
                lastSampleMs = nowMs;
            }
        }

        if (!sessionActive)
        {
            sessionActive = true;
            sessionStartMs = nowMs;
            stepAnchorMs = nowMs;
            stepAnchorBattery = bat;
            confirmedBattery = bat;
            pendingStepBattery = -1;
            pendingStepSinceMs = -1;
            unpluggedAtMs = -1;
            rateScale = 1.0;
            calibratedSteps = 0;
        }
        else if (sleepGap)
        {
            // System slept/hibernated between polls: never attribute sleep time to active step Δt.
            confirmedBattery = bat;
            stepAnchorBattery = bat;
            stepAnchorMs = nowMs;
            pendingStepBattery = -1;
            pendingStepSinceMs = -1;
        }
        else if (bat == confirmedBattery)
        {
            pendingStepBattery = -1;
            pendingStepSinceMs = -1;
        }
        else if (bat > confirmedBattery)
        {
            if (pendingStepBattery != bat)
            {
                pendingStepBattery = bat;
                pendingStepSinceMs = nowMs;
            }
            if (nowMs - pendingStepSinceMs >= StepDebounceMs)
            {
                long confirmMs = pendingStepSinceMs;
                long stepDtMs = confirmMs - stepAnchorMs;
                long sinceStartMs = confirmMs - sessionStartMs;

                // Ignore the initial 1-minute boundary window so a partial first bucket never skews calibration.
                if (sinceStartMs >= InitialBoundaryIgnoreMs && stepDtMs >= InitialBoundaryIgnoreMs)
                {
                    double expectedMin = PriorMinutesBetween(isEdge, stepAnchorBattery, bat);
                    if (expectedMin > 0.1)
                    {
                        double clampedDtMin = Math.Min(stepDtMs, MaxStepDurationMs) / 60_000.0;
                        double observedScale = Math.Clamp(clampedDtMin / expectedMin, MinRateScale, MaxRateScale);
                        double alpha = calibratedSteps == 0 ? FirstStepEmaAlpha : SteadyStepEmaAlpha;
                        rateScale = Math.Clamp(rateScale + alpha * (observedScale - rateScale), MinRateScale, MaxRateScale);
                        calibratedSteps++;
                    }
                }

                confirmedBattery = bat;
                stepAnchorBattery = bat;
                stepAnchorMs = confirmMs;
                pendingStepBattery = -1;
                pendingStepSinceMs = -1;
            }
        }
        else
        {
            // Battery sagged downward while still charging (e.g. heavy load on weak USB port): debounce longer & re-anchor cleanly.
            if (pendingStepBattery != bat)
            {
                pendingStepBattery = bat;
                pendingStepSinceMs = nowMs;
            }
            if (nowMs - pendingStepSinceMs >= DownStepDebounceMs)
            {
                confirmedBattery = bat;
                stepAnchorBattery = bat;
                stepAnchorMs = pendingStepSinceMs;
                pendingStepBattery = -1;
                pendingStepSinceMs = -1;
            }
        }

        double baseRemMin = PriorRemainingMinutes(isEdge, confirmedBattery) * rateScale;
        double elapsedInBucketMin = Math.Max(0.0, (nowMs - stepAnchorMs) / 60_000.0);
        int nextBucket = Math.Min(100, confirmedBattery + 10);
        double floorRemMin = nextBucket < 100
            ? PriorRemainingMinutes(isEdge, nextBucket) * rateScale + 1.0
            : 1.0;
        double smoothedRemMin = Math.Max(floorRemMin, baseRemMin - elapsedInBucketMin);
        int remainingMinutes = Math.Max(1, (int)Math.Round(smoothedRemMin));

        return new ChargeEtaEstimate(
            ChargeEtaState.Estimating,
            remainingMinutes,
            PhaseFor(confirmedBattery, charged: false),
            IsCalibrated,
            rateScale,
            confirmedBattery);
    }
}

internal static class ChargeEtaFormatter
{
    public static string FormatShortDuration(int minutes)
    {
        int m = Math.Max(1, minutes);
        if (m < 60) return $"~{m}m";
        int h = m / 60;
        int rem = m % 60;
        return rem == 0 ? $"~{h}h" : $"~{h}h{rem}m";
    }

    public static string FormatDurationVerbose(int minutes)
    {
        int m = Math.Max(1, minutes);
        if (m < 60)
            return L.F("约 {0} 分钟", "~{0}m", m);
        int h = m / 60;
        int rem = m % 60;
        if (rem == 0)
            return L.F("约 {0} 小时", "~{0}h", h);
        return L.F("约 {0} 小时 {1} 分钟", "~{0}h {1}m", h, rem);
    }

    public static string FormatTrayPhrase(ChargeEtaEstimate eta, bool compact = false)
    {
        if (eta.IsCharged) return L.T("已充满", "Charged");
        if (!eta.HasEta) return "";
        if (compact)
            return L.F("{0} 充满", "{0} left", FormatShortDuration(eta.RemainingMinutes));
        return L.F("{0}充满", "{0} to full", FormatDurationVerbose(eta.RemainingMinutes));
    }

    public static string FormatOrbSubLabel(ChargeEtaEstimate eta)
    {
        if (eta.IsCharged) return L.T("已充满", "Charged");
        if (!eta.HasEta) return "";
        return FormatShortDuration(eta.RemainingMinutes);
    }

    public static string FormatPhase(ChargePhase phase) => phase switch
    {
        ChargePhase.ConstantCurrent => L.T("恒流快充", "CC fast charge"),
        ChargePhase.ConstantVoltage => L.T("恒压涓流", "CV trickle"),
        ChargePhase.Full => L.T("已充满", "Charged"),
        _ => ""
    };

    public static string FormatCalibrationTag(bool isCalibrated) =>
        isCalibrated ? L.T("实测校准", "calibrated") : L.T("先验估算", "prior est.");

    public static string FormatInputTooltipDetail(ChargeEtaEstimate eta)
    {
        if (eta.IsCharged)
            return L.T("充电已完成 · 100%", "Fully charged · 100%");
        if (!eta.HasEta)
            return "";
        return L.F(
            "预计充满：{0}（{1} · {2}）",
            "Est. full: {0} ({1} · {2})",
            FormatDurationVerbose(eta.RemainingMinutes),
            FormatPhase(eta.Phase),
            FormatCalibrationTag(eta.IsCalibrated));
    }

    public static string FormatTelemetrySummary(int batteryPercent, ChargeEtaEstimate eta)
    {
        if (eta.IsCharged)
            return L.T("电池 · 100% · 已充满", "Battery · 100% · Charged");
        if (batteryPercent < 0)
            return L.T("电池 · 需完整报告", "Battery · Full report required");
        if (eta.HasEta)
            return L.F("电池 · 约 {0}% · 充电中（{1}）", "Battery · ~{0}% · Charging ({1})", batteryPercent, FormatPhase(eta.Phase));
        return L.F("电池 · 约 {0}% · 放电中", "Battery · ~{0}% · Discharging", batteryPercent);
    }

    public static string FormatTelemetryEta(ChargeEtaEstimate eta)
    {
        if (eta.IsCharged)
            return L.T("充电完成", "Charge complete");
        if (!eta.HasEta)
            return L.T("未在充电", "Not charging");
        return L.F("{0}（{1}）", "{0} ({1})", FormatTrayPhrase(eta), FormatCalibrationTag(eta.IsCalibrated));
    }
}

using System;

namespace DualFusion;

// Stabilizes DualSense / DualSense Edge coarse 10%-bucket battery reports (body[52]).
// Eliminates single-step boundary oscillation (e.g. 65% <-> 75% under Bluetooth charging or load)
// so every consumer (tray tooltip, main flyout orb, radial overlay, low-battery alerts) reads one
// consistent value from a single source of truth.
internal sealed class BatteryStabilizer
{
    public const long LevelDebounceMs = 4000;
    public const long ChargingDebounceMs = 1500;
    public const long MaxClockGapMs = 30_000;

    long deviceGen = -1;
    long lastSampleMs = -1;
    int stableBattery = -1;
    bool stableCharging;
    int pendingBattery = -1;
    long pendingBatterySinceMs = -1;
    bool? pendingCharging;
    long pendingChargingSinceMs = -1;

    public int Battery => stableBattery;
    public bool Charging => stableCharging;
    public bool HasReading => stableBattery >= 0;

    public void Reset()
    {
        deviceGen = -1;
        lastSampleMs = -1;
        stableBattery = -1;
        stableCharging = false;
        pendingBattery = -1;
        pendingBatterySinceMs = -1;
        pendingCharging = null;
        pendingChargingSinceMs = -1;
    }

    public (int Battery, bool Charging) Observe(
        long deviceGeneration,
        bool fullReport,
        int rawBattery,
        bool rawCharging,
        long nowMs)
    {
        if (deviceGeneration != deviceGen)
        {
            Reset();
            deviceGen = deviceGeneration;
        }

        if (!fullReport || rawBattery < 0)
        {
            Reset();
            deviceGen = deviceGeneration;
            return (-1, false);
        }

        int bat = Math.Clamp(rawBattery, 0, 100);
        bool chg = rawCharging;

        bool clockJump = lastSampleMs >= 0 && (nowMs < lastSampleMs || nowMs - lastSampleMs > MaxClockGapMs);
        lastSampleMs = nowMs;

        if (stableBattery < 0 || clockJump)
        {
            stableBattery = bat;
            stableCharging = chg;
            pendingBattery = -1;
            pendingBatterySinceMs = -1;
            pendingCharging = null;
            pendingChargingSinceMs = -1;
            return (stableBattery, stableCharging);
        }

        if (bat == stableBattery)
        {
            pendingBattery = -1;
            pendingBatterySinceMs = -1;
        }
        else if (bat == 100 || Math.Abs(bat - stableBattery) >= 20)
        {
            // Commit full-charge completion or large genuine jumps immediately.
            stableBattery = bat;
            pendingBattery = -1;
            pendingBatterySinceMs = -1;
        }
        else
        {
            // Adjacent 10% bucket step (e.g. 65% <-> 75%): require sustained stability before switching.
            if (pendingBattery != bat)
            {
                pendingBattery = bat;
                pendingBatterySinceMs = nowMs;
            }
            else if (nowMs - pendingBatterySinceMs >= LevelDebounceMs)
            {
                stableBattery = bat;
                pendingBattery = -1;
                pendingBatterySinceMs = -1;
            }
        }

        if (chg == stableCharging)
        {
            pendingCharging = null;
            pendingChargingSinceMs = -1;
        }
        else if (bat == 100 && !chg)
        {
            // Transition into DualSense Full state (status == 0x2) clears charging immediately.
            stableCharging = false;
            pendingCharging = null;
            pendingChargingSinceMs = -1;
        }
        else
        {
            if (pendingCharging != chg)
            {
                pendingCharging = chg;
                pendingChargingSinceMs = nowMs;
            }
            else if (nowMs - pendingChargingSinceMs >= ChargingDebounceMs)
            {
                stableCharging = chg;
                pendingCharging = null;
                pendingChargingSinceMs = -1;
            }
        }

        return (stableBattery, stableCharging);
    }
}

// Drives DualSense / DualSense Edge's 5 white player indicator LEDs (5-bit mask 0x00..0x1F below touchpad)
// from BatteryStabilizer's debounced readings:
// - Discharging or Full: steady 1..5 LEDs left-to-right (0x01, 0x03, 0x07, 0x0F, 0x1F).
// - Charging (!BatteryFull): solid lower bars + smooth ~0.55 Hz breathing pulse on the active top LED
//   (using DualSense's native PWM fade when bit 5 is 0), locking all 5 solid on BatteryFull.
// - Disabled: cleanly releases/restores hardware (to last game player LED if active, else 0x00) once.
internal struct PlayerLedBatteryController
{
    public const long ChargingPulseIntervalMs = 900;
    public const long MinRetryIntervalMs = 1000;
    public const long PostReleaseDelayMs = 40;

    bool hasDeviceGen;
    long deviceGen;
    bool hasSentMask;
    byte lastSentMask;
    bool ownsHardware;
    bool wasChargingAnim;
    long chargingPhaseStartMs;
    bool chargingInitialHigh;
    long nextAllowedSendMs;

    public readonly bool OwnsHardware => ownsHardware;
    public readonly int LastSentMask => hasSentMask ? lastSentMask : -1;
    public readonly bool IsInCooldown(long nowMs) =>
        nextAllowedSendMs > 0 && nowMs < nextAllowedSendMs && nextAllowedSendMs - nowMs <= 60_000;

    // Splits DualSense's 10%-bucket battery percentages (5,15 | 25,35 | 45,55 | 65,75 | 85,95,100) evenly into 1..5 bars.
    public static int LevelForBattery(int batteryPct) =>
        batteryPct < 0 ? 0 : Math.Clamp((Math.Clamp(batteryPct, 0, 100) + 19) / 20, 1, 5);

    public static byte MaskForLevel(int level) =>
        level <= 0 ? (byte)0x00 : (byte)((1 << Math.Clamp(level, 1, 5)) - 1);

    public static int ComputeMask(int batteryPct, bool charging, bool batteryFull, bool chargingPulseHigh)
    {
        int level = LevelForBattery(batteryPct);
        if (level <= 0) return -1;
        if (charging && !batteryFull)
            return chargingPulseHigh ? MaskForLevel(level) : MaskForLevel(level - 1);
        return MaskForLevel(level);
    }

    public int Evaluate(
        bool enabled,
        long deviceGeneration,
        int stableBattery,
        bool stableCharging,
        bool batteryFull,
        long nowMs,
        int restoreMaskOnDisable = 0)
    {
        if (!hasDeviceGen || deviceGeneration != deviceGen)
        {
            Reset();
            hasDeviceGen = true;
            deviceGen = deviceGeneration;
        }

        if (nextAllowedSendMs > 0)
        {
            if (nowMs < nextAllowedSendMs && nextAllowedSendMs - nowMs <= 60_000)
                return -1;
            nextAllowedSendMs = 0;
        }

        if (!enabled)
        {
            wasChargingAnim = false;
            if (!ownsHardware) return -1;
            return restoreMaskOnDisable >= 0 ? (restoreMaskOnDisable & 0x1F) : 0;
        }

        if (stableBattery < 0)
            return -1;

        bool chargingAnim = stableCharging && !batteryFull;
        int target;
        if (chargingAnim)
        {
            if (!wasChargingAnim || nowMs < chargingPhaseStartMs || nowMs - chargingPhaseStartMs > 86_400_000L)
            {
                wasChargingAnim = true;
                chargingPhaseStartMs = nowMs;
                int level = LevelForBattery(stableBattery);
                // If already displaying steady full bars for this level, start on the low half-cycle for immediate feedback.
                chargingInitialHigh = !(hasSentMask && lastSentMask == MaskForLevel(level));
            }
            long step = (nowMs - chargingPhaseStartMs) / ChargingPulseIntervalMs;
            bool pulseHigh = chargingInitialHigh ^ ((step & 1) == 1);
            target = ComputeMask(stableBattery, charging: true, batteryFull: false, chargingPulseHigh: pulseHigh);
        }
        else
        {
            wasChargingAnim = false;
            target = ComputeMask(stableBattery, charging: false, batteryFull: batteryFull, chargingPulseHigh: true);
        }

        if (target < 0) return -1;
        if (!ownsHardware || !hasSentMask || lastSentMask != target)
            return target;
        return -1;
    }

    public void MarkWritten(int mask, bool whileEnabled)
    {
        if (mask < 0) return;
        byte m = (byte)(mask & 0x1F);
        if (whileEnabled)
        {
            hasSentMask = true;
            lastSentMask = m;
            ownsHardware = true;
        }
        else
        {
            hasSentMask = false;
            lastSentMask = 0;
            ownsHardware = false;
        }
        nextAllowedSendMs = 0;
    }

    public void MarkWriteFailed(long nowMs)
    {
        nextAllowedSendMs = nowMs + MinRetryIntervalMs;
    }

    // Called after sending RELEASE_LEDS (valid_flag1 bit 3 = 0x08) so firmware never leaves player LEDs cleared;
    // waits briefly so synchronous/paced RELEASE_LEDS completes in its own packet before re-applying player LEDs.
    public void InvalidateAfterLedReset(long nowMs)
    {
        hasSentMask = false;
        nextAllowedSendMs = nowMs + PostReleaseDelayMs;
    }

    // Called if BluetoothPacer exhausts its retry budget while delivering a player-LED update so Engine
    // re-asserts the latest battery mask (or disable restore) cleanly after backoff.
    public void InvalidateOnDeliveryDrop(long nowMs, bool enabled, bool rearmDisableRestore = false)
    {
        hasSentMask = false;
        if (!enabled && rearmDisableRestore)
            ownsHardware = true;
        nextAllowedSendMs = nowMs + MinRetryIntervalMs;
    }

    public void Reset()
    {
        hasDeviceGen = false;
        deviceGen = 0;
        hasSentMask = false;
        lastSentMask = 0;
        ownsHardware = false;
        wasChargingAnim = false;
        chargingPhaseStartMs = 0;
        chargingInitialHigh = false;
        nextAllowedSendMs = 0;
    }
}

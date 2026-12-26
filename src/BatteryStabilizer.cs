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

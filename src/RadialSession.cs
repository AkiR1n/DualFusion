using System;
using System.Collections.Generic;
using System.Threading;

namespace DualFusion;

// Holds PS presses for up to 90 ms when the active radial chord uses PS so PS+Options / PS+Create
// never leak PS to Steam, Xbox Game Bar, or the game before the partner button arrives.
// Also suppresses consumed chord / closing buttons through full physical release.
sealed class PsChordGuard
{
    public const int ReserveWindowMs = 90;
    const int ReplayPulseMs = 20;

    long psHeldSince = -1;
    bool psReserved;
    long replayUntil = -1;
    int suppressedMask;

    public void Reset()
    {
        psHeldSince = -1;
        psReserved = false;
        replayUntil = -1;
        suppressedMask = 0;
    }

    // Call immediately when a chord fires or when closing the wheel so any still-held buttons
    // are not leaked to the game upon release.
    public void SuppressUntilRelease(int bits)
    {
        psReserved = false;
        psHeldSince = -1;
        replayUntil = -1;
        if ((bits & (1 << 17)) != 0)
            bits |= (1 << 23) | (1 << 24);
        suppressedMask |= bits;
    }

    public Frame Filter(Frame f, RadialTrigger trigger, long nowMs, out bool psSuppressed, out bool touchSuppressed)
    {
        int bits = f.Bits;
        suppressedMask &= bits;
        if ((suppressedMask & (1 << 17)) != 0)
            suppressedMask |= (bits & ((1 << 23) | (1 << 24)));

        int blocked = suppressedMask;
        bool usesPs = RadialTriggers.UsesPs(trigger);

        if (!usesPs)
        {
            psReserved = false;
            psHeldSince = -1;
            replayUntil = -1;
        }
        else
        {
            bool psDown = (bits & (1 << 16)) != 0 && (blocked & (1 << 16)) == 0;
            if (psDown)
            {
                replayUntil = -1;
                if (psHeldSince < 0)
                {
                    psHeldSince = nowMs;
                    psReserved = true;
                }
                else if (psReserved && nowMs - psHeldSince >= ReserveWindowMs)
                {
                    psReserved = false;
                }
                if (psReserved) blocked |= 1 << 16;
            }
            else
            {
                if (psReserved)
                {
                    // PS was tapped and released alone inside the 90 ms window: emit one clean tap.
                    psReserved = false;
                    replayUntil = nowMs + ReplayPulseMs;
                }
                psHeldSince = -1;
                if (replayUntil > nowMs)
                {
                    bits |= 1 << 16;
                }
                else
                {
                    replayUntil = -1;
                }
            }
        }

        psSuppressed = (blocked & (1 << 16)) != 0;
        touchSuppressed = (blocked & (1 << 17)) != 0;
        int filteredBits = bits & ~blocked;
        return filteredBits == f.Bits ? f : f with { Bits = filteredBits };
    }
}

// Single-tap physical DualSense Mute button (bit 18) detector.
// Fires immediately on press unless RadialTrigger.MuteHold is active, in which case it fires
// on short release (<360 ms) so holding >=420 ms cleanly opens the radial overlay without toggling mic.
sealed class MuteTapDetector
{
    const int MuteBit = 1 << 18;
    public const int ShortTapMaxMs = 360;

    bool primed;
    bool prevDown;
    bool holdConsumed;
    long downAtMs = -1;

    public bool IsHolding => prevDown;

    public void Reset()
    {
        primed = false;
        prevDown = false;
        holdConsumed = false;
        downAtMs = -1;
    }

    public bool Update(Frame f, RadialTrigger radialMode, bool enabled, long nowMs)
    {
        bool down = (f.Bits & MuteBit) != 0;
        if (!enabled)
        {
            primed = true;
            prevDown = down;
            holdConsumed = true;
            downAtMs = -1;
            return false;
        }
        if (!primed)
        {
            primed = true;
            prevDown = down;
            holdConsumed = down;
            return false;
        }

        if (radialMode != RadialTrigger.MuteHold)
        {
            bool fired = down && !prevDown;
            prevDown = down;
            downAtMs = -1;
            holdConsumed = false;
            return fired;
        }

        if (down && !prevDown)
        {
            prevDown = true;
            downAtMs = nowMs;
            holdConsumed = false;
            return false;
        }
        if (down)
        {
            if (downAtMs >= 0 && nowMs - downAtMs >= ShortTapMaxMs)
                holdConsumed = true;
            return false;
        }
        if (prevDown)
        {
            prevDown = false;
            bool tap = !holdConsumed && downAtMs >= 0 && nowMs >= downAtMs && nowMs - downAtMs < ShortTapMaxMs;
            downAtMs = -1;
            holdConsumed = false;
            return tap;
        }
        return false;
    }
}

enum RadialActionKind
{
    Confirm,
    Cancel,
    TogglePause,
    ToggleHidHide,
    SaveGameProfile,
    OpenMapping,
    SetIntensity
}

readonly record struct RadialAction(long Epoch, RadialActionKind Kind, OutputMode Mode = OutputMode.Direct, int Intensity = 0);

readonly record struct RadialVisualSnapshot(
    long Epoch,
    OutputMode PreviewMode,
    bool StickArmed,
    int Intensity,
    long LastActivityMs);

// Pure report-rate state reducer for RadialOverlay gamepad navigation.
// Runs at 250-1000 Hz on the engine thread without flooding DispatcherQueue:
// - Right Stick: 60 ms neutral gate -> tilt selects output mode -> release confirms
// - Left Stick Y: adjusts volume / rumble intensity
// - Face buttons: △ Pause, □ HidHide, × Save game profile, ○ Exit
// - R1: Open button remapping (in mapped modes)
sealed class RadialReducer
{
    static readonly double[] FourModeAngles = [-90, 0, 90, 180];
    static readonly double[] FiveModeAngles = [-90, -18, 54, 126, 198];
    public const int ModeNeutralGateMs = 60;
    public const int LeftNeutralGateMs = ModeNeutralGateMs;
    const int IntensityStickRepeatMs = 50;
    const int MaxQueuedActions = 32;

    readonly object gate = new();
    readonly Queue<RadialAction> actions = new();

    long epoch;
    bool active;
    OutputMode[] modes = [];
    OutputMode previewMode = OutputMode.Direct;
    int intensity = 80;
    bool intensityEditable = true;

    int openingBlocked;
    int prevBits;
    bool primed;

    // Right stick -> output mode selection
    bool stickArmed;
    long neutralSinceMs = -1;
    bool stickTilted;

    // Left stick Y -> volume / rumble intensity
    bool intensityArmed;
    long lastIntensityTickMs;
    long lastActivityMs;

    int wakePending;

    public long Epoch { get { lock (gate) return epoch; } }
    public bool Active { get { lock (gate) return active; } }
    public int HeldBits { get { lock (gate) return prevBits | openingBlocked; } }

    public void Begin(
        long nextEpoch,
        OutputMode[] availableModes,
        OutputMode currentMode,
        int initialIntensity,
        bool allowIntensity,
        int openingBits,
        long nowMs)
    {
        lock (gate)
        {
            epoch = nextEpoch;
            active = true;
            modes = availableModes.Length > 0 ? availableModes : [OutputMode.XInput, OutputMode.Direct, OutputMode.DS5, OutputMode.Keyboard, OutputMode.DS4];
            previewMode = currentMode;
            intensity = Math.Clamp(initialIntensity, 0, 100);
            intensityEditable = allowIntensity;
            openingBlocked = openingBits;
            prevBits = 0;
            primed = false;
            stickArmed = false;
            neutralSinceMs = -1;
            stickTilted = false;
            intensityArmed = false;
            lastIntensityTickMs = 0;
            lastActivityMs = nowMs;
            actions.Clear();
            Interlocked.Exchange(ref wakePending, 0);
        }
    }

    public void SyncIntensity(int nextIntensity, bool allowIntensity)
    {
        lock (gate)
        {
            intensity = Math.Clamp(nextIntensity, 0, 100);
            intensityEditable = allowIntensity;
        }
    }

    // Keeps UI-driven pointer/keyboard preview in sync with the bound reducer so Drain()
    // never snaps mouse hover back to the original mode at 60Hz while the right stick is at rest.
    public void SyncPreview(long expectedEpoch, OutputMode nextPreview)
    {
        lock (gate)
        {
            if (epoch != expectedEpoch || stickTilted) return;
            previewMode = nextPreview;
        }
    }

    public void Stop(long expectedEpoch = 0)
    {
        lock (gate)
        {
            if (expectedEpoch != 0 && epoch != expectedEpoch) return;
            active = false;
            actions.Clear();
            Interlocked.Exchange(ref wakePending, 0);
        }
    }

    // Returns true if the UI needs a wake notification (coalesced to at most one in-flight wake).
    public bool Feed(Frame frame, long nowMs, out bool shouldWake)
    {
        bool changed = false;
        lock (gate)
        {
            if (!active) { shouldWake = false; return false; }

            if (!primed)
            {
                openingBlocked |= frame.Bits;
                prevBits = 0;
                primed = true;
            }

            openingBlocked &= frame.Bits;
            int effectiveBits = frame.Bits & ~openingBlocked;
            int newlyPressed = effectiveBits & ~prevBits;
            prevBits = effectiveBits;

            // Cancel (○ / B) always beats every other input on the same frame.
            if ((newlyPressed & (1 << 2)) != 0)
            {
                EnqueueLocked(new RadialAction(epoch, RadialActionKind.Cancel));
                lastActivityMs = nowMs;
                active = false;
                shouldWake = Interlocked.Exchange(ref wakePending, 1) == 0;
                return true;
            }

            // Right stick: require 60 ms continuous neutral (<= 0.25) before arming tilt -> release confirm.
            double rdx = (frame.RX - 127.5) / 127.5;
            double rdy = (frame.RY - 127.5) / 127.5;
            double rMag = Math.Sqrt(rdx * rdx + rdy * rdy);
            if (!stickArmed)
            {
                if (rMag <= 0.25)
                {
                    if (neutralSinceMs < 0 || nowMs < neutralSinceMs) neutralSinceMs = nowMs;
                    else if (nowMs - neutralSinceMs >= ModeNeutralGateMs)
                    {
                        stickArmed = true;
                        changed = true;
                    }
                }
                else
                {
                    neutralSinceMs = -1;
                }
            }
            else
            {
                if (rMag >= 0.50)
                {
                    stickTilted = true;
                    double angleDeg = Math.Atan2(rdy, rdx) * 180.0 / Math.PI;
                    var picked = NearestModeLocked(angleDeg);
                    if (picked != previewMode)
                    {
                        previewMode = picked;
                        changed = true;
                    }
                    lastActivityMs = nowMs;
                }
                else if (stickTilted && rMag <= 0.25)
                {
                    stickTilted = false;
                    EnqueueLocked(new RadialAction(epoch, RadialActionKind.Confirm, previewMode));
                    lastActivityMs = nowMs;
                    active = false;
                    shouldWake = Interlocked.Exchange(ref wakePending, 1) == 0;
                    return true;
                }
            }

            // Left stick Y: independent center gate before rate-limited volume / rumble intensity adjustment.
            if (intensityEditable)
            {
                double ly = (frame.LY - 127.5) / 127.5;
                if (!intensityArmed)
                {
                    if (Math.Abs(ly) <= 0.25) intensityArmed = true;
                }
                else if (Math.Abs(ly) > 0.35)
                {
                    if (nowMs - lastIntensityTickMs >= IntensityStickRepeatMs || nowMs < lastIntensityTickMs)
                    {
                        lastIntensityTickMs = nowMs;
                        int step = Math.Abs(ly) > 0.78 ? 4 : 2;
                        int next = Math.Clamp(intensity + (ly < 0 ? step : -step), 0, 100);
                        if (next != intensity)
                        {
                            intensity = next;
                            EnqueueLocked(new RadialAction(epoch, RadialActionKind.SetIntensity, Intensity: next));
                            lastActivityMs = nowMs;
                            changed = true;
                        }
                    }
                }
            }

            // Face buttons map directly to right-side actions (usable immediately even before right stick neutralizes).
            if ((newlyPressed & (1 << 3)) != 0) // △ (Y) -> Pause / Resume
            {
                EnqueueLocked(new RadialAction(epoch, RadialActionKind.TogglePause));
                lastActivityMs = nowMs;
                changed = true;
            }
            if ((newlyPressed & (1 << 0)) != 0) // □ (X) -> HidHide Global Takeover
            {
                EnqueueLocked(new RadialAction(epoch, RadialActionKind.ToggleHidHide));
                lastActivityMs = nowMs;
                changed = true;
            }
            if ((newlyPressed & (1 << 1)) != 0) // × (A) -> Save current config for foreground game
            {
                EnqueueLocked(new RadialAction(epoch, RadialActionKind.SaveGameProfile, previewMode));
                lastActivityMs = nowMs;
                changed = true;
            }
            if ((newlyPressed & (1 << 11)) != 0) // R1 (RB) -> Open Button Mapping (mapped modes only)
            {
                EnqueueLocked(new RadialAction(epoch, RadialActionKind.OpenMapping, previewMode));
                lastActivityMs = nowMs;
                changed = true;
            }
            if ((newlyPressed & ((1 << 13) | (1 << 9))) != 0) // R3 or Options -> confirm D-pad preview
            {
                EnqueueLocked(new RadialAction(epoch, RadialActionKind.Confirm, previewMode));
                lastActivityMs = nowMs;
                active = false;
                shouldWake = Interlocked.Exchange(ref wakePending, 1) == 0;
                return true;
            }

            // D-pad steps around modes
            if ((newlyPressed & ((1 << 7) | (1 << 5))) != 0) // Right or Down
            {
                StepLocked(+1);
                lastActivityMs = nowMs;
                changed = true;
            }
            else if ((newlyPressed & ((1 << 6) | (1 << 4))) != 0) // Left or Up
            {
                StepLocked(-1);
                lastActivityMs = nowMs;
                changed = true;
            }

            shouldWake = changed && Interlocked.Exchange(ref wakePending, 1) == 0;
            return changed;
        }
    }

    public RadialVisualSnapshot Drain(List<RadialAction> dest)
    {
        lock (gate)
        {
            Interlocked.Exchange(ref wakePending, 0);
            while (actions.Count > 0) dest.Add(actions.Dequeue());
            return new RadialVisualSnapshot(epoch, previewMode, stickArmed, intensity, lastActivityMs);
        }
    }

    public RadialVisualSnapshot Snapshot()
    {
        lock (gate) return new RadialVisualSnapshot(epoch, previewMode, stickArmed, intensity, lastActivityMs);
    }

    void EnqueueLocked(RadialAction action)
    {
        if (actions.Count >= MaxQueuedActions)
        {
            // Keep bounded backlog: drop oldest intensity change first, otherwise cancel safely.
            if (action.Kind == RadialActionKind.SetIntensity) return;
            actions.Dequeue();
        }
        actions.Enqueue(action);
    }

    void StepLocked(int delta)
    {
        if (modes.Length == 0) return;
        int idx = Array.IndexOf(modes, previewMode);
        if (idx < 0) idx = 0;
        previewMode = modes[(idx + delta + modes.Length) % modes.Length];
    }

    OutputMode NearestModeLocked(double angleDeg)
    {
        if (modes.Length == 0) return OutputMode.XInput;
        double[] angles = modes.Length == 5 ? FiveModeAngles : FourModeAngles;
        int count = Math.Min(modes.Length, angles.Length);
        int best = 0;
        double bestDiff = double.MaxValue;
        for (int i = 0; i < count; i++)
        {
            double d = Math.Abs(NormalizeAngle(angleDeg - angles[i]));
            if (d < bestDiff) { bestDiff = d; best = i; }
        }
        return modes[best];
    }

    static double NormalizeAngle(double deg)
    {
        double a = (deg + 180.0) % 360.0;
        if (a < 0) a += 360.0;
        return a - 180.0;
    }
}

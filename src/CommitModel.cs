using System;
using System.Linq;

namespace DualFusion;

internal enum CandidateStepKind
{
    None = 0,
    Started = 1,
    Updated = 2,
    RevertedToOrigin = 3
}

// Pure, clock-injectable state machine for A-tier delayed mode switching:
// - 520 ms while pointer hovers over the Output Orb (snappy while preventing accidental mid-scroll driver churn)
// - 150 ms anti-jitter commit once pointer leaves the Output Orb
// Guarantees rapid scrolling never churns ViGEmBus / HidHide / HID handles, and guarantees
// one-shot confirmation with cancellation on outside dismiss, Esc, pause, disconnect, or scroll-back.
internal sealed class ModeCandidateController
{
    public const int HoverDelayMs = 520;
    public const int LeaveDelayMs = 150;
    public const int DefaultDelayMs = HoverDelayMs;

    double segStartProgress;
    long segStartMs;

    public bool Active { get; private set; }
    public long Generation { get; private set; }
    public string ProfileKey { get; private set; } = "";
    public OutputMode OriginMode { get; private set; } = OutputMode.Direct;
    public OutputMode TargetMode { get; private set; } = OutputMode.Direct;
    public int Direction { get; private set; } = 1;
    public long StartedAtMs { get; private set; }
    public long DeadlineMs { get; private set; }
    public int DurationMs { get; private set; } = DefaultDelayMs;
    public bool FromTray { get; private set; }
    public bool PointerLeft { get; private set; }

    public static string KeyFor(Profile p) =>
        string.IsNullOrEmpty(p.Exe) ? "<default>" : p.Exe.ToLowerInvariant();

    public CandidateStepKind StartOrStep(
        string profileKey,
        OutputMode committedMode,
        OutputMode candidateMode,
        long nowMs,
        int delayMs = DefaultDelayMs,
        bool fromTray = false,
        int direction = 1)
    {
        int duration = Math.Clamp(delayMs, 100, 10000);
        if (candidateMode == committedMode)
        {
            if (Active)
            {
                Cancel();
                return CandidateStepKind.RevertedToOrigin;
            }
            return CandidateStepKind.None;
        }

        bool wasActive = Active;
        Active = true;
        Generation++;
        ProfileKey = profileKey;
        OriginMode = committedMode;
        TargetMode = candidateMode;
        Direction = direction >= 0 ? 1 : -1;
        StartedAtMs = nowMs;
        segStartMs = nowMs;
        segStartProgress = 0.0;
        DurationMs = duration;
        DeadlineMs = nowMs + duration;
        FromTray = fromTray;
        PointerLeft = false;
        return wasActive ? CandidateStepKind.Updated : CandidateStepKind.Started;
    }

    // Shortens pending commit deadline to 200 ms once pointer leaves the Output Orb/rail.
    // Smoothly continues FillProgress from its current position to 1.0 without backward jump.
    public bool OnPointerLeft(long nowMs, int leaveDelayMs = LeaveDelayMs)
    {
        if (!Active || FromTray || PointerLeft) return false;
        int delay = Math.Clamp(leaveDelayMs, 50, 2000);
        double cur = FillProgress(nowMs);
        PointerLeft = true;
        if (DeadlineMs - nowMs > delay)
        {
            segStartProgress = cur;
            segStartMs = nowMs;
            DeadlineMs = nowMs + delay;
            DurationMs = delay;
            return true;
        }
        return false;
    }

    // Re-entering the Output Orb/rail within the 200 ms anti-jitter window restores calm hover timing.
    public bool OnPointerEntered(long nowMs, int hoverDelayMs = HoverDelayMs)
    {
        if (!Active || FromTray || !PointerLeft) return false;
        int hover = Math.Clamp(hoverDelayMs, 200, 10000);
        double cur = FillProgress(nowMs);
        PointerLeft = false;
        int remain = Math.Max(180, (int)Math.Round((1.0 - cur) * hover));
        segStartProgress = cur;
        segStartMs = nowMs;
        DeadlineMs = nowMs + remain;
        DurationMs = remain;
        return true;
    }

    public double FillProgress(long nowMs)
    {
        if (!Active) return 0.0;
        long span = DeadlineMs - segStartMs;
        if (span <= 0) return 1.0;
        double t = Math.Clamp((nowMs - segStartMs) / (double)span, 0.0, 1.0);
        return Math.Clamp(segStartProgress + (1.0 - segStartProgress) * t, 0.0, 1.0);
    }

    public double RemainingFraction(long nowMs)
    {
        if (!Active) return 0.0;
        return Math.Clamp(1.0 - FillProgress(nowMs), 0.0, 1.0);
    }

    public double RemainingSeconds(long nowMs)
    {
        if (!Active) return 0.0;
        return Math.Max(0.0, (DeadlineMs - nowMs) / 1000.0);
    }

    // One-shot explicit confirmation (click front orb / click active dot / press Enter).
    public bool TryConsumeConfirm(long expectedGeneration, out OutputMode targetMode, out string profileKey)
    {
        targetMode = TargetMode;
        profileKey = ProfileKey;
        if (!Active || (expectedGeneration != 0 && expectedGeneration != Generation))
            return false;

        Active = false;
        Generation++;
        FromTray = false;
        PointerLeft = false;
        return true;
    }

    // One-shot timer expiry check: strictly waits until nowMs >= DeadlineMs.
    public bool TryConsumeDue(long nowMs, out OutputMode targetMode, out string profileKey, out bool fromTray)
    {
        targetMode = TargetMode;
        profileKey = ProfileKey;
        fromTray = FromTray;
        if (!Active || nowMs < DeadlineMs)
            return false;

        Active = false;
        Generation++;
        FromTray = false;
        PointerLeft = false;
        return true;
    }

    public bool Cancel()
    {
        if (!Active) return false;
        Active = false;
        Generation++;
        FromTray = false;
        PointerLeft = false;
        return true;
    }
}

// Per-profile B-tier draft buffer for explicit Save / Discard in Companion editors.
// Tracks exact field-level edits relative to Baseline and merges ONLY modified B-tier fields
// onto the latest committed Profile on Save so concurrent C-tier volume/rumble/mic updates are never clobbered.
internal sealed class ProfileDraftSession
{
    public string ProfileKey { get; private set; } = "<default>";
    public Profile Baseline { get; private set; } = new();
    public Profile Working { get; private set; } = new();

    public void Bind(Profile committed)
    {
        ProfileKey = ModeCandidateController.KeyFor(committed);
        Baseline = committed.Copy();
        Working = committed.Copy();
    }

    public bool Matches(Profile p) =>
        ProfileKey.Equals(ModeCandidateController.KeyFor(p), StringComparison.OrdinalIgnoreCase);

    public int DirtyCount
    {
        get
        {
            int count = 0;
            if (Working.Guide != Baseline.Guide) count++;
            if (Working.Shift != Baseline.Shift) count++;
            if (Working.HoldMs != Baseline.HoldMs) count++;
            for (int i = 0; i < Profile.Sources.Length; i++)
            {
                if (Working.Keys[i] != Baseline.Keys[i] ||
                    Working.HybridKeys[i] != Baseline.HybridKeys[i] ||
                    Working.AltHybridKeys[i] != Baseline.AltHybridKeys[i] ||
                    Working.HoldHybridKeys[i] != Baseline.HoldHybridKeys[i] ||
                    Working.Alternate[i] != Baseline.Alternate[i] ||
                    Working.Hold[i] != Baseline.Hold[i])
                    count++;
                if (Working.KeyboardKeys[i] != Baseline.KeyboardKeys[i])
                    count++;
            }
            if (!Working.Chords.SequenceEqual(Baseline.Chords)) count++;
            if (Working.XboxImpulseTriggers != Baseline.XboxImpulseTriggers) count++;
            if (Working.ImpulseStrength != Baseline.ImpulseStrength) count++;
            if (Working.TurboMask != Baseline.TurboMask) count++;
            if (Working.TurboHz != Baseline.TurboHz) count++;
            if (Working.Left != Baseline.Left) count++;
            if (Working.Right != Baseline.Right) count++;
            if (Working.LeftOuter != Baseline.LeftOuter) count++;
            if (Working.RightOuter != Baseline.RightOuter) count++;
            if (Working.Trigger != Baseline.Trigger) count++;
            if (Working.RapidTrigger != Baseline.RapidTrigger) count++;
            if (Working.Curve != Baseline.Curve) count++;
            if (Working.Flip != Baseline.Flip) count++;
            if (Working.Swap != Baseline.Swap) count++;
            if (Working.TouchMouse != Baseline.TouchMouse) count++;
            if (Working.TouchSwipe != Baseline.TouchSwipe) count++;
            if (!Working.TouchSwipeTargets.SequenceEqual(Baseline.TouchSwipeTargets)) count++;
            if (!Working.TouchSwipeKeys.SequenceEqual(Baseline.TouchSwipeKeys)) count++;
            if (Working.TouchInertia != Baseline.TouchInertia) count++;
            if (Working.TouchSensitivity != Baseline.TouchSensitivity) count++;
            if (Working.TouchTapClick != Baseline.TouchTapClick) count++;
            if (Working.TouchTwoFingerScroll != Baseline.TouchTwoFingerScroll) count++;
            if (Working.TouchDial != Baseline.TouchDial) count++;
            if (Working.KeyboardLeftStick != Baseline.KeyboardLeftStick) count++;
            if (Working.KeyboardRightStick != Baseline.KeyboardRightStick) count++;
            if (Working.KeyboardMouseSpeed != Baseline.KeyboardMouseSpeed) count++;
            if (Working.Gyro != Baseline.Gyro) count++;
            if (Working.GyroKey != Baseline.GyroKey) count++;
            if (Working.GyroMode != Baseline.GyroMode) count++;
            if (Working.Gain != Baseline.Gain) count++;
            if (Working.InvertGyro != Baseline.InvertGyro) count++;
            if (Working.Smooth != Baseline.Smooth) count++;
            if (Working.OverrideNativeTriggers != Baseline.OverrideNativeTriggers) count++;
            if (Working.Resistance != Baseline.Resistance) count++;
            if (!Equals(Working.TriggerEffects, Baseline.TriggerEffects)) count++;
            if (Working.Exclusive != Baseline.Exclusive) count++;
            return count;
        }
    }

    public bool IsDirty => DirtyCount > 0;

    // Merge ONLY modified B-tier fields onto latestCommitted, preserving concurrent C-tier live values
    // (Rumble, Light, PlayerLedBattery, Speaker, MuteMic, Mode, Name, Exe, WhileRunning).
    public void MergeInto(Profile target)
    {
        if (Working.Guide != Baseline.Guide) target.Guide = Working.Guide;
        if (Working.Shift != Baseline.Shift) target.Shift = Working.Shift;
        if (Working.HoldMs != Baseline.HoldMs) target.HoldMs = Working.HoldMs;

        for (int i = 0; i < Profile.Sources.Length; i++)
        {
            if (Working.Keys[i] != Baseline.Keys[i]) target.Keys[i] = Working.Keys[i];
            if (Working.HybridKeys[i] != Baseline.HybridKeys[i]) target.HybridKeys[i] = Working.HybridKeys[i];
            if (Working.AltHybridKeys[i] != Baseline.AltHybridKeys[i]) target.AltHybridKeys[i] = Working.AltHybridKeys[i];
            if (Working.HoldHybridKeys[i] != Baseline.HoldHybridKeys[i]) target.HoldHybridKeys[i] = Working.HoldHybridKeys[i];
            if (Working.Alternate[i] != Baseline.Alternate[i]) target.Alternate[i] = Working.Alternate[i];
            if (Working.Hold[i] != Baseline.Hold[i]) target.Hold[i] = Working.Hold[i];
            if (Working.KeyboardKeys[i] != Baseline.KeyboardKeys[i]) target.KeyboardKeys[i] = Working.KeyboardKeys[i];
        }
        if (!Working.Chords.SequenceEqual(Baseline.Chords)) target.Chords = Working.Chords.Select(c => c with { }).ToList();
        if (Working.XboxImpulseTriggers != Baseline.XboxImpulseTriggers) target.XboxImpulseTriggers = Working.XboxImpulseTriggers;
        if (Working.ImpulseStrength != Baseline.ImpulseStrength) target.ImpulseStrength = Working.ImpulseStrength;

        if (Working.TurboMask != Baseline.TurboMask) target.TurboMask = Working.TurboMask;
        if (Working.TurboHz != Baseline.TurboHz) target.TurboHz = Working.TurboHz;
        if (Working.Left != Baseline.Left) target.Left = Working.Left;
        if (Working.Right != Baseline.Right) target.Right = Working.Right;
        if (Working.LeftOuter != Baseline.LeftOuter) target.LeftOuter = Working.LeftOuter;
        if (Working.RightOuter != Baseline.RightOuter) target.RightOuter = Working.RightOuter;
        if (Working.Trigger != Baseline.Trigger) target.Trigger = Working.Trigger;
        if (Working.RapidTrigger != Baseline.RapidTrigger) target.RapidTrigger = Working.RapidTrigger;
        if (Working.Curve != Baseline.Curve) target.Curve = Working.Curve;
        if (Working.Flip != Baseline.Flip) target.Flip = Working.Flip;
        if (Working.Swap != Baseline.Swap) target.Swap = Working.Swap;

        if (Working.TouchMouse != Baseline.TouchMouse) target.TouchMouse = Working.TouchMouse;
        if (Working.TouchSwipe != Baseline.TouchSwipe) target.TouchSwipe = Working.TouchSwipe;
        if (!Working.TouchSwipeTargets.SequenceEqual(Baseline.TouchSwipeTargets)) target.TouchSwipeTargets = (int[])Working.TouchSwipeTargets.Clone();
        if (!Working.TouchSwipeKeys.SequenceEqual(Baseline.TouchSwipeKeys)) target.TouchSwipeKeys = (int[])Working.TouchSwipeKeys.Clone();
        if (Working.TouchInertia != Baseline.TouchInertia) target.TouchInertia = Working.TouchInertia;
        if (Working.TouchSensitivity != Baseline.TouchSensitivity) target.TouchSensitivity = Working.TouchSensitivity;
        if (Working.TouchTapClick != Baseline.TouchTapClick) target.TouchTapClick = Working.TouchTapClick;
        if (Working.TouchTwoFingerScroll != Baseline.TouchTwoFingerScroll) target.TouchTwoFingerScroll = Working.TouchTwoFingerScroll;
        if (Working.TouchDial != Baseline.TouchDial) target.TouchDial = Working.TouchDial;
        if (Working.KeyboardLeftStick != Baseline.KeyboardLeftStick) target.KeyboardLeftStick = Working.KeyboardLeftStick;
        if (Working.KeyboardRightStick != Baseline.KeyboardRightStick) target.KeyboardRightStick = Working.KeyboardRightStick;
        if (Working.KeyboardMouseSpeed != Baseline.KeyboardMouseSpeed) target.KeyboardMouseSpeed = Working.KeyboardMouseSpeed;
        if (Working.Gyro != Baseline.Gyro) target.Gyro = Working.Gyro;
        if (Working.GyroKey != Baseline.GyroKey) target.GyroKey = Working.GyroKey;
        if (Working.GyroMode != Baseline.GyroMode) target.GyroMode = Working.GyroMode;
        if (Working.Gain != Baseline.Gain) target.Gain = Working.Gain;
        if (Working.InvertGyro != Baseline.InvertGyro) target.InvertGyro = Working.InvertGyro;
        if (Working.Smooth != Baseline.Smooth) target.Smooth = Working.Smooth;
        if (Working.OverrideNativeTriggers != Baseline.OverrideNativeTriggers) target.OverrideNativeTriggers = Working.OverrideNativeTriggers;

        if (Working.Resistance != Baseline.Resistance) target.Resistance = Working.Resistance;
        if (!Equals(Working.TriggerEffects, Baseline.TriggerEffects)) target.TriggerEffects = Working.TriggerEffects;
        if (Working.Exclusive != Baseline.Exclusive) target.Exclusive = Working.Exclusive;

        // Refresh Baseline from the merged committed state while keeping the SAME Working object reference
        // so live Companion Editor controls & KeyPicker closures stay bound for immediate follow-up edits without closing the page!
        ProfileKey = ModeCandidateController.KeyFor(target);
        Baseline = target.Copy();
        SyncAllFieldsInPlace(Working, target);
    }

    static void CopyArrayInPlace(int[] dst, int[] src)
    {
        int n = Math.Min(dst.Length, src.Length);
        Array.Copy(src, dst, n);
    }

    // Copies every committed field into existing Working instance in-place while keeping all mutable arrays/lists
    // disjoint from target & Baseline and preserving ReferenceEquals(Working, expectedDraft) across SaveDraft().
    static void SyncAllFieldsInPlace(Profile dst, Profile src)
    {
        dst.Exe = src.Exe;
        dst.Name = src.Name;
        dst.WhileRunning = src.WhileRunning;
        dst.Mode = src.Mode;
        dst.BluetoothMode = src.BluetoothMode;
        dst.Rumble = src.Rumble;
        dst.Light = src.Light;
        dst.PlayerLedBattery = src.PlayerLedBattery;
        dst.Speaker = src.Speaker;
        dst.MuteMic = src.MuteMic;
        dst.BtAudio = src.BtAudio;
        dst.AllowBtMic = src.AllowBtMic;

        dst.Guide = src.Guide;
        dst.Shift = src.Shift;
        dst.HoldMs = src.HoldMs;
        CopyArrayInPlace(dst.Keys, src.Keys);
        CopyArrayInPlace(dst.HybridKeys, src.HybridKeys);
        CopyArrayInPlace(dst.AltHybridKeys, src.AltHybridKeys);
        CopyArrayInPlace(dst.HoldHybridKeys, src.HoldHybridKeys);
        CopyArrayInPlace(dst.Alternate, src.Alternate);
        CopyArrayInPlace(dst.Hold, src.Hold);
        CopyArrayInPlace(dst.KeyboardKeys, src.KeyboardKeys);
        dst.Chords ??= [];
        dst.Chords.Clear();
        if (src.Chords != null)
            foreach (var c in src.Chords) dst.Chords.Add(c with { });
        dst.XboxImpulseTriggers = src.XboxImpulseTriggers;
        dst.ImpulseStrength = src.ImpulseStrength;
        dst.TurboMask = src.TurboMask;
        dst.TurboHz = src.TurboHz;
        dst.Left = src.Left;
        dst.Right = src.Right;
        dst.LeftOuter = src.LeftOuter;
        dst.RightOuter = src.RightOuter;
        dst.Trigger = src.Trigger;
        dst.RapidTrigger = src.RapidTrigger;
        dst.Curve = src.Curve;
        dst.Flip = src.Flip;
        dst.Swap = src.Swap;
        dst.TouchMouse = src.TouchMouse;
        dst.TouchSwipe = src.TouchSwipe;
        CopyArrayInPlace(dst.TouchSwipeTargets, src.TouchSwipeTargets);
        CopyArrayInPlace(dst.TouchSwipeKeys, src.TouchSwipeKeys);
        dst.TouchInertia = src.TouchInertia;
        dst.TouchSensitivity = src.TouchSensitivity;
        dst.TouchTapClick = src.TouchTapClick;
        dst.TouchTwoFingerScroll = src.TouchTwoFingerScroll;
        dst.TouchDial = src.TouchDial;
        dst.KeyboardLeftStick = src.KeyboardLeftStick;
        dst.KeyboardRightStick = src.KeyboardRightStick;
        dst.KeyboardMouseSpeed = src.KeyboardMouseSpeed;
        dst.Gyro = src.Gyro;
        dst.GyroKey = src.GyroKey;
        dst.GyroMode = src.GyroMode;
        dst.Gain = src.Gain;
        dst.InvertGyro = src.InvertGyro;
        dst.Smooth = src.Smooth;
        dst.OverrideNativeTriggers = src.OverrideNativeTriggers;
        dst.Resistance = src.Resistance;
        dst.TriggerEffects = src.TriggerEffects;
        dst.Exclusive = src.Exclusive;
    }

    public void SyncDeadzonesFrom(Profile committed)
    {
        if (!Matches(committed)) return;
        Baseline.Left = Working.Left = committed.Left;
        Baseline.Right = Working.Right = committed.Right;
        SyncLiveFieldsFrom(committed);
    }

    public void SyncTouchToggleFrom(Profile committed)
    {
        if (!Matches(committed)) return;
        Baseline.TouchMouse = Working.TouchMouse = committed.TouchMouse;
        Baseline.TouchSwipe = Working.TouchSwipe = committed.TouchSwipe;
        SyncLiveFieldsFrom(committed);
    }

    public void Discard()
    {
        Working = Baseline.Copy();
    }

    // Refresh non-dirty C-tier live fields from latest committed profile so UI stays synchronized.
    public void SyncLiveFieldsFrom(Profile committed)
    {
        if (!Matches(committed)) return;
        Baseline.Mode = Working.Mode = committed.Mode;
        Baseline.BluetoothMode = Working.BluetoothMode = committed.BluetoothMode;
        Baseline.Rumble = Working.Rumble = committed.Rumble;
        Baseline.Light = Working.Light = committed.Light;
        Baseline.PlayerLedBattery = Working.PlayerLedBattery = committed.PlayerLedBattery;
        Baseline.Speaker = Working.Speaker = committed.Speaker;
        Baseline.MuteMic = Working.MuteMic = committed.MuteMic;
        Baseline.BtAudio = Working.BtAudio = committed.BtAudio;
        Baseline.AllowBtMic = Working.AllowBtMic = committed.AllowBtMic;
        Baseline.Name = Working.Name = committed.Name;
        Baseline.WhileRunning = Working.WhileRunning = committed.WhileRunning;
    }
}

using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Text.Json;

namespace DualFusion;

enum OutputMode { Direct, XInput, DS4, DS5, DSE, Keyboard }
enum GuideMethod { Auto=0, Native=1, GameBar=2, Disabled=3 }
enum RadialTrigger { Disabled = 0, PsOptions = 1, PsCreate = 2, TouchOptions = 3, L1R1Options = 4, MuteHold = 5 }
enum StickKeyboardMode { Off = 0, Wasd = 1, Arrows = 2, MouseMove = 3, MouseScroll = 4, WheelDial = 5 }
enum TouchDialMode { Off = 0, Full = 1, Left = 2, Right = 3 }
enum BtAudioRoute { Speaker = 0, Headphone = 1 }
enum GyroTriggerMode { Hold = 0, Suppress = 1, Toggle = 2, Always = 3 }

static class RadialTriggers
{
    public static string[] Labels =>
    [
        L.T("关闭", "Off"),
        L.T("PS + 选项", "PS + Options"),
        L.T("PS + 创建", "PS + Create"),
        L.T("触板按压 + 选项", "Touchpad Click + Options"),
        L.T("L1 + R1 + 选项", "L1 + R1 + Options"),
        L.T("长按静音键（推荐）", "Hold Mute (Recommended)")
    ];

    public static bool UsesPs(RadialTrigger trigger) =>
        trigger is RadialTrigger.PsOptions or RadialTrigger.PsCreate;

    public static int ButtonMask(RadialTrigger trigger) => trigger switch
    {
        RadialTrigger.PsOptions => (1 << 16) | (1 << 9),
        RadialTrigger.PsCreate => (1 << 16) | (1 << 8),
        RadialTrigger.TouchOptions => (1 << 17) | (1 << 9),
        RadialTrigger.L1R1Options => (1 << 10) | (1 << 11) | (1 << 9),
        RadialTrigger.MuteHold => 1 << 18,
        _ => 0
    };
}

sealed class RadialDetector
{
    long heldSince = -1;
    bool waitFullRelease;
    RadialTrigger? lastTrigger;

    public bool IsHolding => heldSince >= 0;

    public bool Update(Frame f, RadialTrigger trigger, long nowMs)
    {
        if (lastTrigger != trigger)
        {
            heldSince = -1;
            int nextMask = RadialTriggers.ButtonMask(trigger);
            // If switching from one active trigger to another while buttons are already held, wait for neutral first.
            waitFullRelease = lastTrigger.HasValue && nextMask != 0 && (f.Bits & nextMask) != 0;
            lastTrigger = trigger;
        }
        if (trigger == RadialTrigger.Disabled) return false;

        int mask = RadialTriggers.ButtonMask(trigger);
        int held = f.Bits & mask;

        if (waitFullRelease)
        {
            if (held == 0) waitFullRelease = false;
            heldSince = -1;
            return false;
        }

        bool allHeld = held == mask;
        if (!allHeld)
        {
            heldSince = -1;
            return false;
        }

        // Multi-button chords fire immediately on the first simultaneous frame so quick taps never get dropped.
        if (trigger != RadialTrigger.MuteHold)
        {
            waitFullRelease = true;
            heldSince = -1;
            return true;
        }

        // Single-button MuteHold requires 420 ms continuous hold on fresh monotonic timestamps.
        if (heldSince < 0 || nowMs < heldSince)
        {
            heldSince = nowMs;
            return false;
        }
        if (nowMs - heldSince >= 420)
        {
            waitFullRelease = true;
            heldSince = -1;
            return true;
        }
        return false;
    }

    public void Reset(bool requireRelease = false)
    {
        heldSince = -1;
        waitFullRelease = requireRelease;
        lastTrigger = null;
    }
}

enum TriggerStyle { Off, Constant, Progressive, Pulse, Weapon, Bow }
sealed record TriggerSetting(TriggerStyle Style=TriggerStyle.Off,int Start=20,int Strength=35,int Frequency=15)
{
    public bool Valid=>Enum.IsDefined(Style) && Start is >=0 and <=90 && Strength is >=1 and <=100 && Frequency is >=1 and <=40;
    public void Encode(Span<byte> effect){
        effect.Clear();
        if(!Valid || Style==TriggerStyle.Off){effect[0]=5;return;}
        if(Style==TriggerStyle.Weapon){
            int startZone=Math.Clamp(Start/10,2,7);
            int endZone=Math.Clamp(startZone+2,startZone+1,8);
            ushort zones=(ushort)((1<<startZone)|(1<<endZone));
            byte force=(byte)Math.Clamp((Strength*8+50)/100-1,0,7);
            effect[0]=0x25;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(effect[1..],zones);
            effect[3]=force;
            return;
        }
        if(Style==TriggerStyle.Bow){
            int startZone=Math.Clamp(Start/10,0,7);
            int endZone=Math.Clamp(startZone+4,startZone+1,8);
            ushort zones=(ushort)((1<<startZone)|(1<<endZone));
            byte force=(byte)Math.Clamp((Strength*8+50)/100-1,0,7);
            byte snap=(byte)Math.Clamp(force>0?force-1:0,0,7);
            effect[0]=0x22;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(effect[1..],zones);
            effect[3]=(byte)(force|(snap<<3));
            return;
        }
        int first=Start/10,mask=0;
        uint forces=0;
        for(int zone=first;zone<10;zone++){
            mask|=1<<zone;
            int strength=Style==TriggerStyle.Progressive?Strength*(zone-first+1)/(10-first):Strength;
            int step=Math.Clamp((strength*8+50)/100,1,8);
            forces|=(uint)(step-1)<<(zone*3);
        }
        effect[0]=Style==TriggerStyle.Pulse?(byte)0x26:(byte)0x21;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(effect[1..],(ushort)mask);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(effect[3..],forces);
        if(Style==TriggerStyle.Pulse)effect[9]=(byte)Frequency;
    }
}
sealed record TriggerPair(bool Enabled,TriggerSetting Left,TriggerSetting Right)
{
    public bool Synchronized {get;init;}
    public static readonly TriggerPair Default=new(false,new(),new());
    public bool Valid=>Left is {Valid:true} && Right is {Valid:true} && (!Synchronized || Left==Right);
    public static TriggerPair Parse(string value)=>JsonSerializer.Deserialize(value,CoreJsonContext.Default.TriggerPair) is {Valid:true} pair?
        pair:throw new InvalidDataException(L.T("扳机设置无效","Invalid trigger settings"));
}

static class GamepadCombo
{
    // Bit-packed multi-button gamepad combo encoding (100% backward-compatible with legacy 0..17 single targets):
    //   0               : None (unmapped / no output)
    //   1..17           : Legacy single gamepad target (exact index into Profile.Targets)
    //   ComboFlag | mask: Multi-button gamepad combo (2..MaxButtons targets pressed simultaneously)
    //     bit 24 (0x0100_0000) : ComboFlag (positive int, always > 0)
    //     bits 1..17           : Standard targets (bit t = Profile.Targets[t]: 1=A/× .. 17=Guide/PS)
    //     bits 18..21          : Left Stick full analog directions (18=L↑, 19=L↓, 20=L←, 21=L→)
    //     bit 22               : Touchpad Click (22=Touchpad, active in DS5/DSE/DS4 modes)
    public const int ComboFlag = 0x0100_0000;
    public const int MinButtons = 2;
    public const int MaxButtons = 4;

    public const int TargetNone = 0;
    public const int TargetA = 1;
    public const int TargetB = 2;
    public const int TargetX = 3;
    public const int TargetY = 4;
    public const int TargetDpadUp = 5;
    public const int TargetDpadDown = 6;
    public const int TargetDpadLeft = 7;
    public const int TargetDpadRight = 8;
    public const int TargetBack = 9;
    public const int TargetStart = 10;
    public const int TargetLB = 11;
    public const int TargetRB = 12;
    public const int TargetLS = 13;
    public const int TargetRS = 14;
    public const int TargetLT = 15;
    public const int TargetRT = 16;
    public const int TargetGuide = 17;

    // Extended combo-capable analog/Sony targets (18..22)
    public const int TargetStickUp = 18;
    public const int TargetStickDown = 19;
    public const int TargetStickLeft = 20;
    public const int TargetStickRight = 21;
    public const int TargetTouchClick = 22;

    public const int MaxTargetId = TargetTouchClick;
    public const int ValidMaskBits = ((1 << (MaxTargetId + 1)) - 1) & ~1; // bits 1..22
    // Standard digital button bits in Mapper.Masks (1..14 and 17; excludes analog LT=15, RT=16)
    public const int DigitalMaskBits = 0x0002_7FFE;

    public const int DpadVerticalPair = (1 << TargetDpadUp) | (1 << TargetDpadDown);
    public const int DpadHorizontalPair = (1 << TargetDpadLeft) | (1 << TargetDpadRight);
    public const int StickVerticalPair = (1 << TargetStickUp) | (1 << TargetStickDown);
    public const int StickHorizontalPair = (1 << TargetStickLeft) | (1 << TargetStickRight);

    // Ergonomic display order: Triggers -> Bumpers -> D-Pad -> Left Stick -> Face -> Sticks -> System/Touchpad
    public static readonly int[] DisplayOrder =
    [
        TargetLT, TargetRT,
        TargetLB, TargetRB,
        TargetDpadUp, TargetDpadDown, TargetDpadLeft, TargetDpadRight,
        TargetStickUp, TargetStickDown, TargetStickLeft, TargetStickRight,
        TargetA, TargetB, TargetX, TargetY,
        TargetLS, TargetRS,
        TargetBack, TargetStart, TargetTouchClick, TargetGuide
    ];

    public static bool IsCombo(int value) => value > 0 && (value & ComboFlag) != 0;

    public static int MaskOf(int value)
    {
        if (value is >= 1 and < 18) return 1 << value;
        if (IsCombo(value)) return value & ~ComboFlag;
        return 0;
    }

    public static int Count(int value)
    {
        int mask = MaskOf(value) & ValidMaskBits;
        return System.Numerics.BitOperations.PopCount((uint)mask);
    }

    public static bool HasOpposingDirections(int mask) =>
        (mask & DpadVerticalPair) == DpadVerticalPair
        || (mask & DpadHorizontalPair) == DpadHorizontalPair
        || (mask & StickVerticalPair) == StickVerticalPair
        || (mask & StickHorizontalPair) == StickHorizontalPair;

    public static int OpposingTarget(int target) => target switch
    {
        TargetDpadUp => TargetDpadDown,
        TargetDpadDown => TargetDpadUp,
        TargetDpadLeft => TargetDpadRight,
        TargetDpadRight => TargetDpadLeft,
        TargetStickUp => TargetStickDown,
        TargetStickDown => TargetStickUp,
        TargetStickLeft => TargetStickRight,
        TargetStickRight => TargetStickLeft,
        _ => 0
    };

    public static bool IsValid(int value, bool allowInherit = false)
    {
        if (allowInherit && value == -1) return true;
        if (value is >= 0 and < 18) return true;
        if (!IsCombo(value)) return false;
        int mask = value & ~ComboFlag;
        if ((mask & ~ValidMaskBits) != 0) return false;
        int count = System.Numerics.BitOperations.PopCount((uint)mask);
        if (count < MinButtons || count > MaxButtons) return false;
        return !HasOpposingDirections(mask);
    }

    public static bool TryPack(ReadOnlySpan<int> targets, out int encoded)
    {
        int mask = 0;
        for (int i = 0; i < targets.Length; i++)
        {
            int t = targets[i];
            if (t == 0) continue;
            if (t < 1 || t > MaxTargetId) { encoded = 0; return false; }
            mask |= 1 << t;
        }
        if (mask == 0) { encoded = 0; return true; }
        if (HasOpposingDirections(mask)) { encoded = 0; return false; }
        int count = System.Numerics.BitOperations.PopCount((uint)mask);
        if (count == 1)
        {
            int single = System.Numerics.BitOperations.TrailingZeroCount((uint)mask);
            if (single < 18) { encoded = single; return true; }
            encoded = 0;
            return false;
        }
        if (count > MaxButtons) { encoded = 0; return false; }
        encoded = ComboFlag | mask;
        return true;
    }

    public static int Pack(params int[] targets) =>
        TryPack(targets, out int encoded)
            ? encoded
            : throw new ArgumentException("Invalid gamepad combo targets.");

    public static int FromMask(int mask)
    {
        mask &= ValidMaskBits;
        if (mask == 0 || HasOpposingDirections(mask)) return 0;
        int count = System.Numerics.BitOperations.PopCount((uint)mask);
        if (count == 1)
        {
            int single = System.Numerics.BitOperations.TrailingZeroCount((uint)mask);
            return single < 18 ? single : 0;
        }
        if (count > MaxButtons) return 0;
        return ComboFlag | mask;
    }

    // Toggles a target bit inside a builder mask while enforcing opposing-direction mutual exclusion and MaxButtons cap.
    public static bool ToggleMask(int currentMask, int targetId, out int nextMask)
    {
        nextMask = currentMask & ValidMaskBits;
        if (targetId < 1 || targetId > MaxTargetId) return false;
        int bit = 1 << targetId;
        if ((nextMask & bit) != 0)
        {
            nextMask &= ~bit;
            return true;
        }
        int opp = OpposingTarget(targetId);
        int candidate = opp > 0 ? (nextMask & ~(1 << opp)) | bit : (nextMask | bit);
        if (System.Numerics.BitOperations.PopCount((uint)candidate) > MaxButtons)
            return false;
        nextMask = candidate;
        return true;
    }

    public static int GetTargets(int value, Span<int> dst)
    {
        int mask = MaskOf(value) & ValidMaskBits;
        if (mask == 0) return 0;
        int n = 0;
        for (int i = 0; i < DisplayOrder.Length && n < dst.Length; i++)
        {
            int t = DisplayOrder[i];
            if ((mask & (1 << t)) != 0) dst[n++] = t;
        }
        return n;
    }

    public static string ShortLabel(int targetId, OutputMode mode)
    {
        bool sony = mode is OutputMode.DSE or OutputMode.DS5 or OutputMode.DS4;
        return targetId switch
        {
            TargetA => sony ? "×" : "A",
            TargetB => sony ? "○" : "B",
            TargetX => sony ? "□" : "X",
            TargetY => sony ? "△" : "Y",
            TargetDpadUp => "↑",
            TargetDpadDown => "↓",
            TargetDpadLeft => "←",
            TargetDpadRight => "→",
            TargetBack => mode == OutputMode.DS4 ? "Share" : sony ? L.T("创建", "Create") : "Back",
            TargetStart => sony ? L.T("选项", "Opt") : "Start",
            TargetLB => sony ? "L1" : "LB",
            TargetRB => sony ? "R1" : "RB",
            TargetLS => sony ? "L3" : "LS",
            TargetRS => sony ? "R3" : "RS",
            TargetLT => sony ? "L2" : "LT",
            TargetRT => sony ? "R2" : "RT",
            TargetGuide => sony ? "PS" : "Guide",
            TargetStickUp => "L↑",
            TargetStickDown => "L↓",
            TargetStickLeft => "L←",
            TargetStickRight => "L→",
            TargetTouchClick => L.T("触板", "Pad"),
            _ => L.T("无", "None")
        };
    }

    public static string FullLabel(int targetId, OutputMode mode)
    {
        bool sony = mode is OutputMode.DSE or OutputMode.DS5 or OutputMode.DS4;
        return targetId switch
        {
            TargetA => sony ? L.T("× 叉", "× Cross") : "A",
            TargetB => sony ? L.T("○ 圆圈", "○ Circle") : "B",
            TargetX => sony ? L.T("□ 方块", "□ Square") : "X",
            TargetY => sony ? L.T("△ 三角", "△ Triangle") : "Y",
            TargetDpadUp => L.T("方向 ↑", "D-Pad ↑"),
            TargetDpadDown => L.T("方向 ↓", "D-Pad ↓"),
            TargetDpadLeft => L.T("方向 ←", "D-Pad ←"),
            TargetDpadRight => L.T("方向 →", "D-Pad →"),
            TargetBack => mode == OutputMode.DS4 ? "Share" : sony ? L.T("创建", "Create") : "Back",
            TargetStart => sony ? L.T("选项", "Options") : "Start",
            TargetLB => sony ? "L1" : "LB",
            TargetRB => sony ? "R1" : "RB",
            TargetLS => sony ? "L3" : "LS",
            TargetRS => sony ? "R3" : "RS",
            TargetLT => sony ? "L2" : "LT",
            TargetRT => sony ? "R2" : "RT",
            TargetGuide => sony ? "PS" : "Guide",
            TargetStickUp => L.T("左摇杆 ↑", "L-Stick ↑"),
            TargetStickDown => L.T("左摇杆 ↓", "L-Stick ↓"),
            TargetStickLeft => L.T("左摇杆 ←", "L-Stick ←"),
            TargetStickRight => L.T("左摇杆 →", "L-Stick →"),
            TargetTouchClick => L.T("触板按下", "Touchpad Click"),
            _ => L.T("不输出", "None")
        };
    }

    public static string FormatMask(int mask, OutputMode mode, bool compact = false)
    {
        mask &= ValidMaskBits;
        if (mask == 0) return "";
        Span<int> items = stackalloc int[MaxButtons];
        int n = 0;
        for (int i = 0; i < DisplayOrder.Length && n < items.Length; i++)
        {
            int t = DisplayOrder[i];
            if ((mask & (1 << t)) != 0) items[n++] = t;
        }
        if (n == 0) return "";
        var parts = new string[n];
        for (int i = 0; i < n; i++) parts[i] = ShortLabel(items[i], mode);
        return string.Join(compact ? "+" : " + ", parts);
    }

    public static string ShortFormat(int value, OutputMode mode)
    {
        if (value <= 0) return L.T("不输出", "None");
        if (!IsCombo(value)) return ShortLabel(value, mode);
        return FormatMask(MaskOf(value), mode, compact: true);
    }

    public static string Format(int value, OutputMode mode)
    {
        if (value <= 0) return L.T("不输出", "None");
        if (!IsCombo(value)) return FullLabel(value, mode);
        return FormatMask(MaskOf(value), mode, compact: false);
    }
}

sealed record ChordBinding(int KeyA, int KeyB, int TargetGamepad = 0, int TargetKey = 0)
{
    public bool Valid =>
        KeyA is >= 0 and < 25 && KeyB is >= 0 and < 25 && KeyA != KeyB
        && GamepadCombo.IsValid(TargetGamepad)
        && KeyboardOutput.IsValidBinding(TargetKey);
}

sealed record Profile
{
    public string Exe { get; set; } = "";
    public bool Exclusive { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Managed { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public TriggerPair? Adaptive {get;init;}
    public TriggerPair? TriggerEffects {get;set;}
    public bool OverrideNativeTriggers { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool SupportsNativeTriggers => Mode is OutputMode.DS5 or OutputMode.DSE;
    public bool SupportsNativeTriggersFor(bool bluetooth) => ModeFor(bluetooth) is OutputMode.DS5 or OutputMode.DSE;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasResistance=>Adaptive is {Enabled:true} pair?
        pair.Left.Style!=TriggerStyle.Off || pair.Right.Style!=TriggerStyle.Off:Resistance!=0;
    [System.Text.Json.Serialization.JsonIgnore] public bool HasEffectiveIntent { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public bool RawManaged { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public bool RawPaused { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public bool RawExclusive { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public TriggerPair? RawAdaptive { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public int RawResistance { get; init; }

    public Profile Effective(bool manage,bool paused,TriggerPair? adaptive=null){
        if(paused)return new(){HasEffectiveIntent=true,RawPaused=true};
        bool allowManualTriggers = Virtual && (!SupportsNativeTriggers || OverrideNativeTriggers);
        var pair=adaptive is {Enabled:true,Valid:true}?adaptive:TriggerEffects;
        var validPair=pair is {Enabled:true,Valid:true}?pair:null;
        var output=Copy() with{
            HasEffectiveIntent=true,
            RawManaged=manage,
            RawPaused=false,
            RawExclusive=Exclusive,
            RawAdaptive=validPair,
            RawResistance=Resistance,
            Adaptive=allowManualTriggers?validPair:null,
            Resistance=allowManualTriggers?Resistance:0
        };
        if(!Virtual)return output with{Managed=false,Exclusive=false};
        return manage?output with{Managed=true,Exclusive=false}:output;
    }

    // Atomically resolves Mode, Managed, Exclusive, Adaptive, and Resistance for the active physical transport (USB vs BT)
    // so USB<->BT hot-swap transitions never suffer a 1-tick race or stale HidHide trigger.
    public Profile ForTransport(bool bluetooth){
        if(HasEffectiveIntent && RawPaused)return this;
        var resolvedMode = ModeFor(bluetooth);
        if(!HasEffectiveIntent)return resolvedMode == Mode ? this : this with{Mode=resolvedMode};
        if(resolvedMode == Mode)return this;
        bool isVirt = resolvedMode is not (OutputMode.Direct or OutputMode.Keyboard);
        bool nativeTrig = resolvedMode is OutputMode.DS5 or OutputMode.DSE;
        bool allowManualTriggers = isVirt && (!nativeTrig || OverrideNativeTriggers);
        return this with{
            Mode=resolvedMode,
            Adaptive=allowManualTriggers?RawAdaptive:null,
            Resistance=allowManualTriggers?RawResistance:0,
            Managed=isVirt && RawManaged,
            Exclusive=isVirt && !RawManaged && RawExclusive
        };
    }

    // Recomputes trigger override policy when Engine falls back from DS5/DSE to a non-native-trigger target
    // (e.g. Bluetooth DS5 -> XInput fallback) so custom Adaptive/Resistance work without toggling OverrideNativeTriggers.
    public Profile WithFallbackMode(OutputMode fallbackMode){
        if(fallbackMode == Mode)return this;
        if(!HasEffectiveIntent)return this with{Mode=fallbackMode};
        bool isVirt = fallbackMode is not (OutputMode.Direct or OutputMode.Keyboard);
        bool nativeTrig = fallbackMode is OutputMode.DS5 or OutputMode.DSE;
        bool allowManualTriggers = isVirt && (!nativeTrig || OverrideNativeTriggers);
        return this with{
            Mode=fallbackMode,
            Adaptive=allowManualTriggers?RawAdaptive:null,
            Resistance=allowManualTriggers?RawResistance:0
        };
    }

    // Read the old bool, but only persist the unambiguous output mode.
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Xbox { get=>Mode==OutputMode.XInput; set=>Mode=value?OutputMode.XInput:OutputMode.Direct; }
    [System.Text.Json.Serialization.JsonPropertyName("Xbox")]
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? LegacyXbox { get=>null; set { if(value is bool x)Xbox=x; } }
    public OutputMode Mode { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public OutputMode? BluetoothMode { get; set; }
    public OutputMode ModeFor(bool bluetooth) => bluetooth ? (BluetoothMode ?? Mode) : Mode;
    public void SetModeFor(bool bluetooth, OutputMode mode){
        if(bluetooth)BluetoothMode=mode;
        else Mode=mode;
    }
    public bool Virtual => Mode is not (OutputMode.Direct or OutputMode.Keyboard);
    public bool VirtualFor(bool bluetooth) => ModeFor(bluetooth) is not (OutputMode.Direct or OutputMode.Keyboard);
    public string ModeName => Mode switch {OutputMode.Direct=>L.T("直连","Direct"),OutputMode.Keyboard=>L.T("键盘","Keyboard"),_=>Mode.ToString()};
    public int[] KeyboardKeys { get; set; } = new int[Sources.Length];
    public bool? WhileRunning { get; set; }
    public GuideMethod Guide { get; set; } = GuideMethod.Auto;
    public int[] Keys { get; set; } = [3,1,2,4, 5,6,7,8, 9,10,11,12, 13,14,15,16, 17,9,0,0,0,0,0,0,0];
    public int[] HybridKeys { get; set; } = new int[Sources.Length];
    public int[] AltHybridKeys { get; set; } = new int[Sources.Length];
    public int[] HoldHybridKeys { get; set; } = new int[Sources.Length];
    public const int MaxChords = 6;
    public List<ChordBinding> Chords { get; set; } = [];
    public int TurboMask { get; set; }
    public int TurboHz { get; set; } = 12;
    public int Left { get; set; } = 8;
    public int Right { get; set; } = 8;
    public int LeftOuter { get; set; } = 100;
    public int RightOuter { get; set; } = 100;
    public int Trigger { get; set; } = 3;
    public bool RapidTrigger { get; set; }
    public int Curve { get; set; } = 100;
    public bool Flip { get; set; }
    public bool Swap { get; set; }
    public int Shift { get; set; }
    public int[] Alternate { get; set; } = Enumerable.Repeat(-1,25).ToArray();
    public int[] Hold { get; set; } = Enumerable.Repeat(-1,25).ToArray();
    public int HoldMs { get; set; } = 400;
    public bool TouchMouse { get; set; }
    public bool TouchSwipe { get; set; }
    public int[] TouchSwipeTargets { get; set; } = new int[4]; // 0=Up, 1=Down, 2=Left, 3=Right
    public int[] TouchSwipeKeys { get; set; } = new int[4];    // Keyboard/combo shortcut for Up/Down/Left/Right
    public int TouchInertia { get; set; } = 0;
    public int TouchSensitivity { get; set; } = 100;
    public bool TouchTapClick { get; set; } = true;
    public bool TouchTwoFingerScroll { get; set; } = true;
    public TouchDialMode TouchDial { get; set; } = TouchDialMode.Off;
    public bool XboxImpulseTriggers { get; set; } = false;
    public int ImpulseStrength { get; set; } = 80;
    public StickKeyboardMode KeyboardLeftStick { get; set; } = StickKeyboardMode.Off;
    public StickKeyboardMode KeyboardRightStick { get; set; } = StickKeyboardMode.Off;
    public int KeyboardMouseSpeed { get; set; } = 100;
    public const int GyroKeyTouchAny = 25;
    public const int GyroKeyTouchLeft = 26;
    public const int GyroKeyTouchRight = 27;
    public int Gyro { get; set; }
    public int GyroKey { get; set; } = 14; // 0..24 = Sources (14=L2 default), 25=Touch Any, 26=Touch Left, 27=Touch Right
    public GyroTriggerMode GyroMode { get; set; } = GyroTriggerMode.Hold;
    [System.Text.Json.Serialization.JsonIgnore]
    public GyroTriggerMode EffectiveGyroMode => Gyro is 2 or 4 ? GyroTriggerMode.Always : GyroMode;
    public bool IsGyroTriggerPressed(Frame f) => GyroKey switch
    {
        GyroKeyTouchAny => f.Contacts > 0,
        GyroKeyTouchLeft => (f.Finger >= 0 && f.TouchX < 960) || (f.Finger2 >= 0 && f.TouchX2 < 960),
        GyroKeyTouchRight => (f.Finger >= 0 && f.TouchX >= 960) || (f.Finger2 >= 0 && f.TouchX2 >= 960),
        14 => f.LT > 60,
        15 => f.RT > 60,
        >= 0 and < 25 => f.Held(GyroKey),
        _ => false
    };
    public static string[] GyroKeyLabels =>
    [
        .. Sources,
        L.T("触控板触摸（整块）", "Touchpad Touch (Any)"),
        L.T("触控板左半触摸", "Touchpad Touch (Left)"),
        L.T("触控板右半触摸", "Touchpad Touch (Right)")
    ];
    public int Gain { get; set; } = 100;
    public bool InvertGyro { get; set; }
    public int Smooth { get; set; } = 20;
    public int Rumble { get; set; } = 80;
    public int Light { get; set; }
    public bool PlayerLedBattery { get; set; }
    public int Resistance { get; set; }
    public int Speaker { get; set; } = -1;
    public bool MuteMic { get; set; }
    public BtAudioRoute BtAudio { get; set; } = BtAudioRoute.Speaker;
    public bool AllowBtMic { get; set; } = true;
    public const int MaxNameLength=32;
    [System.Text.Json.Serialization.JsonIgnore]
    public Guid RuntimeKey { get; init; } = Guid.NewGuid();
    public string Name {get;set;}="";
    public string DefaultTitle=>Exe==""?L.T("全局默认","Global Default"):Path.GetFileName(Exe);
    public string Title=>Name.Length==0?DefaultTitle:L.ProfileName(Name);
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasHybridKeys =>
        (HybridKeys != null && HybridKeys.Any(k => k > 0))
        || (AltHybridKeys != null && AltHybridKeys.Any(k => k > 0))
        || (HoldHybridKeys != null && HoldHybridKeys.Any(k => k > 0))
        || (Chords != null && Chords.Any(c => c.TargetKey > 0))
        || (TouchSwipe && TouchSwipeKeys != null && TouchSwipeKeys.Any(k => k > 0));
    public Profile Copy() => this with
    {
        KeyboardKeys = (int[])KeyboardKeys.Clone(),
        Keys = (int[])Keys.Clone(),
        HybridKeys = (int[])(HybridKeys ?? new int[Sources.Length]).Clone(),
        AltHybridKeys = (int[])(AltHybridKeys ?? new int[Sources.Length]).Clone(),
        HoldHybridKeys = (int[])(HoldHybridKeys ?? new int[Sources.Length]).Clone(),
        Chords = Chords == null ? [] : Chords.Select(c => c with { }).ToList(),
        TouchSwipeTargets = (int[])(TouchSwipeTargets ?? new int[4]).Clone(),
        TouchSwipeKeys = (int[])(TouchSwipeKeys ?? new int[4]).Clone(),
        Alternate = (int[])Alternate.Clone(),
        Hold = (int[])Hold.Clone()
    };

    public bool SameMappingAs(Profile? other) =>
        other != null
        && Guide == other.Guide
        && XboxImpulseTriggers == other.XboxImpulseTriggers && ImpulseStrength == other.ImpulseStrength
        && Left == other.Left && Right == other.Right && LeftOuter == other.LeftOuter && RightOuter == other.RightOuter
        && Trigger == other.Trigger && RapidTrigger == other.RapidTrigger && Curve == other.Curve
        && TurboMask == other.TurboMask && TurboHz == other.TurboHz
        && Flip == other.Flip && Swap == other.Swap
        && Shift == other.Shift && HoldMs == other.HoldMs
        && TouchMouse == other.TouchMouse && TouchSwipe == other.TouchSwipe && TouchInertia == other.TouchInertia
        && TouchSensitivity == other.TouchSensitivity && TouchTapClick == other.TouchTapClick
        && TouchTwoFingerScroll == other.TouchTwoFingerScroll && TouchDial == other.TouchDial
        && KeyboardLeftStick == other.KeyboardLeftStick && KeyboardRightStick == other.KeyboardRightStick
        && KeyboardMouseSpeed == other.KeyboardMouseSpeed
        && Gyro == other.Gyro && GyroKey == other.GyroKey && GyroMode == other.GyroMode
        && Gain == other.Gain && InvertGyro == other.InvertGyro && Smooth == other.Smooth
        && OverrideNativeTriggers == other.OverrideNativeTriggers
        && Resistance == other.Resistance && Equals(TriggerEffects, other.TriggerEffects) && Equals(Adaptive, other.Adaptive)
        && Keys.SequenceEqual(other.Keys)
        && (HybridKeys ?? new int[Sources.Length]).SequenceEqual(other.HybridKeys ?? new int[Sources.Length])
        && (AltHybridKeys ?? new int[Sources.Length]).SequenceEqual(other.AltHybridKeys ?? new int[Sources.Length])
        && (HoldHybridKeys ?? new int[Sources.Length]).SequenceEqual(other.HoldHybridKeys ?? new int[Sources.Length])
        && (Chords ?? []).SequenceEqual(other.Chords ?? [])
        && (TouchSwipeTargets ?? new int[4]).SequenceEqual(other.TouchSwipeTargets ?? new int[4])
        && (TouchSwipeKeys ?? new int[4]).SequenceEqual(other.TouchSwipeKeys ?? new int[4])
        && Alternate.SequenceEqual(other.Alternate)
        && Hold.SequenceEqual(other.Hold) && KeyboardKeys.SequenceEqual(other.KeyboardKeys);

    public bool ContentEquals(Profile? other) =>
        other != null
        && Exe == other.Exe && Name == other.Name && Mode == other.Mode && BluetoothMode == other.BluetoothMode
        && Exclusive == other.Exclusive && WhileRunning == other.WhileRunning
        && Rumble == other.Rumble && Light == other.Light && PlayerLedBattery == other.PlayerLedBattery && Speaker == other.Speaker && MuteMic == other.MuteMic
        && BtAudio == other.BtAudio && AllowBtMic == other.AllowBtMic
        && SameMappingAs(other);
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsTouchSplit => Keys is { Length: > 24 } && Keys[17] == 0 && (Keys[23] != 0 || Keys[24] != 0);
    public void SetTouchSplit(bool split)
    {
        if (split)
        {
            Keys[17] = 0;
            if (Keys[23] == 0 && Keys[24] == 0)
            {
                Keys[23] = 9;
                Keys[24] = 10;
            }
        }
        else
        {
            Keys[23] = 0;
            Keys[24] = 0;
            if (Keys[17] == 0) Keys[17] = 9;
        }
    }
    public bool HasAnyKeyboardControl =>
        KeyboardLeftStick != StickKeyboardMode.Off || KeyboardRightStick != StickKeyboardMode.Off ||
        KeyboardKeys.Any(k => k > 0);

    // One-click Desktop Mouse & Keyboard preset:
    // Left Stick = iPod rotary dial scroll, Right Stick = smooth mouse cursor,
    // × / R2 = LMB, ○ / L2 = RMB, R3 = MMB, □ = Space, △ = Esc, L1 = Backspace, R1 = Enter, D-pad = Arrows, Touchpad Mouse ON.
    public void ApplyDesktopKeyboardPreset()
    {
        Array.Clear(KeyboardKeys);
        KeyboardKeys[0] = 32;  // □ -> Space
        KeyboardKeys[1] = 1;   // × -> LMB
        KeyboardKeys[2] = 2;   // ○ -> RMB
        KeyboardKeys[3] = 27;  // △ -> Esc
        KeyboardKeys[4] = 38;  // ↑
        KeyboardKeys[5] = 40;  // ↓
        KeyboardKeys[6] = 37;  // ←
        KeyboardKeys[7] = 39;  // →
        KeyboardKeys[8] = 9;   // Create -> Tab
        KeyboardKeys[10] = 8;  // L1 -> Backspace
        KeyboardKeys[11] = 13; // R1 -> Enter
        KeyboardKeys[12] = 17; // L3 -> Ctrl
        KeyboardKeys[13] = 4;  // R3 -> MMB
        KeyboardKeys[14] = 2;  // L2 -> RMB
        KeyboardKeys[15] = 1;  // R2 -> LMB
        KeyboardLeftStick = StickKeyboardMode.WheelDial;
        KeyboardRightStick = StickKeyboardMode.MouseMove;
        KeyboardMouseSpeed = 100;
        TouchMouse = true;
        TouchTapClick = true;
        TouchTwoFingerScroll = true;
    }

    public void ClearKeyboardPreset()
    {
        Array.Clear(KeyboardKeys);
        KeyboardLeftStick = StickKeyboardMode.Off;
        KeyboardRightStick = StickKeyboardMode.Off;
    }

    public Profile WithParametersFrom(Profile source) => source.Copy() with { RuntimeKey = RuntimeKey, Exe = Exe, Name = Name, WhileRunning = WhileRunning };
    public string ToSingleJson() => JsonSerializer.Serialize(this with { Exe = "" }, ProfilesJsonContext.Relaxed.Profile);
    public static Profile FromSingleJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 1_000_000)
            throw new InvalidDataException(L.T("方案内容无效","Invalid profile content"));
        var p = JsonSerializer.Deserialize(json, CoreJsonContext.Default.Profile) ?? throw new InvalidDataException(L.T("方案内容无效","Invalid profile content"));
        p.Exe = "";
        p.Validate();
        return p.Copy();
    }
    public static string[] Sources => L.IsEnglish
        ? ["□ Square","× Cross","○ Circle","△ Triangle","↑ Up","↓ Down","← Left","→ Right","Create","Options","L1","R1","L3","R3","L2","R2","PS","Touchpad","Mute","Fn L","Fn R","L Paddle","R Paddle","Pad Left","Pad Right"]
        : ["□ 方块","× 叉","○ 圆圈","△ 三角","↑ 上","↓ 下","← 左","→ 右","创建","选项","L1","R1","L3","R3","L2","R2","PS","触板按下","静音键","Fn 左","Fn 右","左背键","右背键","触板左按","触板右按"];
    public static string[] Targets => L.IsEnglish
        ? ["None","A","B","X","Y","↑","↓","←","→","Back","Start","LB","RB","LS","RS","LT","RT","Guide"]
        : ["不输出","A","B","X","Y","↑","↓","←","→","Back","Start","LB","RB","LS","RS","LT","RT","Guide"];
    public void Validate()
    {
        if (Name==null || Name.Length>MaxNameLength || Name.Any(char.IsControl))throw new InvalidDataException(L.T("方案名称无效","Invalid profile name"));
        Name=Name.Trim();
        HybridKeys ??= new int[Sources.Length];
        AltHybridKeys ??= new int[Sources.Length];
        HoldHybridKeys ??= new int[Sources.Length];
        Chords ??= [];
        TouchSwipeTargets ??= new int[4];
        TouchSwipeKeys ??= new int[4];
        if (!Enum.IsDefined(Mode) || (BluetoothMode is OutputMode bm && !Enum.IsDefined(bm)) || !Enum.IsDefined(Guide) || !Enum.IsDefined(TouchDial)
            || !Enum.IsDefined(KeyboardLeftStick) || !Enum.IsDefined(KeyboardRightStick) || !Enum.IsDefined(BtAudio)
            || !Enum.IsDefined(GyroMode) || GyroKey is < 0 or > GyroKeyTouchRight
            || Exe == null || (Exe != "" && (!Path.IsPathFullyQualified(Exe) || !Exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
            || KeyboardKeys==null || KeyboardKeys.Length!=Sources.Length || KeyboardKeys.Any(key=>!KeyboardOutput.IsValidBinding(key))
            || HybridKeys.Length!=Sources.Length || HybridKeys.Any(key=>!KeyboardOutput.IsValidBinding(key))
            || AltHybridKeys.Length!=Sources.Length || AltHybridKeys.Any(key=>!KeyboardOutput.IsValidBinding(key))
            || HoldHybridKeys.Length!=Sources.Length || HoldHybridKeys.Any(key=>!KeyboardOutput.IsValidBinding(key))
            || Chords.Count > MaxChords || Chords.Any(c => c == null || !c.Valid)
            || TouchSwipeTargets.Length != 4 || TouchSwipeTargets.Any(x => !GamepadCombo.IsValid(x))
            || TouchSwipeKeys.Length != 4 || TouchSwipeKeys.Any(key => !KeyboardOutput.IsValidBinding(key))
            || ImpulseStrength is < 0 or > 100
            || Keys == null || Keys.Length != Sources.Length || Keys.Any(x => !GamepadCombo.IsValid(x))
            || Alternate==null || Hold==null || Alternate.Length!=Keys.Length || Hold.Length!=Keys.Length
            || Alternate.Concat(Hold).Any(x=>!GamepadCombo.IsValid(x, allowInherit: true)) || Shift<0 || Shift>Sources.Length || HoldMs is <150 or >1200
            || TurboHz is <4 or >25
            || Left is <0 or >50 || Right is <0 or >50 || LeftOuter is <60 or >100 || RightOuter is <60 or >100
            || LeftOuter <= Left || RightOuter <= Right
            || Trigger is <0 or >90 || Curve is <50 or >250
            || TouchInertia is <0 or >100 || TouchSensitivity is <5 or >250 || KeyboardMouseSpeed is <20 or >250 || Gyro is <0 or >4 || Gain is <1 or >400 || Smooth is <0 or >95 || Rumble is <0 or >100
            || TriggerEffects is {Valid:false} || Light is <0 or >5 || Resistance is <0 or >3 || Speaker is <-1 or >100)
            throw new InvalidDataException(L.T("配置内容无效或版本不匹配","Invalid configuration or version mismatch"));
    }
}
sealed class Settings
{
    public static bool ResolvePortable(string baseDir, bool isPackaged, bool isStoreBuild = false) =>
        !isPackaged && !isStoreBuild && !string.IsNullOrEmpty(baseDir) && File.Exists(Path.Combine(baseDir, "portable.flag"));
    public static readonly bool IsPortable = ResolvePortable(AppContext.BaseDirectory, CoreRuntime.IsPackaged, CoreRuntime.IsStoreBuild);
    public static readonly string Folder = IsPortable
        ? Path.Combine(AppContext.BaseDirectory, "data")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"DualFusion");
    public static readonly string FileName = Path.Combine(Folder,"profiles.json");
    public static readonly JsonSerializerOptions Format = ProfilesJsonContext.Relaxed.Options;
    public bool KeepRunning { get; set; }
    public bool Auto { get; set; } = true;
    public List<Profile> Profiles { get; set; } = [new()];
    public int Bind(string path){
        int index=Profiles.FindIndex(p=>p.Exe.Equals(path,StringComparison.OrdinalIgnoreCase));
        if(index<0){
            Profiles.Add(Profiles[0].Copy() with{RuntimeKey=Guid.NewGuid(),Exe=path,Name="",Xbox=true,BluetoothMode=null,WhileRunning=true,Guide=GuideMethod.Auto});
            index=Profiles.Count-1;
        }
        Auto=true;
        return index;
    }
    public Profile Match(string path) => (Auto ? Profiles.FirstOrDefault(p=>p.Exe.Equals(path,StringComparison.OrdinalIgnoreCase)) : null) ?? Profiles[0];
    readonly List<string> runningOrder=new();
    public static bool IsOverlay(string path)=>Path.GetFileName(path).ToLowerInvariant() is
        "gamebar.exe" or "gamebarftserver.exe" or "gamebarfullscreen.exe" or "xboxgamebarwidgets.exe" or "gamebarcompact.exe";
    public Profile Resolve(string foreground,Profile? previous,Func<string,bool> isRunning)
    {
        if(!Auto){runningOrder.Clear();return Profiles[0];}
        bool overlay=IsOverlay(foreground);
        var match=overlay?Profiles[0]:Match(foreground);
        // Foreground wins. Otherwise use the most recently launched or focused bound app.
        var live=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var p in Profiles.Skip(1)){
            if(!(p.WhileRunning??KeepRunning) || !(p==match || isRunning(p.Exe)))continue;
            live.Add(p.Exe);
            if(!runningOrder.Contains(p.Exe))runningOrder.Add(p.Exe);
        }
        runningOrder.RemoveAll(path=>!live.Contains(path));
        if(match!=Profiles[0]){
            if(runningOrder.Remove(match.Exe))runningOrder.Add(match.Exe);
            return match;
        }
        if(overlay && previous!=null && Profiles.Contains(previous) &&
           (previous.Exe=="" || live.Contains(previous.Exe) || isRunning(previous.Exe)))return previous;
        return runningOrder.Count>0?Match(runningOrder[^1]):Profiles[0];
    }
    public static Settings Load(string file)
    {
        // A fresh installation defaults to Direct mode (native DualSense passthrough).
        if (!File.Exists(file)) return new(){Profiles=[new(){Mode=OutputMode.Direct}]};
        if (new FileInfo(file).Length > 4_000_000) throw new InvalidDataException(L.T("配置文件过大","Configuration file is too large"));
        var s = JsonSerializer.Deserialize(File.ReadAllText(file), CoreJsonContext.Default.Settings) ?? throw new InvalidDataException();
        if(s.Profiles is not { Count: >0 } || s.Profiles[0].Exe!="" ||
           s.Profiles.Select(p=>p.Exe).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=s.Profiles.Count)
            throw new InvalidDataException(L.T("缺少默认方案或重复绑定","Missing default profile or duplicate game binding"));
        foreach(var p in s.Profiles) p.Validate();
        return s;
    }
    public void Save(string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var tmp=file+".new";
        File.WriteAllText(tmp,JsonSerializer.Serialize(this,ProfilesJsonContext.Relaxed.Settings));
        if(File.Exists(file)) File.Replace(tmp,file,file+".bak");
        else File.Move(tmp,file);
    }
}

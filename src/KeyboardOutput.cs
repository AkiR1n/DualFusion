using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace DualFusion;

// One physical press produces one down/up pair, even with several sources per key.
// Bit-packed key binding format (100% backward-compatible with legacy 0..255 VK integers):
//   bits 0..7  : Win32 VK code (1=LMB, 2=RMB, 4=MMB, 8..222=keyboard VK)
//   bit 8      : Ctrl modifier (0x0100)
//   bit 9      : Shift modifier (0x0200)
//   bit 10     : Alt modifier (0x0400)
//   bit 11     : Win modifier (0x0800)
// Bare single keys (mods == 0) track continuous hold (down while held, up on release);
// Modifier combos (mods != 0, e.g. Alt+F10 / Win+Alt+PrtScn) fire an atomic rising-edge chord pulse so modifiers never stick.
sealed class KeyboardOutput : IDisposable
{
    public const int VkMask = 0x00FF;
    public const int ModCtrl = 0x0100;
    public const int ModShift = 0x0200;
    public const int ModAlt = 0x0400;
    public const int ModWin = 0x0800;
    public const int ModMask = ModCtrl | ModShift | ModAlt | ModWin;

    // One-click built-in shortcut presets (Task switching / Share screenshot / NVIDIA Instant Replay / Game Bar)
    public const int PresetAltTab = ModAlt | 9;                        // Alt + Tab
    public const int PresetWinTab = ModWin | 9;                        // Win + Tab
    public const int PresetSteamScreenshot = 123;                      // F12
    public const int PresetWinScreenshot = ModWin | ModAlt | 44;       // Win + Alt + PrtScn
    public const int PresetNvidiaReplay = ModAlt | 121;                // Alt + F10
    public const int PresetGameBarRecord = ModWin | ModAlt | 'G';      // Win + Alt + G

    static readonly Dictionary<int,string> ZhLabels=Names(false);
    static readonly Dictionary<int,string> EnLabels=Names(true);
    public static Dictionary<int,string> Labels=>L.IsEnglish?EnLabels:ZhLabels;
    public static string Label(int code)=>Format(code);
    public static int Pack(int vk, bool ctrl = false, bool shift = false, bool alt = false, bool win = false)
    {
        if (vk <= 0) return 0;
        int mods = (ctrl ? ModCtrl : 0) | (shift ? ModShift : 0) | (alt ? ModAlt : 0) | (win ? ModWin : 0);
        if (mods != 0 && (IsMouseKey(vk) || IsModifierVk(vk))) mods = 0;
        return (vk & VkMask) | mods;
    }
    public static bool IsModifierVk(int vk) => vk is 16 or 17 or 18 or 91 or 92;
    public static bool IsCombo(int code) => (code & ModMask) != 0;
    public static bool IsValidBinding(int code)
    {
        if (code == 0) return true;
        if ((code & ~(VkMask | ModMask)) != 0) return false;
        int vk = code & VkMask;
        int mods = code & ModMask;
        if (vk <= 0 || !EnLabels.ContainsKey(vk)) return false;
        if (mods != 0 && (IsMouseKey(vk) || IsModifierVk(vk))) return false;
        return true;
    }
    public static string Format(int code)
    {
        if (code == 0) return Labels[0];
        int vk = code & VkMask;
        int mods = code & ModMask;
        string keyName = Labels.TryGetValue(vk, out var s) ? s : "";
        if (keyName.Length == 0) return "";
        if (mods == 0) return keyName;
        var parts = new List<string>(5);
        if ((mods & ModCtrl) != 0) parts.Add("Ctrl");
        if ((mods & ModShift) != 0) parts.Add("Shift");
        if ((mods & ModAlt) != 0) parts.Add("Alt");
        if ((mods & ModWin) != 0) parts.Add("Win");
        parts.Add(keyName);
        return string.Join("+", parts);
    }
    public static string ShortFormat(int code)
    {
        if (code == 0) return Labels[0];
        if (code == PresetWinScreenshot) return L.T("系统截图", "Win Shot");
        if (code == PresetNvidiaReplay) return "Alt+F10";
        if (code == PresetGameBarRecord) return L.T("录屏回放", "Clip");
        int mods = code & ModMask;
        if (mods == 0) return Format(code);
        int vk = code & VkMask;
        string keyName = Labels.TryGetValue(vk, out var s) ? s : "";
        if (keyName.Length == 0) return "";
        var parts = new List<string>(5);
        if ((mods & ModCtrl) != 0) parts.Add("C");
        if ((mods & ModShift) != 0) parts.Add("S");
        if ((mods & ModAlt) != 0) parts.Add("A");
        if ((mods & ModWin) != 0) parts.Add("W");
        parts.Add(keyName);
        string compact = string.Join("+", parts);
        return Format(code).Length <= 9 ? Format(code) : compact;
    }
    public static (int Code, string Label, string Desc)[] Presets =>
    [
        (PresetAltTab, L.T("切换窗口 (Alt+Tab)", "Switch Window (Alt+Tab)"), "Alt+Tab"),
        (PresetWinTab, L.T("任务视图 (Win+Tab)", "Task View (Win+Tab)"), "Win+Tab"),
        (PresetSteamScreenshot, L.T("Steam 截图 (F12)", "Steam Screenshot (F12)"), "F12"),
        (PresetWinScreenshot, L.T("系统截图 (Win+Alt+PrtScn)", "Windows Shot (Win+Alt+PrtScn)"), "Win+Alt+PrtScn"),
        (PresetNvidiaReplay, L.T("NVIDIA 即时回放 (Alt+F10)", "NVIDIA Replay (Alt+F10)"), "Alt+F10"),
        (PresetGameBarRecord, L.T("Xbox 录屏回放 (Win+Alt+G)", "Game Bar Clip (Win+Alt+G)"), "Win+Alt+G")
    ];
    static Dictionary<int,string> Names(bool en){
        var names=new Dictionary<int,string>{{0,en?"Unbound":"未绑定"},{1,en?"LMB":"左键"},{2,en?"RMB":"右键"},{4,en?"MMB":"中键"},{32,en?"Space":"空格"},{13,"Enter"},{27,"Esc"},{9,"Tab"},{8,en?"Bksp":"退格"},
            {16,"Shift"},{17,"Ctrl"},{18,"Alt"},{91,"Win"},{37,"←"},{38,"↑"},{40,"↓"},{39,"→"},
            {36,"Home"},{35,"End"},{33,"PgUp"},{34,"PgDn"},{44,"PrtScn"},{45,"Ins"},{46,"Del"},
            {173,en?"Mute":"静音"},{174,en?"Vol-":"音量-"},{175,en?"Vol+":"音量+"},{179,en?"Play":"播放"}};
        for(int k='A';k<='Z';k++)names[k]=((char)k).ToString();
        for(int k='0';k<='9';k++)names[k]=((char)k).ToString();
        for(int i=0;i<12;i++)names[112+i]="F"+(i+1);
        const string punctuation=";=,-./`";
        for(int i=0;i<punctuation.Length;i++)names[186+i]=punctuation[i].ToString();
        names[219]="[";names[220]="\\";names[221]="]";names[222]="'";
        return names;
    }

    readonly Func<int,bool,bool>? customSend;
    internal Action<int,bool>? Accepted;
    readonly HashSet<int> held=new(),wanted=new();
    readonly HashSet<int> latchedCombos=new(),wantedCombos=new();
    readonly HashSet<int> blockedCodes=new(),currentCodes=new();
    readonly List<int> release=new();
    readonly List<int> scratchCodes=new(16);
    int blocked;
    int blockedMouseBits;
    byte blockedMouseMask;
    bool blockedLeftStick;
    bool blockedRightStick;
    bool armed;
    bool mouseArmed;
    public bool HasHeldKeys => held.Count > 0;
    internal bool IsKeyHeld(int vk) => held.Contains(vk);
    internal void DrainHeldKeys(ICollection<int> dest)
    {
        if (held.Count == 0) return;
        foreach (int vk in held) dest.Add(vk);
        held.Clear();
        Disarm();
    }
    internal static bool TryReleaseKey(int vk, Func<int, bool, bool>? writer = null)
        => writer != null ? writer(vk, false) : Write(vk, false);
    public KeyboardOutput(Func<int,bool,bool>? writer=null)=>customSend=writer;
    bool SendSingle(int key,bool down)=>customSend!=null?customSend(key,down):Write(key,down);
    internal static bool PastThreshold(byte value,int dead)=>value>dead*255/100;
    internal static bool IsMouseKey(int vk)=>vk is 1 or 2 or 4;

    static bool IsStickDigitalActive(byte rawX,byte rawY,int deadPct,StickKeyboardMode mode){
        if(mode is not (StickKeyboardMode.Wasd or StickKeyboardMode.Arrows))return false;
        double nx=(rawX-127.5)/127.5,ny=(rawY-127.5)/127.5;
        double mag=Math.Sqrt(nx*nx+ny*ny);
        double thresh=Math.Clamp(Math.Max(0.28,deadPct*0.01+0.14),0.20,0.75);
        return mag>=thresh;
    }

    static void AddStickDigitalKeys(byte rawX,byte rawY,int deadPct,StickKeyboardMode mode,HashSet<int> dest){
        if(mode is not (StickKeyboardMode.Wasd or StickKeyboardMode.Arrows))return;
        double nx=(rawX-127.5)/127.5,ny=(rawY-127.5)/127.5;
        double mag=Math.Sqrt(nx*nx+ny*ny);
        double thresh=Math.Clamp(Math.Max(0.28,deadPct*0.01+0.14),0.20,0.75);
        if(mag<thresh)return;
        double cut=thresh*0.65;
        bool wasd=mode==StickKeyboardMode.Wasd;
        if(ny<-cut)dest.Add(wasd?'W':38);
        else if(ny>cut)dest.Add(wasd?'S':40);
        if(nx<-cut)dest.Add(wasd?'A':37);
        else if(nx>cut)dest.Add(wasd?'D':39);
    }

    public bool Submit(Frame frame,Profile profile,bool allowed)=>Submit(frame,profile,allowed,allowed,out _);

    public bool Submit(Frame frame,Profile profile,bool allowed,out byte mouseButtons)=>Submit(frame,profile,allowed,allowed,out mouseButtons);

    public bool Submit(Frame frame,Profile profile,bool allowKeys,bool allowMouseButtons,out byte mouseButtons){
        mouseButtons=0;
        if((!allowKeys && !allowMouseButtons) || profile.Mode!=OutputMode.Keyboard)return Reset();
        int rawBits=frame.Bits;
        if(!PastThreshold(frame.LT,profile.Trigger))rawBits&=~(1<<14);
        if(!PastThreshold(frame.RT,profile.Trigger))rawBits&=~(1<<15);

        if(allowMouseButtons){
            if(!mouseArmed){blockedMouseBits=rawBits;mouseArmed=true;}
            blockedMouseBits&=rawBits;
            int mbits=rawBits&~blockedMouseBits;
            while(mbits!=0){
                int i=System.Numerics.BitOperations.TrailingZeroCount((uint)mbits);
                mbits&=mbits-1;
                if(i<profile.KeyboardKeys.Length){
                    int code=profile.KeyboardKeys[i];
                    if(code==1)mouseButtons|=1;
                    else if(code==2)mouseButtons|=2;
                    else if(code==4)mouseButtons|=4;
                }
            }
        }else{
            mouseArmed=false;
            blockedMouseBits=0;
            blockedMouseMask=0;
        }

        if(!allowKeys){
            bool released=ResetKeysOnly();
            if(!released)mouseButtons=0;
            return released;
        }

        if(!armed){
            blocked=rawBits;
            blockedLeftStick=IsStickDigitalActive(frame.LX,frame.LY,profile.Left,profile.KeyboardLeftStick);
            blockedRightStick=IsStickDigitalActive(frame.RX,frame.RY,profile.Right,profile.KeyboardRightStick);
            armed=true;
        }else{
            if(blockedLeftStick && !IsStickDigitalActive(frame.LX,frame.LY,profile.Left,profile.KeyboardLeftStick))
                blockedLeftStick=false;
            if(blockedRightStick && !IsStickDigitalActive(frame.RX,frame.RY,profile.Right,profile.KeyboardRightStick))
                blockedRightStick=false;
        }
        blocked&=rawBits;
        int kbits=rawBits&~blocked;
        wanted.Clear();
        wantedCombos.Clear();
        while(kbits!=0){
            int i=System.Numerics.BitOperations.TrailingZeroCount((uint)kbits);
            kbits&=kbits-1;
            if(i<profile.KeyboardKeys.Length){
                int code=profile.KeyboardKeys[i];
                if(code is 1 or 2 or 4)continue;
                if(IsCombo(code))wantedCombos.Add(code);
                else if(code>0)wanted.Add(code);
            }
        }
        if(!blockedLeftStick)
            AddStickDigitalKeys(frame.LX,frame.LY,profile.Left,profile.KeyboardLeftStick,wanted);
        if(!blockedRightStick)
            AddStickDigitalKeys(frame.RX,frame.RY,profile.Right,profile.KeyboardRightStick,wanted);
        if(!CommitWanted()){mouseButtons=0;return false;}
        return true;
    }

    // Hybrid per-key keyboard/mouse emission while in Virtual Gamepad modes (Xbox / DS4 / DS5 / DSE).
    public bool SubmitHybrid(int activeSourceBits,Profile profile,bool allowed,out byte mouseButtons){
        mouseButtons=0;
        if(!allowed || !profile.HasHybridKeys)return Reset();
        int bits=activeSourceBits;
        if(!armed){blocked=bits;armed=true;mouseArmed=true;blockedMouseMask=0;}
        blocked&=bits;
        bits&=~blocked;
        scratchCodes.Clear();
        while(bits!=0){
            int i=System.Numerics.BitOperations.TrailingZeroCount((uint)bits);
            bits&=bits-1;
            if(i<profile.HybridKeys.Length && profile.HybridKeys[i]>0)
                scratchCodes.Add(profile.HybridKeys[i]);
        }
        return SubmitCodes(scratchCodes, allowKeys: true, allowMouseButtons: true, out mouseButtons);
    }

    // Unified code emitter for Normal/Shift/Hold hybrid shortcuts, 2-key Chords, Touchpad Swipes, and Direct-mode shortcuts.
    // Preserves neutral rearming after Reset() so keys/combos already held across focus or radial transitions never replay.
    public bool SubmitCodes(IReadOnlyList<int> activeCodes, bool allowed, out byte mouseButtons)
        => SubmitCodes(activeCodes, allowed, allowed, out mouseButtons);

    public bool SubmitCodes(IReadOnlyList<int> activeCodes, bool allowKeys, bool allowMouseButtons, out byte mouseButtons)
    {
        mouseButtons = 0;
        if (!allowKeys && !allowMouseButtons) return Reset();

        byte rawMouseMask = 0;
        currentCodes.Clear();
        for (int i = 0; i < activeCodes.Count; i++)
        {
            int code = activeCodes[i];
            if (code == 1) rawMouseMask |= 1;
            else if (code == 2) rawMouseMask |= 2;
            else if (code == 4) rawMouseMask |= 4;
            else if (code > 0) currentCodes.Add(code);
        }

        if (allowMouseButtons)
        {
            if (!mouseArmed)
            {
                blockedMouseMask = rawMouseMask;
                mouseArmed = true;
            }
            else if (blockedMouseMask != 0)
            {
                blockedMouseMask &= rawMouseMask;
            }
            mouseButtons = (byte)(rawMouseMask & ~blockedMouseMask);
        }
        else
        {
            mouseArmed = false;
            blockedMouseBits = 0;
            blockedMouseMask = 0;
        }

        if (!allowKeys)
        {
            bool released = ResetKeysOnly();
            if (!released) mouseButtons = 0;
            return released;
        }

        if (!armed)
        {
            blockedCodes.Clear();
            foreach (int code in currentCodes) blockedCodes.Add(code);
            armed = true;
        }
        else if (blockedCodes.Count > 0)
        {
            blockedCodes.IntersectWith(currentCodes);
        }

        wanted.Clear();
        wantedCombos.Clear();
        foreach (int code in currentCodes)
        {
            if (blockedCodes.Contains(code)) continue;
            if (IsCombo(code)) wantedCombos.Add(code);
            else if (code > 0) wanted.Add(code);
        }
        if (!CommitWanted())
        {
            mouseButtons = 0;
            return false;
        }
        return true;
    }

    bool CommitWanted()
    {
        if (!ReleaseUnused()) return false;
        foreach (int key in wanted)
        {
            if (held.Contains(key)) continue;
            if (!SendSingle(key, true)) { Reset(); return false; }
            held.Add(key);
            Accepted?.Invoke(key, true);
        }
        // Unlatch combos whose trigger was released
        latchedCombos.RemoveWhere(c => !wantedCombos.Contains(c));
        // Fire newly pressed modifier combos once on rising edge
        foreach (int combo in wantedCombos)
        {
            if (latchedCombos.Add(combo))
            {
                if (!FireCombo(combo)) return false;
            }
        }
        return true;
    }

    bool FireCombo(int code)
    {
        int vk = code & VkMask;
        int mods = code & ModMask;
        if (vk <= 0 || mods == 0) return true;
        Span<int> allMods = stackalloc int[4];
        int allModCount = 0;
        if ((mods & ModCtrl) != 0) allMods[allModCount++] = 17;
        if ((mods & ModShift) != 0) allMods[allModCount++] = 16;
        if ((mods & ModAlt) != 0) allMods[allModCount++] = 18;
        if ((mods & ModWin) != 0) allMods[allModCount++] = 91;

        // Respect modifiers already owned by continuous single-key bindings so we never release them prematurely.
        Span<int> ownMods = stackalloc int[4];
        int ownModCount = 0;
        for (int i = 0; i < allModCount; i++)
        {
            if (!held.Contains(allMods[i])) ownMods[ownModCount++] = allMods[i];
        }
        bool mainAlreadyHeld = held.Contains(vk);

        // When the primary key is already continuously owned (e.g., holding D via WASD while pressing Win+D,
        // or holding Tab while pressing Alt+Tab), emit a primary key-down inside the modifier chord and omit
        // its key-up so Windows sees the full chord instead of a bare Win/Alt tap while preserving ownership.
        int total = ownModCount * 2 + (mainAlreadyHeld ? 1 : 2);
        if (total == 0) return true;

        var seq = new (int Vk, bool Down)[total];
        int idx = 0;
        for (int i = 0; i < ownModCount; i++) seq[idx++] = (ownMods[i], true);
        seq[idx++] = (vk, true);
        if (!mainAlreadyHeld)
            seq[idx++] = (vk, false);
        for (int i = ownModCount - 1; i >= 0; i--) seq[idx++] = (ownMods[i], false);

        int sent = 0;
        if (customSend != null)
        {
            for (int i = 0; i < seq.Length; i++)
            {
                if (!customSend(seq[i].Vk, seq[i].Down)) break;
                sent++;
            }
        }
        else
        {
            var inputs = new Input[seq.Length];
            for (int i = 0; i < seq.Length; i++)
                inputs[i] = MakeInput(seq[i].Vk, seq[i].Down);
            sent = (int)SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
        }

        if (sent == seq.Length)
        {
            Accepted?.Invoke(code, true);
            Accepted?.Invoke(code, false);
            return true;
        }

        // Partial/failed injection (e.g., UIPI): track ONLY newly pressed (non-pre-owned) keys left physically down
        // so Reset()/Dispose() can keep retrying without ever prematurely releasing continuously owned keys in `held`.
        var dangling = new HashSet<int>();
        for (int i = 0; i < sent && i < seq.Length; i++)
        {
            if (seq[i].Down)
            {
                if (!held.Contains(seq[i].Vk))
                    dangling.Add(seq[i].Vk);
            }
            else
            {
                dangling.Remove(seq[i].Vk);
            }
        }
        foreach (int stuckVk in dangling)
        {
            if (!SendSingle(stuckVk, false))
                held.Add(stuckVk);
        }
        return false;
    }

    bool ReleaseUnused(){
        release.Clear();
        foreach(int key in held)if(!wanted.Contains(key))release.Add(key);
        foreach(int key in release)if(SendSingle(key,false)){held.Remove(key);Accepted?.Invoke(key,false);}
        return held.Count==0 || held.IsSubsetOf(wanted);
    }
    internal void DisarmKeysOnly()
    {
        armed = false;
        blocked = 0;
        blockedLeftStick = false;
        blockedRightStick = false;
        blockedCodes.Clear();
        wanted.Clear();
        wantedCombos.Clear();
        latchedCombos.Clear();
    }
    internal void DisarmMouseOnly()
    {
        mouseArmed = false;
        blockedMouseBits = 0;
        blockedMouseMask = 0;
    }
    internal void Disarm()
    {
        DisarmKeysOnly();
        DisarmMouseOnly();
    }
    internal bool ResetKeysOnly()
    {
        DisarmKeysOnly();
        return held.Count == 0 || ReleaseUnused();
    }
    public bool Reset(){
        Disarm();
        return held.Count==0 || ReleaseUnused();
    }
    public void Dispose(){
        for(int i=0;i<3;i++)if(Reset())return;
        Log.Write(L.T("Windows 未接受键盘松开事件","Windows rejected keyboard key-up event"));
    }

    // Win64 INPUT (40 bytes): type(0), padding(4..7), KEYBDINPUT { wVk(8), wScan(10), dwFlags(12), time(16), dwExtraInfo(24) }.
    [StructLayout(LayoutKind.Explicit,Size=40)]
    internal struct Input {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public ushort Key;
        [FieldOffset(10)] public ushort Scan;
        [FieldOffset(12)] public uint Flags;
        [FieldOffset(16)] public uint Time;
        [FieldOffset(24)] public nuint ExtraInfo;
    }
    const uint MapVkToVsc = 0;
    const uint MapVkToVscEx = 4;
    const uint FlagExtendedKey = 0x0001u;
    const uint FlagKeyUp = 0x0002u;

    [DllImport("user32.dll")] static extern uint SendInput(uint count,ref Input input,int size);
    [DllImport("user32.dll")] static extern uint SendInput(uint count,[In] Input[] inputs,int size);
    [DllImport("user32.dll")] static extern uint MapVirtualKeyW(uint uCode,uint uMapType);

    internal static Input MakeInput(int key,bool down){
        uint vscEx = MapVirtualKeyW((uint)key, MapVkToVscEx);
        if (vscEx == 0) vscEx = MapVirtualKeyW((uint)key, MapVkToVsc);
        ushort scan = (ushort)(vscEx & 0xFFu);
        bool vscExtended = (vscEx & 0xFF00u) == 0xE000u;
        bool extended = vscExtended || key is (>=33 and <=40) or 44 or 45 or 46 or 91 or 92 or (>=173 and <=179);
        return new Input{
            Type = 1,
            Key = (ushort)key,
            Scan = scan,
            Flags = (down ? 0u : FlagKeyUp) | (extended ? FlagExtendedKey : 0u)
        };
    }
    static bool Write(int key,bool down){
        var input=MakeInput(key,down);
        return SendInput(1,ref input,Marshal.SizeOf<Input>())==1;
    }
}

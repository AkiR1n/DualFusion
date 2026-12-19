using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace DualFusion;

// One physical press produces one down/up pair, even with several sources per key.
sealed class KeyboardOutput : IDisposable
{
    static readonly Dictionary<int,string> ZhLabels=Names(false);
    static readonly Dictionary<int,string> EnLabels=Names(true);
    public static Dictionary<int,string> Labels=>L.IsEnglish?EnLabels:ZhLabels;
    public static string Label(int vk)=>Labels.TryGetValue(vk,out var s)?s:"";
    static Dictionary<int,string> Names(bool en){
        var names=new Dictionary<int,string>{{0,en?"Unbound":"未绑定"},{1,en?"LMB":"左键"},{2,en?"RMB":"右键"},{4,en?"MMB":"中键"},{32,en?"Space":"空格"},{13,"Enter"},{27,"Esc"},{9,"Tab"},{8,en?"Bksp":"退格"},
            {16,"Shift"},{17,"Ctrl"},{18,"Alt"},{37,"←"},{38,"↑"},{40,"↓"},{39,"→"},
            {36,"Home"},{35,"End"},{33,"PgUp"},{34,"PgDn"},{45,"Ins"},{46,"Del"}};
        for(int k='A';k<='Z';k++)names[k]=((char)k).ToString();
        for(int k='0';k<='9';k++)names[k]=((char)k).ToString();
        for(int i=0;i<12;i++)names[112+i]="F"+(i+1);
        const string punctuation=";=,-./`";
        for(int i=0;i<punctuation.Length;i++)names[186+i]=punctuation[i].ToString();
        names[219]="[";names[220]="\\";names[221]="]";names[222]="'";
        return names;
    }

    readonly Func<int,bool,bool> send;
    internal Action<int,bool>? Accepted;
    readonly HashSet<int> held=new(),wanted=new();
    readonly List<int> release=new();
    int blocked;
    bool armed;
    public KeyboardOutput(Func<int,bool,bool>? writer=null)=>send=writer??Write;
    internal static bool PastThreshold(byte value,int dead)=>value>dead*255/100;
    internal static bool IsMouseKey(int vk)=>vk is 1 or 2 or 4;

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

    public bool Submit(Frame frame,Profile profile,bool allowed)=>Submit(frame,profile,allowed,out _);

    public bool Submit(Frame frame,Profile profile,bool allowed,out byte mouseButtons){
        mouseButtons=0;
        if(!allowed || profile.Mode!=OutputMode.Keyboard)return Reset();
        int bits=frame.Bits;
        if(!PastThreshold(frame.LT,profile.Trigger))bits&=~(1<<14);
        if(!PastThreshold(frame.RT,profile.Trigger))bits&=~(1<<15);
        if(!armed){blocked=bits;armed=true;}
        blocked&=bits;
        bits&=~blocked;
        wanted.Clear();
        while(bits!=0){
            int i=System.Numerics.BitOperations.TrailingZeroCount((uint)bits);
            bits&=bits-1;
            if(i<profile.KeyboardKeys.Length){
                int vk=profile.KeyboardKeys[i];
                if(vk==1)mouseButtons|=1;
                else if(vk==2)mouseButtons|=2;
                else if(vk==4)mouseButtons|=4;
                else if(vk>0)wanted.Add(vk);
            }
        }
        AddStickDigitalKeys(frame.LX,frame.LY,profile.Left,profile.KeyboardLeftStick,wanted);
        AddStickDigitalKeys(frame.RX,frame.RY,profile.Right,profile.KeyboardRightStick,wanted);
        if(!ReleaseUnused())return false;
        foreach(int key in wanted){
            if(held.Contains(key))continue;
            if(!send(key,true)){Reset();return false;}
            held.Add(key);Accepted?.Invoke(key,true);
        }
        return true;
    }

    // Hybrid per-key keyboard/mouse emission while in Virtual Gamepad modes (Xbox / DS4 / DS5 / DSE).
    public bool SubmitHybrid(int activeSourceBits,Profile profile,bool allowed,out byte mouseButtons){
        mouseButtons=0;
        if(!allowed || !profile.HasHybridKeys)return Reset();
        int bits=activeSourceBits;
        if(!armed){blocked=bits;armed=true;}
        blocked&=bits;
        bits&=~blocked;
        wanted.Clear();
        while(bits!=0){
            int i=System.Numerics.BitOperations.TrailingZeroCount((uint)bits);
            bits&=bits-1;
            if(i<profile.HybridKeys.Length){
                int vk=profile.HybridKeys[i];
                if(vk==1)mouseButtons|=1;
                else if(vk==2)mouseButtons|=2;
                else if(vk==4)mouseButtons|=4;
                else if(vk>0)wanted.Add(vk);
            }
        }
        if(!ReleaseUnused())return false;
        foreach(int key in wanted){
            if(held.Contains(key))continue;
            if(!send(key,true)){Reset();return false;}
            held.Add(key);Accepted?.Invoke(key,true);
        }
        return true;
    }
    bool ReleaseUnused(){
        release.Clear();
        foreach(int key in held)if(!wanted.Contains(key))release.Add(key);
        foreach(int key in release)if(send(key,false)){held.Remove(key);Accepted?.Invoke(key,false);}
        return held.Count==0 || held.IsSubsetOf(wanted);
    }
    public bool Reset(){
        armed=false;
        wanted.Clear();
        return held.Count==0 || ReleaseUnused();
    }
    public void Dispose(){
        for(int i=0;i<3;i++)if(Reset())return;
        Log.Write(L.T("Windows 未接受键盘松开事件","Windows rejected keyboard key-up event"));
    }

    // Win64 INPUT contains an aligned union whose largest member is MOUSEINPUT.
    [StructLayout(LayoutKind.Explicit,Size=40)]
    struct Input {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public ushort Key;
        [FieldOffset(16)] public uint Flags;
    }
    [DllImport("user32.dll")] static extern uint SendInput(uint count,ref Input input,int size);
    static bool Write(int key,bool down){
        var input=new Input{Type=1,Key=(ushort)key,Flags=(down?0u:2u) | (key is >=33 and <=40 or 45 or 46?1u:0u)};
        return SendInput(1,ref input,Marshal.SizeOf<Input>())==1;
    }
}

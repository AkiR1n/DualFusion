using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace DualFusion;

// One physical press produces one down/up pair, even with several sources per key.
sealed class KeyboardOutput : IDisposable
{
    public static readonly Dictionary<int,string> Labels=Names();
    static Dictionary<int,string> Names(){
        var names=new Dictionary<int,string>{{0,"未绑定"},{32,"空格"},{13,"Enter"},{27,"Esc"},{9,"Tab"},{8,"退格"},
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
    public bool Submit(Frame frame,Profile profile,bool allowed){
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
            if(i<profile.KeyboardKeys.Length && profile.KeyboardKeys[i]>0)wanted.Add(profile.KeyboardKeys[i]);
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
        Log.Write("Windows 未接受键盘松开事件");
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

using System;
using System.Collections.Generic;

namespace DualFusion;

internal sealed record InputEntry(DateTimeOffset At,DateTimeOffset? Received,DateTimeOffset? Submitted,string Raw,string Mapped,OutputMode Mode)
{
    internal string Time=>Submitted?.ToLocalTime().ToString("HH:mm:ss",System.Globalization.CultureInfo.InvariantCulture)??"—";
}

internal sealed class InputEvents
{
    internal const int Limit=500;
    readonly Queue<InputEntry> queue=new();
    internal readonly List<InputEntry> Entries=new();
    internal long Revision {get;private set;}
    readonly Changes raw=new(),mapped=new();
    OutputMode? mode;
    long mouseAt;
    DateTimeOffset timestamp;
    DateTimeOffset? received,submitted;
    internal const int ArchiveLimit=10000;
    readonly Queue<InputEntry> archive=new();
    long dropped;
    internal (InputEntry[] Rows,long Dropped) Snapshot(){
        lock(queue)return (archive.ToArray(),dropped);
    }
    static readonly string[] Xbox=["X","A","B","Y","↑","↓","←","→","Back","Start","LB","RB","LS","RS","LT","RT","Guide"];
    static void Append(ref string? text,string item)=>text=text==null?item:text+" · "+item;

    // Source indices match the physical positions in Frame. Use the submitted
    // buttons, including remaps, and only the extra bits the device forwards.
    static readonly int[] Masks=[0x4000,0x1000,0x2000,0x8000,1,2,4,8,32,16,256,512,64,128,0,0,1024];
    internal static Frame Project(Frame f,Operation status){
        var o=status.Sent;
        int bits=0;
        for(int i=0;i<Masks.Length;i++)if((o.Buttons&Masks[i])!=0)bits|=1<<i;
        if(o.LT>0)bits|=1<<14;
        if(o.RT>0)bits|=1<<15;
        if(status.Mode!=OutputMode.XInput){
            if((bits&48)==48)bits&=~48;
            if((bits&192)==192)bits&=~192;
            if(status.Touch)bits|=1<<17;
        }
        if(f.Full && status.Mode is (OutputMode.DSE or OutputMode.DS5)){
            bits|=f.Bits&(status.Mode==OutputMode.DSE?0x7c0000:0x40000);
        }else f=f with{Finger=-1,Finger2=-1};
        return f with{Bits=bits,LX=SonyReport.Axis(o.LX),LY=SonyReport.Axis(-o.LY),
            RX=SonyReport.Axis(o.RX),RY=SonyReport.Axis(-o.RY),LT=o.LT,RT=o.RT};
    }

    sealed class Changes
    {
        readonly long[] down=new long[Profile.Sources.Length];
        Frame? last;
        int lx,ly,rx,ry,lt,rt;
        long lastAxis;
        public void Reset(){last=null;lx=ly=rx=ry=128;lt=rt=0;lastAxis=-100;}
        public string? Read(Frame f,long tick,bool xbox,Output sent=default,bool mouse=false){
            string? text=null;
            var prev=last.GetValueOrDefault();
            int diff=f.Bits^prev.Bits;
            var sources=Profile.Sources;
            for(int i=0;diff!=0 && i<down.Length;i++,diff>>=1){
                if((diff&1)==0)continue;
                string key=xbox && i<Xbox.Length?Xbox[i]:i==17?L.T("触控板","Touchpad"):sources[i];
                if(f.Held(i)){
                    down[i]=tick;
                    Append(ref text,key+L.T(" 按下"," down"));
                }else Append(ref text,key+L.T(" 松开 "," up ")+(tick-down[i])+" ms");
            }
            void Touch(int id,int x,int y,Frame? other,bool start){
                if(id<0 || id==other?.Finger || id==other?.Finger2)return;
                Append(ref text,L.F("触点 {0} {1} ({2}, {3})","Touch {0} {1} ({2}, {3})",id,start?L.T("触摸","down"):L.T("抬起","up"),x,y));
            }
            if(last!=null){
                Touch(prev.Finger,prev.TouchX,prev.TouchY,f,false);
                Touch(prev.Finger2,prev.TouchX2,prev.TouchY2,f,false);
            }
            Touch(f.Finger,f.TouchX,f.TouchY,last,true);
            Touch(f.Finger2,f.TouchX2,f.TouchY2,last,true);
            bool sample=tick-lastAxis>=80;
            bool changed=false;
            if(mouse && last!=null){
                if(f.Finger>=0 && f.Finger==prev.Finger && (f.TouchX!=prev.TouchX || f.TouchY!=prev.TouchY))
                    Append(ref text,L.F("触点 {0} 移动 ({1}, {2})","Touch {0} move ({1}, {2})",f.Finger,f.TouchX,f.TouchY));
                else if(f.Finger2>=0 && f.Finger2==prev.Finger2 && (f.TouchX2!=prev.TouchX2 || f.TouchY2!=prev.TouchY2))
                    Append(ref text,L.F("触点 {0} 移动 ({1}, {2})","Touch {0} move ({1}, {2})",f.Finger2,f.TouchX2,f.TouchY2));
                else if(Math.Abs((int)f.Pitch)>=12 || Math.Abs((int)f.Yaw)>=12)
                    Append(ref text,L.F("陀螺仪 ({0}, {1})","Gyro ({0}, {1})",f.Pitch,f.Yaw));
            }
            void Stick(string name,int x,int y,ref int a,ref int b,int sx,int sy){
                int d=(x-128)*(x-128)+(y-128)*(y-128);
                bool idle=a==128 && b==128;
                if(idle && d<16*16)return;
                if(!idle && d<=8*8){
                    a=b=128;Append(ref text,name+L.T(" 回中"," centered"));
                }else if(idle || sample && Math.Abs(a-x)+Math.Abs(b-y)>=12){
                    a=x;b=y;Append(ref text,xbox?$"{name} ({sx}, {sy})":$"{name} ({x}, {y})");changed=true;
                }
            }
            void Trigger(string name,int value,ref int old){
                if(value==0){old=0;return;}
                if(old==0 || value==255 && old!=255 || sample && Math.Abs(value-old)>=12){
                    if(old!=0)Append(ref text,$"{name} {value*100/255}%");
                    else {
                        string downTag=L.T(" 按下"," down");
                        text=text?.Replace(name+downTag,name+downTag+" "+value*100/255+"%");
                    }
                    old=value;changed=true;
                }
            }
            Stick(L.T("左摇杆","L-Stick"),f.LX,f.LY,ref lx,ref ly,sent.LX,sent.LY);Stick(L.T("右摇杆","R-Stick"),f.RX,f.RY,ref rx,ref ry,sent.RX,sent.RY);
            Trigger(xbox?"LT":"L2",f.LT,ref lt);Trigger(xbox?"RT":"R2",f.RT,ref rt);
            if(changed)lastAxis=tick;
            last=f;return text;
        }
    }
    void Add(string left,string right,OutputMode output,bool sent=false){
        var item=new InputEntry(timestamp,received,sent?submitted:null,left,right,output);
        if(queue.Count==Limit)queue.Dequeue();
        queue.Enqueue(item);
        if(archive.Count==ArchiveLimit){archive.Dequeue();dropped++;}
        archive.Enqueue(item);
    }
    public void Push(Operation op)=>Record(op,Environment.TickCount64,DateTimeOffset.UtcNow);
    internal void Record(Operation op,long tick,DateTimeOffset? time=null){
        lock(queue){
            timestamp=time??new DateTimeOffset(DateTime.Today.AddMilliseconds(tick));
            received=op.Raw==null?null:op.Received==default?timestamp:op.Received;
            submitted=op.Submitted==default?timestamp:op.Submitted;
            if(op.Raw is not Frame f){
                if(op.Keys!=null){Add("—",op.Keys,op.Mode,true);return;}
                if(mode!=null)Add(L.T("采集结束","Capture ended"),"—",mode.Value);
                mode=null;return;
            }
            if(mode!=op.Mode){
                if(mode==null)raw.Reset();
                mapped.Reset();mode=op.Mode;mouseAt=tick-80;
                Add(f.BT?L.T("蓝牙","Bluetooth"):"USB",op.Mode==OutputMode.Direct?L.T("输出未就绪","Not ready"):op.Mode==OutputMode.Keyboard?L.T("键盘","Keyboard"):op.Mode.ToString(),op.Mode);
            }
            bool moving=op.Sent.DX!=0 || op.Sent.DY!=0;
            bool sampleMouse=moving && tick-mouseAt>=80;
            if(!moving)mouseAt=tick-80;
            var left=raw.Read(f,tick,false,mouse:sampleMouse);
            string? right=op.Mode switch {
                OutputMode.Direct=>null,
                OutputMode.Keyboard=>op.Keys,
                _=>mapped.Read(Project(f,op),tick,op.Mode==OutputMode.XInput,op.Sent)
            };
            if(op.Shortcut)Append(ref right,L.T("请求打开 Game Bar","Open Game Bar"));
            if(sampleMouse || moving && (left!=null || right!=null)){
                Append(ref right,L.F("鼠标 Δ({0}, {1})","Mouse Δ({0}, {1})",op.Sent.DX,op.Sent.DY));mouseAt=tick;
            }
            if(left==null && right==null)return;
            if(right!=null && op.HoldStarted!=0){
                var sources=Profile.Sources;
                for(int i=0;i<sources.Length;i++)
                    if((op.HoldStarted&(1<<i))!=0)Append(ref left,sources[i]+L.T(" 长按"," hold"));
            }
            Add(left??"—",right??(op.Waiting?L.T("等待前台","Waiting for focus"):op.Mode==OutputMode.Direct?L.T("输出未就绪","Not ready"):"—"),op.Mode,right!=null);
        }
    }
    // The UI owns the history. Only swap pending rows under the input thread's lock.
    internal void Drain(){
        InputEntry[] batch;
        lock(queue){
            if(queue.Count==0)return;
            batch=queue.ToArray();queue.Clear();
        }
        int overflow=Entries.Count+batch.Length-Limit;
        if(overflow>0)Entries.RemoveRange(0,overflow);
        Entries.AddRange(batch);Revision++;
    }
    internal void Clear(bool reset=false){
        lock(queue){queue.Clear();archive.Clear();dropped=0;if(reset)mode=null;}
        Entries.Clear();Revision++;
    }
}

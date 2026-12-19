using System;
using System.IO;
using System.Diagnostics;
using System.Security.Principal;
using System.Threading;
using Microsoft.Win32;
using Nefarius.ViGEm.Client;
using Nefarius.ViGEm.Client.Targets;
using HIDMaestro;

namespace DualFusion;

static class SonyReport
{
    // XInput uses signed Y-up axes, Sony uses unsigned Y-down axes.
    public static byte Axis(int n)=>(byte)Math.Clamp((n+32768)>>8,0,255);
    public static ushort Buttons(Output o)
    {
        int x=o.Buttons;
        int h=(x&12)==12?0:x&12,v=(x&3)==3?0:x&3;
        int hat=(h|v) switch {1=>0,9=>1,8=>2,10=>3,2=>4,6=>5,4=>6,5=>7,_=>8};
        return (ushort)(hat | ((x&0x4000)>>10) | ((x&0x3000)>>7) | ((x&0x8000)>>8)
            | (x&0x300) | (o.LT>0?0x400:0) | (o.RT>0?0x800:0)
            | ((x&32)<<7) | ((x&16)<<9) | ((x&192)<<8));
    }
    public static byte Special(Output o,bool touch)=>(byte)(((o.Buttons>>10)&1)|(touch?2:0));
    public static void Pack(Span<byte> data,Output o,ReadOnlySpan<byte> raw,bool edge,byte sequence,bool touch)
    {
        // Strip the Bluetooth transport byte and CRC. USB and enhanced BT share the common body.
        bool full=raw.Length==64 || (raw.Length==78 && raw[0]==0x31);
        if(full)raw.Slice(raw[0]==0x31?2:1,63).CopyTo(data);
        else {data.Clear();data[32]=data[36]=128;data[52]=0x20;}
        data[0]=Axis(o.LX);data[1]=Axis(-o.LY);data[2]=Axis(o.RX);data[3]=Axis(-o.RY);
        data[4]=o.LT;data[5]=o.RT;data[6]=sequence;
        ushort b=Buttons(o);
        data[7]=(byte)b;data[8]=(byte)(b>>8);
        data[9]=(byte)(Special(o,touch)|(data[9]&(edge?0xf4:4)));
        data[10]=0;
    }
}

sealed class DualShock : ITarget
{
    readonly ViGEmClient client=new();
    readonly IDualShock4Controller pad;
    volatile int motors;
    public int Motors=>motors;
    readonly Thread feedback;
    volatile bool closing;
    void Feedback(){
        try{
            while(!closing){
                var bytes=pad.AwaitRawOutputReport(100,out bool timedOut);
                if(timedOut)continue;
                var report=bytes as byte[] ?? System.Linq.Enumerable.ToArray(bytes);
                // ViGEm DS4 USB output report 0x05 has small / large motors at offsets 4 / 5.
                if(report.Length>=6 && report[0]==5 && (report[1]&1)!=0)motors=(report[5]<<8)|report[4];
            }
        }catch(Exception e){if(!closing)Log.Write("DS4 反馈："+e.Message);}
    }
    public DualShock(){
        try{
            pad=client.CreateDualShock4Controller();
            pad.AutoSubmitReport=false;
            pad.Connect();
            Submit(default);
            feedback=new Thread(Feedback){IsBackground=true,Name="DS4 feedback"};
            feedback.Start();
        }catch{client.Dispose();throw;}
    }
    public void Submit(Output o,ReadOnlySpan<byte> raw=default,bool touch=false){
        pad.LeftThumbX=SonyReport.Axis(o.LX);pad.LeftThumbY=SonyReport.Axis(-o.LY);
        pad.RightThumbX=SonyReport.Axis(o.RX);pad.RightThumbY=SonyReport.Axis(-o.RY);
        pad.LeftTrigger=o.LT;pad.RightTrigger=o.RT;
        pad.SetButtonsFull(SonyReport.Buttons(o));
        pad.SetSpecialButtonsFull(SonyReport.Special(o,touch));
        pad.SubmitReport();
    }
    public void Dispose(){
        closing=true;
        feedback.Join();
        try{try{Submit(default);}finally{pad.Disconnect();}}finally{client.Dispose();}
    }
}

sealed class VirtualSense : ITarget
{
    readonly HMContext context;
    readonly HMController pad;
    readonly bool edge;
    readonly bool composite;
    byte sequence;
    volatile int motors;
    public int Motors=>motors;
    public bool IsComposite => composite;
    public HMUsbAudio? UsbAudio => composite ? pad.UsbAudio : null;
    public event Action<byte[]>? FullOutputReceived;

    public static bool Elevated {
        get {using var id=WindowsIdentity.GetCurrent();return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);}
    }
    public static bool IsUsbipAvailable()
    {
        try { using var ctx = new HMContext(); return ctx.IsUsbipBackendAvailable; }
        catch { return false; }
    }
    public static void InstallUsbip(Action<string>? progress = null)
    {
        if (!Elevated) throw new IOException(L.T("安装无线触觉驱动（USB/IP）需要管理员权限。", "Installing the wireless haptics driver (USB/IP) requires Administrator privileges."));
        using var ctx = new HMContext();
        ctx.InstallUsbipBackend(progress ?? (_ => { }));
    }
    public static HMProfile Persona(HMContext context,bool edge,bool composite=false){
        string id = composite
            ? (edge ? "dualsense-edge-composite" : "dualsense-composite")
            : (edge ? "dualsense-edge" : "dualsense");
        var profile=context.GetProfile(id);
        if(profile==null || profile.VendorId!=0x054c || profile.ProductId!=(edge?0x0df2:0x0ce6))
            throw new IOException(L.T("HIDMaestro 设备描述不匹配","HIDMaestro device profile mismatch"));
        return profile;
    }
    public VirtualSense(bool edge,bool composite=false){
        if(!Elevated)throw new IOException(L.T("DS5 / DSE 需要管理员权限，首次使用请在驱动页安装驱动。","DS5 / DSE requires Administrator privileges. Install HIDMaestro in Settings → Drivers first."));
        this.edge=edge;
        this.composite=composite;
        context=new();
        try{
            if(composite){
                if(!context.IsUsbipBackendAvailable)
                    throw new IOException(L.T("蓝牙完整触觉/音频需要安装 USB/IP 驱动，请在「设置 → 驱动」一键安装。","Bluetooth full haptics/audio requires the USB/IP driver. Install it in Settings → Drivers."));
            }else if(!context.IsDriverInstalled){
                throw new IOException(L.T("请在驱动页安装 HIDMaestro 驱动。","Please install the HIDMaestro driver in Settings → Drivers."));
            }
            context.LoadDefaultProfiles();
            pad=context.CreateController(Persona(context,edge,composite));
            pad.OutputReceived+=(_,packet)=>{
                if(packet.ReportId!=2 || packet.Source!=HMOutputSource.HidOutput)return;
                var body=packet.Data.Span;
                if(body.Length>=48 && body[0]==2)body=body[1..];
                if(body.Length>=4 && (body[0]&1)!=0)motors=(body[3]<<8)|body[2];
                if(composite && body.Length>=47){
                    var cb = FullOutputReceived;
                    if(cb != null){
                        var copy = new byte[47];
                        body[..47].CopyTo(copy);
                        cb(copy);
                    }
                }
            };
            Submit(default);
        }catch{context.Dispose();throw;}
    }
    public void Submit(Output o,ReadOnlySpan<byte> raw=default,bool touch=false){
        Span<byte> data=stackalloc byte[63];
        SonyReport.Pack(data,o,raw,edge,sequence++,touch);
        pad.SubmitRawReport(data);
    }
    public void Dispose(){
        try{Submit(default);}finally{context.Dispose();}
    }
}

sealed class GuideSwitch
{
    bool held;
    public static bool NeedsShortcut(GuideMethod method,bool? enabled)=>
        method==GuideMethod.GameBar || (method==GuideMethod.Auto && enabled==false);
    // Suppress only Guide. Keep simultaneous buttons, axes and triggers intact.
    public static Output Report(Output mapped,GuideMethod method)=>
        method is GuideMethod.Disabled or GuideMethod.GameBar?mapped with{Buttons=(ushort)(mapped.Buttons&~0x400)}:mapped;
    // The two center values of an 8-bit stick straddle 127.5. Keep both neutral.
    public static Profile Navigation()=>new(){Mode=OutputMode.XInput,Left=1,Right=1,Trigger=0};
    public static bool? SystemEnabled(){
        try{
            return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\GameBar",
                "UseNexusForGameBarEnabled",null) is int n?n!=0:null;
        }catch(Exception){return null;}
    }
    public bool Pressed(Output mapped,GuideMethod method){
        bool rising=Rising(mapped);
        return method!=GuideMethod.Disabled && rising;
    }
    public bool Rising(Output o){
        bool was=held;
        held=(o.Buttons&0x400)!=0;
        return held && !was;
    }
    public static void Open(){
        ThreadPool.QueueUserWorkItem(_=>{
            try{using var launched=Process.Start(new ProcessStartInfo("ms-gamebar:"){UseShellExecute=true});}
            catch(Exception e){Log.Write("Game Bar: "+e.Message);}
        });
    }
}

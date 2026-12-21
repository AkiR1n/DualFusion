using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace DualFusion;

// Created on the UI thread. No window, mutable profile or engine reference leaves it.
internal sealed record DebugReport(Status Status,Profile Active,int ActiveIndex,int EditingIndex,
    bool Paused,bool Manage,bool Auto,bool KeepRunning,bool? AlwaysAdmin,bool GameBar,
    TriggerPair Triggers,string Theme,double Scale,string? SettingsJson,InputEntry[]? Operations,long Dropped)
{
    static readonly JsonSerializerOptions Json=new(Settings.Format){
        IgnoreReadOnlyProperties=false,
        Converters={new JsonStringEnumConverter()}};
    static readonly JsonSerializerOptions Line=new(Json){WriteIndented=false};
    internal static string Version=>System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(CoreRuntime).Assembly)?.InformationalVersion.Split('+')[0]??typeof(CoreRuntime).Assembly.GetName().Version!.ToString(3);
    static string WindowsBuild(){
        var version=Environment.OSVersion.Version;
        var name=version.Build>=22000?"Windows 11":"Windows 10";
        try{
            using var key=Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            return $"{name} {key?.GetValue("DisplayVersion")} ({version.Build}.{key?.GetValue("UBR")})";
        }catch{return $"{name} ({version})";}
    }
    static string Flag(bool? v)=>v==null?L.T("未知","Unknown"):v.Value?L.T("开","On"):L.T("关","Off");
    string Link=>!Status.Connected?L.T("未连接","Disconnected"):(Status.Raw is Frame f?f.BT:Status.ProbedBluetooth)?L.T("蓝牙","Bluetooth"):"USB";
    string Actual=>Paused?L.T("已暂停","Paused"):Status.Released?L.T("直连","Direct"):Status.Raw==null?L.T("未连接","Disconnected"):
        Status.Mode==OutputMode.Direct?L.T("输出未就绪","Not ready"):Status.Mode.ToString();
    internal string Summary(string[] components){
        var raw=Status.Raw;
        var pad=raw==null?(Status.Connected?$"{Status.Model} / {Link} / {L.T("直连","Direct")}{(Status.Rate>0?$" / {Status.Rate} Hz":"")}":Link):$"{Status.Model} / {Link} / {(raw.Value.Full?L.T("完整报告","Full Report"):L.T("基础报告","Basic Report"))} / {Status.Rate} Hz";
        var names=Components.Names;
        string Driver(int i)=>names[i].Name+" "+components[i];
        return string.Join("\n",L.IsEnglish?new[]{
            $"### DualFusion {Version}",
            $"- System: {WindowsBuild()} / {RuntimeInformation.OSArchitecture} / {CultureInfo.CurrentUICulture.Name} / Scale {Scale:P0}",
            $"- Runtime: .NET {Environment.Version} / WinUI {components[8]} / {(VirtualSense.Elevated?"Admin":"Standard")}",
            $"- Controller: {pad}",
            $"- Output: {Active.ModeName} → {Actual} / {(ActiveIndex>0?"Game Profile":"Global Profile")} / Auto-switch {Flag(Auto)}",
            $"- Cloaking: Global {Flag(Manage)} / Active {Flag(Status.Managed)} / Exclusive {Flag(Active.Exclusive)}",
            $"- Drivers: {Driver(0)} / {Driver(1)} / {Driver(2)}",
            $"- Mapping: DZ L {Active.Left}% R {Active.Right}% Trig {Active.Trigger}% / Curve {Active.Curve}% / TouchMouse {Flag(Active.TouchMouse)} / Gyro {Flag(Active.Gyro!=0)}",
            $"- Adaptive Triggers: {(Triggers.Enabled?"Global Override":Active.TriggerEffects?.Enabled==true?"Profile":Active.Resistance>0?"Constant":"Off")} / Game Bar {Flag(GameBar)} / Warning {Flag(Status.Warning.Length!=0)}"
        }:new[]{
            $"### DualFusion {Version}",
            $"- 系统　{WindowsBuild()} / {RuntimeInformation.OSArchitecture} / {CultureInfo.CurrentUICulture.Name} / 缩放 {Scale:P0}",
            $"- 运行环境　.NET {Environment.Version} / WinUI {components[8]} / {(VirtualSense.Elevated?"管理员":"标准权限")}",
            $"- 手柄　{pad}",
            $"- 输出　{Active.ModeName} → {Actual} / {(ActiveIndex>0?"应用方案":"全局方案")} / 自动切换 {Flag(Auto)}",
            $"- 接管　全局 {Flag(Manage)} / 当前 {Flag(Status.Managed)} / 请求独占 {Flag(Active.Exclusive)}",
            $"- 驱动　{Driver(0)} / {Driver(1)} / {Driver(2)}",
            $"- 映射　死区 L {Active.Left}% R {Active.Right}% 扳机 {Active.Trigger}% / 曲线 {Active.Curve}% / 触控鼠标 {Flag(Active.TouchMouse)} / 体感 {Flag(Active.Gyro!=0)}",
            $"- 自适应扳机　{(Triggers.Enabled?"全局覆盖":Active.TriggerEffects?.Enabled==true?"当前方案":Active.Resistance>0?"固定阻力":"关闭")} / Game Bar 接管 {Flag(GameBar)} / 警告 {Flag(Status.Warning.Length!=0)}"
        });
    }
    internal static string SettingsSnapshot(App app){
        var look=app.Look;
        return JsonSerializer.Serialize(new{
            app.Config.Auto,app.Config.KeepRunning,app.General,app.StartAtLogin,app.Updates,app.AlwaysAdmin,app.Manage,app.Triggers,
            Theme=new{look.Font,look.Palette,look.Custom,look.FollowSystem,look.Transparency,look.Frost,
                look.PointerLight,look.AutoDim,look.Dim,HasPicture=look.Picture.Length!=0},
            Profiles=app.Config.Profiles.Select((p,i)=>new{Index=i,Options=p with{Exe="",Name=""}}),
            Profile.Sources,Profile.Targets,Keyboard=KeyboardOutput.Labels
        },Json);
    }
    static object SystemInfo(){
        using var process=Process.GetCurrentProcess();
        return new{
            Version,Windows=WindowsBuild(),OS=RuntimeInformation.OSArchitecture,Process=RuntimeInformation.ProcessArchitecture,
            Runtime=RuntimeInformation.FrameworkDescription,Language=CultureInfo.CurrentUICulture.Name,
            Culture=CultureInfo.CurrentCulture.Name,LogicalProcessors=Environment.ProcessorCount,
            MemoryAvailableToGC=GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,ManagedBytes=GC.GetTotalMemory(false),
            process.WorkingSet64,process.PrivateMemorySize64,process.HandleCount,
            UptimeSeconds=(long)(DateTime.UtcNow-process.StartTime.ToUniversalTime()).TotalSeconds,
            Elevated=VirtualSense.Elevated,GuideButton=GuideSwitch.SystemEnabled()
        };
    }
    static object Devices(bool original){
        var devices=new List<object>();
        var errors=new List<string>();
        var containerAliases=new Dictionary<Guid,string>();
        string? AliasFor(Guid? g){
            if(g is not Guid id || id==Guid.Empty)return null;
            if(!containerAliases.TryGetValue(id,out var alias)){
                alias="C"+(containerAliases.Count+1);
                containerAliases[id]=alias;
            }
            return alias;
        }
        int? xbox=null;
        string? audio=null;
        try{xbox=Native.Count();}catch(Exception e){errors.Add("XInput "+e.GetType().Name);}
        try{audio=AudioScope.Describe();}catch(Exception e){errors.Add("Audio "+e.GetType().Name);}
        try{
            foreach(var d in HidSharp.DeviceList.Local.GetHidDevices(0x054c)){
                try{
                    if(d.ProductID is not (0x0ce6 or 0x0df2 or 0x05c4 or 0x09cc))continue;
                    string id=Takeover.DeviceId(d.DevicePath);
                    devices.Add(new{Vendor="054C",Product=d.ProductID.ToString("X4"),
                        InputBytes=d.GetMaxInputReportLength(),OutputBytes=d.GetMaxOutputReportLength(),
                        PhysicalBusDetected=Reports.IsPhysical(d.DevicePath),HidHideAttached=Reports.FilterAttached(id),
                        ContainerAlias=AliasFor(AudioGuard.TryReadContainerGuidFromRegistry(id))});
                }catch(Exception e){errors.Add("HID "+e.GetType().Name);}
            }
        }catch(Exception e){errors.Add("Enumeration "+e.GetType().Name);}
        object[] audioEndpoints=[];
        try{audioEndpoints=AudioGuard.DescribeEndpointsForDiagnostics(AliasFor,includeRawNames:original);}catch(Exception e){errors.Add("AudioEndpoints "+e.GetType().Name);}
        return new{SonyInterfaces=devices,XInputSlotsUsed=xbox,ControllerAudio=audio,AudioEndpoints=audioEndpoints,Errors=errors};
    }
    static readonly Regex Sensitive=new(
        @"(?i)(?:[A-Z]:[\\/]|\\\\|(?:HID|USB|BTHENUM|BTHLEDEVICE)[\\#]|file:///)[^\r\n]*|(?:[0-9a-f]{2}[:-]){5}[0-9a-f]{2}|\b[\w.-]+@[\w.-]+\.\w+\b|\b(?:\d{1,3}\.){3}\d{1,3}\b",
        RegexOptions.CultureInvariant|RegexOptions.NonBacktracking,TimeSpan.FromSeconds(2));
    internal static string Mask(string text){
        string tag=L.T("[已隐藏]","[REDACTED]");
        string masked=Sensitive.Replace(text,tag);
        foreach(string token in new[]{Environment.UserName,Environment.MachineName})
            if(token.Length>1)masked=masked.Replace(token,tag,StringComparison.OrdinalIgnoreCase);
        return masked;
    }
    internal string Export(string folder,string? source,bool original){
        var stamp=DateTimeOffset.Now;
        string name=$"DualFusion-{Version}-{stamp:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
        string file=Path.Combine(folder,name+".zip"),temp=file+".partial";
        using(var stream=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
            try{
                using var zip=new ZipArchive(stream,ZipArchiveMode.Create,true);
                void Add(string entry,string body){
                    using var writer=new StreamWriter(zip.CreateEntry(entry).Open(),new UTF8Encoding(false));
                    writer.Write(body);
                }
                void Data(string entry,object value)=>Add(entry,JsonSerializer.Serialize(value,Json));
                var components=Components.Read();
                Add("environment.md",Summary(components));
                Data("system.json",SystemInfo());
                Data("components.json",components.Select((value,i)=>new{
                    Components.Names[i].Name,Components.Names[i].Feature,State=value}));
                Data("devices.json",Devices(original));
                var f=Status.Raw;
                bool effBt=f?.BT??Status.ProbedBluetooth;
                Data("status.json",new{
                    Status.Model,Connection=Link,Status.Rate,FullReport=f?.Full,Battery=f?.Battery,Charging=f?.Charging,
                    Paused,Manage,Status.Managed,Status.Released,Requested=Active.ModeFor(effBt),UsbMode=Active.Mode,BluetoothMode=Active.BluetoothMode,Actual,ActiveIndex,EditingIndex,
                    GameBar,Auto,KeepRunning,AlwaysAdmin,Theme,Scale,Note=Mask(Status.Note),Warning=Mask(Status.Warning)});
                Add("settings.json",SettingsJson!);
                var logs=new Dictionary<string,string>();
                foreach(string log in new[]{"helper.log","helper.log.old","setup.log","setup.log.old"}){
                    if(source==null){logs[log]="test";continue;}
                    string body;
                    try{
                        using var input=File.Open(Path.Combine(source,log),FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
                        using var reader=new StreamReader(input);
                        body=reader.ReadToEnd();
                        if(!original)body=Mask(body);
                    }catch(FileNotFoundException){logs[log]="absent";continue;}
                    catch(Exception e) when(e is IOException or UnauthorizedAccessException or RegexMatchTimeoutException){
                        logs[log]=e.GetType().Name;continue;
                    }
                    Add("logs/"+log,body);logs[log]="included";
                }
                if(Operations!=null){
                    using var writer=new StreamWriter(zip.CreateEntry("logs/operations.log").Open());
                    foreach(var row in Operations)writer.WriteLine(JsonSerializer.Serialize(new{row.At,row.Received,row.Submitted,row.Mode,row.Raw,row.Mapped},Line));
                }
                Data("manifest.json",new{Format=1,Version,Created=stamp,OriginalLogs=original,Logs=logs,
                    OperationCount=Operations?.Length,Discarded=Operations==null?(long?)null:Dropped});
                Add("README.txt",L.IsEnglish
                    ? "Please review the contents before sharing. environment.md can be pasted directly into a GitHub Issue.\n"
                      +"settings.json lists profiles by index (0 = Global). Profile names, app paths, and wallpaper paths are removed. status.json records active and editing indices.\n"
                      +"manifest.json lists included/missing logs and discarded event counts.\n"
                      +"operations.log contains one JSON object per line (ISO 8601 timestamps).\n"
                      +(original?"WARNING: Contains unredacted raw logs with personal paths/identifiers. Do not share publicly.":"Common paths, device IDs, and usernames have been redacted; please still review before uploading.")
                    : "请先检查内容再分享。environment.md 可直接粘贴到 GitHub Issue。\n"+
                      "settings.json 按序号列出方案，0 为全局。已移除方案名称、应用及背景路径。status.json 记录当前生效和编辑中的方案编号。\n"+
                      "manifest.json 列出日志、缺失项和已淘汰条数。helper 为程序日志，setup 为安装日志，.old 为上一轮。\n"+
                      "operations.log 每行一条 JSON。At 为记录时间，Received 为读到报告的时间，Submitted 为输出提交时间，无输出时为空。ISO 8601 带时区。连续移动为采样记录。软件无法确认游戏何时收到输入。\n"+
                      (original?"含未遮盖的原始日志，可能泄露个人信息，请勿直接公开。":"日志已尝试遮盖常见路径、设备标识及用户名，上传前仍需人工检查。"));
            }catch{stream.Dispose();File.Delete(temp);throw;}
        }
        try{File.Move(temp,file);return file;}
        catch{File.Delete(temp);throw;}
    }
}

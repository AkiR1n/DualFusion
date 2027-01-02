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
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace DualFusion;

// Created on the UI thread. No window, mutable profile or engine reference leaves it.
internal sealed record DebugReport(Status Status,Profile Active,int ActiveIndex,int EditingIndex,
    bool Paused,bool Manage,bool Auto,bool KeepRunning,bool? AlwaysAdmin,bool GameBar,
    TriggerPair Triggers,string Theme,double Scale,string? SettingsJson,InputEntry[]? Operations,long Dropped,
    BtDebugSnapshot BtDebug=default,bool UsbAudioBridgeActive=false,
    bool BtAntiSniffEnabled=true,long BtKeepAliveSent=0,long BtEnhancedRetries=0,int ForegroundTrackedHandles=0)
{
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
    static string ReadUsbipFilterState(){
        try{
            using var key=Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\usbip2_filter");
            if(key==null)return L.T("未安装","Absent");
            int start=key.GetValue("Start") is int v?v:-1;
            return start switch{
                0 or 1 or 2 or 3 => L.T("已注册","Registered"),
                4 => L.T("已禁用","Disabled"),
                _ => L.T("未知","Unknown")
            };
        }catch{return L.T("未知","Unknown");}
    }
    static string ReadOverclockBrief(){
        try{
            var oc=Overclock.Inspect();
            if(oc.DualSenseEdgeFound && !oc.DualSenseUsbFound)return "Edge 1000Hz";
            if(oc.FilterEnabled)return oc.ConfiguredInterval>0?$"1000Hz (bInterval={oc.ConfiguredInterval})":"1000Hz";
            return oc.ServiceInstalled?L.T("250Hz (已装 hidusbf)","250Hz (hidusbf installed)"):"250Hz";
        }catch{return L.T("未知","Unknown");}
    }
    internal string Summary(string[] components, DebugSystemInfo? preSampledSystem = null){
        var raw=Status.Raw;
        var pad=raw==null?(Status.Connected?$"{Status.Model} / {Link} / {L.T("直连","Direct")}{(Status.Rate>0?$" / {Status.Rate} Hz":"")}":Link):$"{Status.Model} / {Link} / {(raw.Value.Full?L.T("完整报告","Full Report"):L.T("基础报告","Basic Report"))} / {Status.Rate} Hz";
        var names=Components.Names;
        string Driver(int i)=>names[i].Name+" "+components[i];
        string gipState=Status.XboxOneGipActive?L.T("Xbox One GIP 运行中","Xbox One GIP Active")
            :Status.XboxOneGipFallback?L.T("GIP 回退 Xbox 360","GIP Fallback (Xbox 360)")
            :Active.XboxImpulseTriggers?L.T("GIP 已启用(待生效)","GIP Enabled (Pending)")
            :L.T("关闭","Off");
        string btRadio=App.Testing?"Test BT":BluetoothProbe.GetPrimaryRadioName();
        string usbipFilter=App.Testing?"Registered":ReadUsbipFilterState();
        string ocBrief=App.Testing?"250Hz":ReadOverclockBrief();
        string btLine=BtDebug.Active
            ? (L.IsEnglish
                ? $"- BT Audio/Haptics: Opus {(BtDebug.IsOpusAvailable?"ON":"OFF")} / {(BtDebug.AsyncWritePoolActive?"Async4":"Sync")} / Route {Active.BtAudio} / Mic {Flag(Active.AllowBtMic)} / 0x39 {BtDebug.Packets39} / Ring {BtDebug.RingLevelMs}ms / UR {BtDebug.AudioUnderruns} / Trim {BtDebug.AudioTrims} / Drop {BtDebug.WriteDrops} / Err {BtDebug.WriteErrors}"
                : $"- 蓝牙音频/触觉　Opus {(BtDebug.IsOpusAvailable?"开":"关")} / {(BtDebug.AsyncWritePoolActive?"Async4":"Sync")} / 路由 {(Active.BtAudio==BtAudioRoute.Headphone?"3.5mm耳机":"手柄扬声器")} / 无线麦 {Flag(Active.AllowBtMic)} / 0x39 {BtDebug.Packets39} / 缓冲 {BtDebug.RingLevelMs}ms / 欠载 {BtDebug.AudioUnderruns} / 裁剪 {BtDebug.AudioTrims} / 丢包 {BtDebug.WriteDrops} / 错误 {BtDebug.WriteErrors}")
            : "";
        bool effBt=Status.Raw is Frame fbt?fbt.BT:Status.ProbedBluetooth;
        bool? effFull=Status.Raw is Frame fFull?fFull.Full:(Status.PassiveReportKnown?Status.PassiveFull:(bool?)null);
        var btPollIssue=BtPollingAdvisor.Evaluate(Status.Connected,effBt,Status.Rate,effFull,Status.Released);
        string reportTagZh=effFull switch{true=>"0x31 完整",false=>"0x01 基础",null=>"待识别"};
        string reportTagEn=effFull switch{true=>"0x31 Full",false=>"0x01 Basic",null=>"Pending"};
        string btPollLine=effBt && Status.Connected
            ? (L.IsEnglish
                ? $"- BT Polling: {Status.Rate} Hz / Report {reportTagEn} / Anti-Sniff {Flag(BtAntiSniffEnabled)} (KA {BtKeepAliveSent}, 0x05 retries {BtEnhancedRetries}){(btPollIssue!=BtPollingIssue.None?$" / Issue {btPollIssue}":"")}"
                : $"- 蓝牙轮询　{Status.Rate} Hz / 报告 {reportTagZh} / 防 Sniff 保活 {Flag(BtAntiSniffEnabled)}（保活 {BtKeepAliveSent} · 0x05 重试 {BtEnhancedRetries}）{(btPollIssue!=BtPollingIssue.None?$" / 诊断 {btPollIssue}":"")}")
            : "";
        string configuredMode=ProtocolTheme.OutputFullName(Active.ModeFor(effBt));
        var lines=new List<string>(L.IsEnglish?new[]{
            $"### DualFusion {Version}",
            $"- System: {WindowsBuild()} / {RuntimeInformation.OSArchitecture} / {CultureInfo.CurrentUICulture.Name} / Scale {Scale:P0}",
            $"- Runtime: .NET {Environment.Version} / WinUI {components[8]} / {(VirtualSense.Elevated?"Admin":"Standard")}",
            $"- Controller: {pad}{(btRadio.Length>0?$" / BT Adapter {Mask(btRadio)}":"")} / OC {ocBrief}",
            $"- Output: {configuredMode} → {Actual} / {(ActiveIndex>0?"Game Profile":"Global Profile")} / Auto-switch {Flag(Auto)} / GIP {gipState}{(UsbAudioBridgeActive?" / Wired 4ch Bridge ON":"")}",
            $"- Cloaking: Global {Flag(Manage)} / Active {Flag(Status.Managed)} / Exclusive {Flag(Active.Exclusive)}",
            $"- Drivers: {Driver(0)} / {Driver(1)} / {Driver(2)} / usbip2_filter {usbipFilter}",
            $"- Mapping: DZ L {Active.Left}% R {Active.Right}% Trig {Active.Trigger}% / Curve {Active.Curve}% / Touch {(Active.TouchMouse?"Mouse":Active.TouchSwipe?"Swipes":"Off")} / Gyro {Flag(Active.Gyro!=0)}",
            $"- Adaptive Triggers: {(Triggers.Enabled?"Global Override":Active.TriggerEffects?.Enabled==true?"Profile":Active.Resistance>0?"Constant":"Off")} / Game Bar {Flag(GameBar)} / Warning {Flag(Status.Warning.Length!=0)}"
        }:new[]{
            $"### DualFusion {Version}",
            $"- 系统　{WindowsBuild()} / {RuntimeInformation.OSArchitecture} / {CultureInfo.CurrentUICulture.Name} / 缩放 {Scale:P0}",
            $"- 运行环境　.NET {Environment.Version} / WinUI {components[8]} / {(VirtualSense.Elevated?"管理员":"标准权限")}",
            $"- 手柄　{pad}{(btRadio.Length>0?$" / 蓝牙网卡 {Mask(btRadio)}":"")} / 超频 {ocBrief}",
            $"- 输出　{configuredMode} → {Actual} / {(ActiveIndex>0?"应用方案":"全局方案")} / 自动切换 {Flag(Auto)} / GIP {gipState}{(UsbAudioBridgeActive?" / 有线4ch桥接开":"")}",
            $"- 接管　全局 {Flag(Manage)} / 当前 {Flag(Status.Managed)} / 请求独占 {Flag(Active.Exclusive)}",
            $"- 驱动　{Driver(0)} / {Driver(1)} / {Driver(2)} / usbip2_filter {usbipFilter}",
            $"- 映射　死区 L {Active.Left}% R {Active.Right}% 扳机 {Active.Trigger}% / 曲线 {Active.Curve}% / 触控板 {(Active.TouchMouse?"鼠标":Active.TouchSwipe?"四向轻扫":"关")} / 体感 {Flag(Active.Gyro!=0)}",
            $"- 自适应扳机　{(Triggers.Enabled?"全局覆盖":Active.TriggerEffects?.Enabled==true?"当前方案":Active.Resistance>0?"固定阻力":"关闭")} / Game Bar 接管 {Flag(GameBar)} / 警告 {Flag(Status.Warning.Length!=0)}"
        });
        if(btPollLine.Length>0)lines.Add(btPollLine);
        var sys=preSampledSystem??SystemInfo();
        string healthLine=L.IsEnglish
            ? $"- Runtime Health: Uptime {sys.UptimeSeconds/60}m{sys.UptimeSeconds%60:D2}s / WS {sys.WorkingSet64/(1024*1024)}MB / Private {sys.PrivateMemorySize64/(1024*1024)}MB / Managed {sys.ManagedBytes/(1024*1024)}MB / Handles {sys.HandleCount} (FG {sys.ForegroundTrackedHandles}) / Threads {sys.ThreadCount} / GC {sys.GcGen0}/{sys.GcGen1}/{sys.GcGen2} / CPU {sys.TotalProcessorTimeMs/1000.0:F1}s"
            : $"- 运行健康度　运行 {sys.UptimeSeconds/60}分{sys.UptimeSeconds%60:D2}秒 / 工作集 {sys.WorkingSet64/(1024*1024)}MB / 私有内存 {sys.PrivateMemorySize64/(1024*1024)}MB / 托管 {sys.ManagedBytes/(1024*1024)}MB / 句柄 {sys.HandleCount} (前景监控 {sys.ForegroundTrackedHandles}) / 线程 {sys.ThreadCount} / GC {sys.GcGen0}/{sys.GcGen1}/{sys.GcGen2} / CPU {sys.TotalProcessorTimeMs/1000.0:F1}秒";
        if(btLine.Length>0)lines.Add(btLine);
        lines.Add(healthLine);
        return string.Join("\n",lines);
    }
    internal static string SettingsSnapshot(App app){
        var look=app.Look;
        var snapshot=new DebugSettingsSnapshot(
            Auto: app.Config.Auto,
            KeepRunning: app.Config.KeepRunning,
            General: app.General,
            StartAtLogin: app.StartAtLogin,
            Updates: app.Updates,
            AlwaysAdmin: app.AlwaysAdmin,
            Manage: app.Manage,
            Triggers: app.Triggers,
            Theme: new DebugThemeSnapshot(
                look.Font,look.Palette,look.Custom,look.FollowSystem,look.Transparency,look.Frost,
                look.PointerLight,look.AutoDim,look.Dim,HasPicture: look.Picture.Length!=0),
            Profiles: app.Config.Profiles.Select((p,i)=>new DebugProfileSnapshot(i,p with{Exe="",Name=""})).ToArray(),
            Sources: Profile.Sources,
            Targets: Profile.Targets,
            Keyboard: KeyboardOutput.Labels);
        return JsonSerializer.Serialize(snapshot,DebugJsonContext.Relaxed.DebugSettingsSnapshot);
    }
    DebugSystemInfo SystemInfo(){
        using var process=Process.GetCurrentProcess();
        int threads=0;
        long cpuMs=0;
        try{threads=process.Threads.Count;}catch{}
        try{cpuMs=(long)process.TotalProcessorTime.TotalMilliseconds;}catch{}
        return new DebugSystemInfo(
            Version: Version,
            Windows: WindowsBuild(),
            OS: RuntimeInformation.OSArchitecture,
            Process: RuntimeInformation.ProcessArchitecture,
            Runtime: RuntimeInformation.FrameworkDescription,
            Language: CultureInfo.CurrentUICulture.Name,
            Culture: CultureInfo.CurrentCulture.Name,
            LogicalProcessors: Environment.ProcessorCount,
            MemoryAvailableToGC: GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
            ManagedBytes: GC.GetTotalMemory(false),
            WorkingSet64: process.WorkingSet64,
            PrivateMemorySize64: process.PrivateMemorySize64,
            HandleCount: process.HandleCount,
            UptimeSeconds: (long)(DateTime.UtcNow-process.StartTime.ToUniversalTime()).TotalSeconds,
            Elevated: VirtualSense.Elevated,
            GuideButton: GuideSwitch.SystemEnabled(),
            ThreadCount: threads,
            GcGen0: GC.CollectionCount(0),
            GcGen1: GC.CollectionCount(1),
            GcGen2: GC.CollectionCount(2),
            TotalProcessorTimeMs: cpuMs,
            ForegroundTrackedHandles: ForegroundTrackedHandles);
    }
    static DebugDevicesInfo Devices(bool original){
        var devices=new List<DebugSonyInterface>();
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
                    devices.Add(new DebugSonyInterface(
                        Vendor: "054C",
                        Product: d.ProductID.ToString("X4"),
                        InputBytes: d.GetMaxInputReportLength(),
                        OutputBytes: d.GetMaxOutputReportLength(),
                        PhysicalBusDetected: Reports.IsPhysical(d.DevicePath),
                        HidHideAttached: Reports.FilterAttached(id),
                        ContainerAlias: AliasFor(AudioGuard.TryReadContainerGuidFromRegistry(id))));
                }catch(Exception e){errors.Add("HID "+e.GetType().Name);}
            }
        }catch(Exception e){errors.Add("Enumeration "+e.GetType().Name);}
        AudioEndpointDiagnostic[] audioEndpoints=[];
        try{audioEndpoints=AudioGuard.DescribeEndpointsForDiagnostics(AliasFor,includeRawNames:original);}catch(Exception e){errors.Add("AudioEndpoints "+e.GetType().Name);}
        return new DebugDevicesInfo(devices,xbox,audio,audioEndpoints,errors);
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
                void Data<T>(string entry,T value,JsonTypeInfo<T> typeInfo)=>Add(entry,JsonSerializer.Serialize(value,typeInfo));
                var components=Components.Read();
                var sysInfo=SystemInfo();
                Add("environment.md",Summary(components,sysInfo));
                Data("system.json",sysInfo,DebugJsonContext.Relaxed.DebugSystemInfo);
                Data("components.json",components.Select((value,i)=>new DebugComponentState(
                    Components.Names[i].Name,Components.Names[i].Feature,value)).ToArray(),DebugJsonContext.Relaxed.DebugComponentStateArray);
                Data("devices.json",Devices(original),DebugJsonContext.Relaxed.DebugDevicesInfo);
                var f=Status.Raw;
                bool effBt=f?.BT??Status.ProbedBluetooth;
                bool? effFull=f?.Full ?? (Status.PassiveReportKnown ? Status.PassiveFull : (bool?)null);
                string btRadio=App.Testing?"Test BT":BluetoothProbe.GetPrimaryRadioName();
                Data("status.json",new DebugStatusSnapshot(
                    Model: Status.Model,
                    Connection: Link,
                    Rate: Status.Rate,
                    FullReport: effFull,
                    Battery: f?.Battery,
                    Charging: f?.Charging,
                    Paused: Paused,
                    Manage: Manage,
                    Managed: Status.Managed,
                    Released: Status.Released,
                    Requested: Active.ModeFor(effBt),
                    UsbMode: Active.Mode,
                    BluetoothMode: Active.BluetoothMode,
                    Actual: Actual,
                    ActiveIndex: ActiveIndex,
                    EditingIndex: EditingIndex,
                    XboxOneGipActive: Status.XboxOneGipActive,
                    XboxOneGipFallback: Status.XboxOneGipFallback,
                    UsbAudioBridgeActive: UsbAudioBridgeActive,
                    BtAudioRoute: Active.BtAudio,
                    AllowBtMic: Active.AllowBtMic,
                    BtRadio: original?btRadio:Mask(btRadio),
                    BtAntiSniffEnabled: BtAntiSniffEnabled,
                    BtKeepAliveSent: BtKeepAliveSent,
                    BtEnhancedRetries: BtEnhancedRetries,
                    BtPollingIssue: effBt && Status.Connected
                        ? BtPollingAdvisor.Evaluate(true, true, Status.Rate, effFull, Status.Released).ToString()
                        : null,
                    UsbipFilter: App.Testing?"Registered":ReadUsbipFilterState(),
                    Overclock: App.Testing?"250Hz":ReadOverclockBrief(),
                    BtDebug: BtDebug.Active?new DebugBtSnapshot(
                        BtDebug.IsOpusAvailable,BtDebug.OpusVersion,BtDebug.AsyncWritePoolActive,BtDebug.VoiceCoilActive,
                        BtDebug.AudioStreaming,BtDebug.MicDuplexActive,BtDebug.Packets31,BtDebug.Packets32,BtDebug.Packets39,
                        BtDebug.RingLevelMs,BtDebug.AudioUnderruns,BtDebug.AudioTrims,BtDebug.WriteDrops,BtDebug.WriteErrors,
                        LastWriteError: original?BtDebug.LastWriteError:Mask(BtDebug.LastWriteError)):null,
                    GameBar: GameBar,
                    Auto: Auto,
                    KeepRunning: KeepRunning,
                    AlwaysAdmin: AlwaysAdmin,
                    Theme: Theme,
                    Scale: Scale,
                    Note: Mask(Status.Note),
                    Warning: Mask(Status.Warning)),DebugJsonContext.Relaxed.DebugStatusSnapshot);
                Add("settings.json",SettingsJson!);
                Log.Flush();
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
                    foreach(var row in Operations)writer.WriteLine(JsonSerializer.Serialize(new DebugOperationRow(row.At,row.Received,row.Submitted,row.Mode,row.Raw,row.Mapped),DebugLineJsonContext.Relaxed.DebugOperationRow));
                }
                Data("manifest.json",new DebugManifest(
                    Format: 1,
                    Version: Version,
                    Created: stamp,
                    OriginalLogs: original,
                    Logs: logs,
                    OperationCount: Operations?.Length,
                    Discarded: Operations==null?(long?)null:Dropped),DebugJsonContext.Relaxed.DebugManifest);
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

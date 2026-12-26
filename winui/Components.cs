using System;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System.Threading.Tasks;
using System.IO;
using System.Diagnostics;
using System.Linq;
namespace DualFusion;

internal static class Components
{
    [StructLayout(LayoutKind.Sequential)]
    struct ServiceStatus { public uint Type,State,Controls,Exit,Specific,Check,Wait; }
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern nint OpenSCManager(string? machine,string? database,uint access);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern nint OpenService(nint manager,string name,uint access);
    [DllImport("advapi32.dll",SetLastError=true)] static extern bool QueryServiceStatus(nint service,out ServiceStatus status);
    [DllImport("advapi32.dll")] static extern bool CloseServiceHandle(nint handle);
    internal static string State(uint state)=>state switch{
        4=>L.T("运行中","Running"),1=>L.T("已安装 · 未运行","Installed · Stopped"),2=>L.T("正在启动","Starting"),3=>L.T("正在停止","Stopping"),7=>L.T("已暂停","Paused"),_=>L.T("状态变化中","Pending")};
    internal static bool IsDriverInstalled(string name){
        var manager=OpenSCManager(null,null,1);
        if(manager==0)return false;
        try{
            var driver=OpenService(manager,name,4);
            if(driver==0)return false;
            CloseServiceHandle(driver);
            return true;
        }finally{CloseServiceHandle(manager);}
    }
    static string Driver(string name){
        var manager=OpenSCManager(null,null,1);
        if(manager==0)return L.T("无法查询","Unavailable");
        try{
            var driver=OpenService(manager,name,4);
            if(driver==0)return Marshal.GetLastWin32Error()==1060?L.T("未安装","Not installed"):L.T("无法查询","Unavailable");
            try{return QueryServiceStatus(driver,out var status)?State(status.State):L.T("已安装 · 状态未知","Installed · Unknown");}
            finally{CloseServiceHandle(driver);}
        }finally{CloseServiceHandle(manager);}
    }
    static volatile string? cachedSony;
    static volatile bool cachedSonyEn;
    static string Sony(bool force=false){
        if(!force && cachedSony is {Length:>0} cached && cachedSonyEn==L.IsEnglish)return cached;
        try{
            bool usbip = false;
            try { usbip = HIDMaestro.HMContext.IsUsbipBackendAvailable; } catch { }
            if (StoreEnv.IsStoreBuild)
            {
                string storeStatus = !usbip
                    ? L.T("未安装（见下方 USB/IP ↗）", "Not installed (see USB/IP ↗)")
                    : !VirtualSense.Elevated
                        ? L.T("已安装 · 需管理员运行", "Installed · Run as admin")
                        : L.T("已安装 · 全功能就绪", "Installed · Full Mode Ready");
                cachedSony = storeStatus;
                cachedSonyEn = L.IsEnglish;
                return storeStatus;
            }
            using var ctx=new HIDMaestro.HMContext();
            string status=!ctx.IsDriverInstalled && !usbip ? L.T("未检测到驱动","Not installed"):
                !VirtualSense.Elevated ? L.T("已安装 · 需管理员权限","Installed · Admin required"):
                usbip ? L.T("已安装 · 无线触觉就绪","Installed · BT Haptics Ready")
                      : L.T("已安装 · 未装无线触觉","Installed · No USB/IP");
            cachedSony=status;
            cachedSonyEn=L.IsEnglish;
            return status;
        }catch{return L.T("无法查询","Unavailable");}
    }
    static string FileVersion(string name){
        string path=App.FileInApp(name);
        if(!File.Exists(path))return L.T("缺失","Missing");
        try{return FileVersionInfo.GetVersionInfo(path).FileVersion??L.T("已包含","Bundled");}catch{return L.T("已包含","Bundled");}
    }
    static string WinUiVersion(){
        string? local=WindowsAppRuntimeGuard.TryReadLocalFileVersion(App.FileInApp("Microsoft.WinUI.dll"));
        string? loaded=WindowsAppRuntimeGuard.TryGetLoadedModuleFileVersion("Microsoft.UI.Xaml.dll")
            ?? WindowsAppRuntimeGuard.TryGetLoadedModuleFileVersion("Microsoft.WindowsAppRuntime.dll");
        string? asmVer=null;
        try{
            var asm=typeof(Application).Assembly;
            asmVer=System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyFileVersionAttribute>(asm)?.Version
                ?? asm.GetName().Version?.ToString();
        }catch{}
        return WindowsAppRuntimeGuard.FormatWinUiVersion(
            local,
            loaded,
            asmVer,
            WindowsAppRuntimeGuard.IsFrameworkDependentBuild,
            L.IsEnglish);
    }
    static string[] StaticVersions()=>[
        FileVersion("HIDMaestro.Core.dll"),FileVersion("Nefarius.ViGEm.Client.dll"),
        FileVersion("HidSharp.dll"),FileVersion("NAudio.Wasapi.dll"),Environment.Version.ToString(),WinUiVersion()];
    static string HidUsbfStatus(){
        var h=Overclock.Inspect();
        if(!h.ServiceInstalled && !h.DriverFileExists)return L.T("可选（仅 USB 标准 DS5）","Optional (USB DS5)");
        if(h.FilterEnabled)return h.DriverIsNoPatch?L.T("已启用 · 1000Hz","Active · 1000Hz"):L.T("已启用 · 非 NoPatch","Active · Non-NoPatch");
        if(h.ServiceRunning)return h.DriverIsNoPatch?L.T("运行中 · NoPatch","Running · NoPatch"):L.T("运行中 · 非 NoPatch","Running · Non-NoPatch");
        return h.DriverIsNoPatch?L.T("已安装 · NoPatch","Installed · NoPatch"):L.T("已安装 · 非 NoPatch","Installed · Non-NoPatch");
    }
    internal static (string Name,string Feature)[] Names=>[
        ("ViGEmBus","Xbox / DS4"),("HidHide",L.T("隐藏实体手柄","Hide physical")),("HIDUSBF","USB 1000Hz"),
        (StoreEnv.IsStoreBuild?"USB/IP":"HIDMaestro",StoreEnv.IsStoreBuild?L.T("虚拟 DS5 / 全功能","Virtual DS5 & BT"):L.T("虚拟 DS5","Virtual DS5")),
        ("HIDMaestro.Core",L.T("虚拟手柄组件","Virtual controller")),("ViGEm Client",L.T("Xbox / DS4 组件","Xbox / DS4 client")),
        ("HidSharp",L.T("手柄读取","HID transport")),("NAudio",L.T("音频控制","Audio control")),(".NET",L.T("运行时","Runtime")),("WinUI 3",L.T("界面运行库","UI framework"))];
    static volatile string[]? cachedSnapshot;
    static volatile bool cachedSnapshotEn;
    static long cachedSnapshotTick;

    internal static void Prewarm()
    {
        if (App.Testing) return;
        try { _ = Read(forceSony: false); } catch { }
    }

    internal static bool TryGetCached(out string[] result)
    {
        if (cachedSnapshot is { } snap && cachedSnapshotEn == L.IsEnglish)
        {
            result = snap;
            return true;
        }
        result = [];
        return false;
    }

    static string HidHideStatus()
    {
        var probe = Takeover.Inspect();
        return probe.State switch
        {
            HidHideState.Ready => L.T("运行中", "Running"),
            HidHideState.InverseMode => L.T("已安装 · 反向名单", "Installed · Inverse Mode"),
            HidHideState.Busy => L.T("运行中 · 配置器占用", "Running · Client Open"),
            HidHideState.Stopped => L.T("已安装 · 未运行", "Installed · Stopped"),
            HidHideState.AccessDenied => L.T("已安装 · 访问被拒", "Installed · Access Denied"),
            HidHideState.NotInstalled => L.T("未安装", "Not installed"),
            _ => Driver("HidHide")
        };
    }

    internal static string[] Read(bool forceSony=false){
        long now=Environment.TickCount64;
        if(!forceSony && cachedSnapshot is {} snap && cachedSnapshotEn==L.IsEnglish && now-cachedSnapshotTick<12000)
            return snap;
        var versions=StaticVersions();
        string[] result=[Driver("ViGEmBus"),HidHideStatus(),HidUsbfStatus(),Sony(force:true),
            versions[0],versions[1],versions[2],versions[3],versions[4],versions[5]];
        cachedSnapshot=result;
        cachedSnapshotEn=L.IsEnglish;
        cachedSnapshotTick=now;
        return result;
    }
}

public sealed partial class Dashboard
{
    TextBlock?[]? componentRows;
    string[]? lastComponents;
    bool querying,componentPending;
    internal string ComponentStatus=>string.Join(" | ",componentRows?.Select((r,i)=>r==null?null:Components.Names[i].Name+" "+r.Text).Where(s=>s!=null)??[]);
    void ApplyComponents(TextBlock?[] rows,string[] result){
        bool isDark=ActualTheme==ElementTheme.Dark;
        for(int i=0;i<result.Length && i<rows.Length;i++){
            var row=rows[i];
            if(row==null)continue;
            row.Text=result[i];
            if(i<4){
                string text=result[i];
                bool ok=text is "运行中" or "Running" || text.StartsWith("已启用 · 1000Hz") || text.StartsWith("Active · 1000Hz") || text.StartsWith("运行中 · NoPatch") || text.StartsWith("Running · NoPatch") || text.Contains("无线触觉就绪") || text.Contains("BT Haptics Ready");
                bool optional=i==2 && (text.StartsWith("可选") || text.StartsWith("Optional"));
                bool warn=!optional && (text.Contains("未") || text.Contains("无法") || text=="缺失" || text.Contains("非 NoPatch")
                    || text.Contains("反向") || text.Contains("被拒") || text.Contains("占用")
                    || text.Contains("Not ") || text.Contains("Unavailable") || text=="Missing" || text.Contains("Non-NoPatch")
                    || text.Contains("Stopped") || text.Contains("Inverse") || text.Contains("Denied") || text.Contains("Client Open"));
                if(ok)
                    row.Foreground=new SolidColorBrush(isDark?ProtocolTheme.XInput:ProtocolTheme.XInputDarkText);
                else if(warn)
                    row.Foreground=new SolidColorBrush(isDark?ProtocolTheme.Keyboard:ProtocolTheme.KeyboardDarkText);
                else
                    row.ClearValue(TextBlock.ForegroundProperty);
            }
        }
    }
    void CoreDriversSection(){
        var refresh=new Button{
            Height=24,Padding=new(8,0,8,0),CornerRadius=new(4),FontSize=11.5,
            Style=(Style)Application.Current.Resources["SubtleButtonStyle"],
            Content=new StackPanel{Orientation=Orientation.Horizontal,Spacing=5,Children={
                new FontIcon{Glyph="\uE72C",FontFamily=GlassBackdrop.IconFont,FontSize=11,VerticalAlignment=VerticalAlignment.Center},
                new TextBlock{Text=L.T("刷新","Refresh"),VerticalAlignment=VerticalAlignment.Center}}}
        };
        refresh.Click+=(_,_)=>RefreshComponents(true);
        SettingsSection(Page,L.T("驱动状态","Driver Status"),refresh);

        var panel=new Grid{RowSpacing=7,ColumnSpacing=8};
        panel.ColumnDefinitions.Add(new(){Width=new(94)});
        panel.ColumnDefinitions.Add(new());
        panel.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        var names=Components.Names;
        componentRows=new TextBlock?[names.Length];
        for(int i=0;i<4;i++){
            panel.RowDefinitions.Add(new(){Height=GridLength.Auto});
            var item=names[i];
            void Cell(TextBlock t,int col){Grid.SetRow(t,i);Grid.SetColumn(t,col);panel.Children.Add(t);}
            Cell(new(){Text=item.Name,FontSize=12.5,FontWeight=Microsoft.UI.Text.FontWeights.Medium},0);
            Cell(new(){Text=item.Feature,FontSize=12,Opacity=.66,TextTrimming=TextTrimming.CharacterEllipsis},1);
            Cell(componentRows[i]=new(){Text=L.T("检测中…","Checking…"),FontSize=12,HorizontalAlignment=HorizontalAlignment.Right},2);
        }
        Page.Children.Add(SettingsCard(panel,new Thickness(12,9,12,9)));
        if(lastComponents==null && Components.TryGetCached(out var prewarmed))lastComponents=prewarmed;
        if(lastComponents!=null)ApplyComponents(componentRows,lastComponents);
        RefreshComponents();
    }
    void RuntimeLibrariesSection(){
        SettingsSection(Page,L.T("运行库","Runtime Libraries"));
        var libGrid=new Grid{RowSpacing=5,ColumnSpacing=14};
        libGrid.ColumnDefinitions.Add(new());
        libGrid.ColumnDefinitions.Add(new());
        var names=Components.Names;
        componentRows=new TextBlock?[names.Length];
        for(int idx=4;idx<names.Length;idx++){
            int k=idx-4;
            int r=k/2, c=k%2;
            if(c==0)libGrid.RowDefinitions.Add(new(){Height=GridLength.Auto});
            var item=names[idx];
            var cell=new Grid{ColumnSpacing=6};
            cell.ColumnDefinitions.Add(new());
            cell.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
            cell.Children.Add(new TextBlock{Text=item.Name,FontSize=11.5,Opacity=.74,TextTrimming=TextTrimming.CharacterEllipsis});
            var val=componentRows[idx]=new TextBlock{Text="—",FontSize=11.5,Opacity=.9,HorizontalAlignment=HorizontalAlignment.Right,TextTrimming=TextTrimming.CharacterEllipsis};
            Grid.SetColumn(val,1);
            cell.Children.Add(val);
            Grid.SetRow(cell,r);Grid.SetColumn(cell,c);
            libGrid.Children.Add(cell);
        }
        Page.Children.Add(SettingsCard(libGrid,new Thickness(12,8,12,8)));
        if(lastComponents==null && Components.TryGetCached(out var prewarmed))lastComponents=prewarmed;
        if(lastComponents!=null)ApplyComponents(componentRows,lastComponents);
        RefreshComponents();
    }
    internal async void RefreshComponents(bool force=false){
        if(componentRows==null || disposed || app.IsQuitting)return;
        if(querying){componentPending=true;return;}
        querying=true;
        try{
            do{
                componentPending=false;
                bool refreshSony=force;
                force=false;
                var result=await Task.Run(()=>Components.Read(refreshSony));
                if(disposed || app.IsQuitting)return;
                lastComponents=result;
                var rows=componentRows;
                if(rows!=null)ApplyComponents(rows,result);
            }while(componentPending && componentRows!=null && !disposed && !app.IsQuitting);
        }catch(Exception e){if(!App.Testing)Log.Write(e.Message);}
        finally{querying=false;}
    }
}

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DualFusion;

public partial class App
{
    static string PermissionFile=>Path.Combine(Settings.Folder,"startup-permission.txt");
    internal bool? AlwaysAdmin {get;private set;}
    bool permissionPending;
    internal static bool? ParsePermission(string? value)=>value switch{
        "ask-admin"=>true,"standard"=>false,_=>null
    };
    internal static bool AutoRequest(bool? preference,bool elevated,bool setup,bool packaged=false)=>
        preference==true && !elevated && !setup && !packaged;

    internal void SetPermission(bool value){
        if(!Testing){
            Directory.CreateDirectory(Settings.Folder);
            File.WriteAllText(PermissionFile+".tmp",value?"ask-admin":"standard");
            File.Move(PermissionFile+".tmp",PermissionFile,true);
        }
        AlwaysAdmin=value;
        permissionPending=false;
    }

    // A one-use rendezvous keeps the previous instance alive until the user
    // accepts UAC and the new instance reaches OnLaunched in the same account.
    static string ReadyName(Guid ticket)=>CoreRuntime.ReadyName(ticket);
    static void AwaitPrevious(string[] args)=>CoreRuntime.AwaitPrevious(args);
    internal static string ResumeFlags(bool tray,bool settings,bool paused)=>
        (tray?" --tray":settings?" --permissions":"")+(paused?" --paused":"");

    internal async Task<bool> RequestBtFullBootstrapAsync(bool installUsbip,int profileIndex,bool rememberAdmin=true){
        if(Testing || VirtualSense.Elevated || quitting || StoreEnv.IsStoreBuild)return false;
        nint owner=quickWindow==null?0:Handle(quickWindow);
        try{
            if(dirty)Save();
            if(dirty)throw new IOException(L.T("请先保存方案，再启用蓝牙全功能模式。","Save profiles before enabling Bluetooth Full Mode."));
            var ticket=Guid.NewGuid();
            using var ready=new EventWaitHandle(false,EventResetMode.ManualReset,ReadyName(ticket));
            using var user=System.Security.Principal.WindowsIdentity.GetCurrent();
            string userSid=user.User?.Value??"";
            string args=BtFullLaunchArgs.Format(ticket,Environment.ProcessId,userSid,installUsbip,profileIndex,rememberAdmin);
            var start=new ProcessStartInfo(Environment.ProcessPath!,args){
                UseShellExecute=true,Verb="runas",WorkingDirectory=AppContext.BaseDirectory,
                ErrorDialogParentHandle=owner
            };
            bool started=await Task.Run(()=>{
                using var child=Process.Start(start)??throw new IOException(L.T("无法启动管理员实例。","Failed to launch elevated instance."));
                long deadline=Environment.TickCount64+30_000;
                while(Environment.TickCount64<deadline){
                    if(ready.WaitOne(100))return !child.HasExited;
                    if(child.HasExited)return false;
                }
                return ready.WaitOne(0) && !child.HasExited;
            });
            if(!started)throw new IOException(L.T("管理员实例未能启动，当前实例继续运行。","Elevated instance did not start; continuing normally."));
            Quit();
            return true;
        }catch(Win32Exception ex) when(ex.NativeErrorCode==1223){
            // Windows UAC was declined. Keep current instance running cleanly.
        }catch(Exception ex){
            Log.Write("一键蓝牙全功能："+ex.Message);
            var hostRoot=quickView?.XamlRoot;
            var hostTheme=quickView?.RequestedTheme??ElementTheme.Default;
            if(hostRoot!=null)await ShowMessageAsync(hostRoot,hostTheme,"DualFusion",ex.Message);
            else Shell.MessageBox(owner,ex.Message,"DualFusion",48);
        }
        return false;
    }

    internal async Task RunBtFullSetupAsync(XamlRoot? xamlRoot,ElementTheme theme){
        if(Busy || quitting)return;
        CancelModeCandidate();
        if(Testing){
            Mode(OutputMode.DS5,bluetoothOverride:true);
            return;
        }
        Busy=true;
        bool openDriversAfter=false;
        try{
            bool usbip=await Task.Run(VirtualSense.IsUsbipAvailable);
            var plan=BtFullSetupPlanner.Plan(StoreEnv.IsStoreBuild,VirtualSense.Elevated,usbip);
            switch(plan.Action){
                case BtFullSetupAction.Ready:
                    if(Paused){Paused=false;if(engine!=null)engine.IsPaused=false;}
                    Mode(OutputMode.DS5,bluetoothOverride:true);
                    ShowBtFullReadyTip(force:true);
                    break;

                case BtFullSetupAction.StoreGuide:
                    if(await ConfirmAsync(xamlRoot,theme,
                        L.T("需要微软签名 USB/IP 驱动","Microsoft-Signed USB/IP Driver Required"),
                        L.T("Microsoft Store 版遵循商店安全规范，不内置内核驱动。\n请前往「软件设置 → 驱动」安装官方微软签名 USB/IP 驱动，安装完成后将自动识别并一键开启蓝牙全功能模式。",
                            "The Microsoft Store edition does not bundle kernel drivers.\nOpen Settings → Drivers to install the official Microsoft-signed USB/IP driver; once installed, BT Full Mode unlocks with one click."),
                        primaryLabel:L.T("打开驱动设置","Open Drivers"))){
                        openDriversAfter=true;
                    }
                    break;

                case BtFullSetupAction.InstallInPlace:
                    if(!await ConfirmAsync(xamlRoot,theme,
                        L.T("启用蓝牙全功能模式","Enable BT Full Mode"),
                        L.T("将安装微软签名 USB/IP 复合驱动并立即切至 DS5 蓝牙全功能模式（支持无线高清触觉、自适应扳机、扬声器/耳机与无线麦），无需重启。",
                            "Install the Microsoft-signed USB/IP composite driver and switch directly to DS5 BT Full Mode (wireless HD haptics, adaptive triggers, audio & mic). No restart required."),
                        primaryLabel:L.T("立即启用","Enable Now")))
                        return;
                    quickView?.SetBtFullBusy(true,L.T("安装驱动中…","Installing…"));
                    quickView?.ShowSaveFeedback(saving:true,customText:L.T("正在安装 USB/IP 驱动…","Installing USB/IP driver…"));
                    try{
                        await Task.Run(()=>VirtualSense.InstallUsbip());
                    }catch(Exception ex){
                        Log.Write("原位安装 USB/IP 驱动失败："+ex.Message);
                        await ShowMessageAsync(xamlRoot,theme,L.T("驱动安装未完成","Driver Installation Failed"),ex.Message);
                        return;
                    }
                    _ = Task.Run(()=>Components.Read(forceSony:true));
                    if(Paused){Paused=false;if(engine!=null)engine.IsPaused=false;}
                    Mode(OutputMode.DS5,bluetoothOverride:true);
                    Save();
                    CompleteOobe();
                    ShowBtFullReadyTip(force:true);
                    break;

                case BtFullSetupAction.SingleUacBootstrap:
                    string msg=plan.NeedsUsbipInstall
                        ? L.T("将触发一次管理员授权（仅一次 UAC），自动完成：\n1. 安装微软签名 USB/IP 复合驱动\n2. 切换蓝牙模式为 DS5 全功能并记住管理员启动\n完成后即可体验无线高清触觉、自适应扳机与手柄音频。",
                              "Triggers a single UAC prompt to automatically:\n1. Install the Microsoft-signed USB/IP composite driver\n2. Switch Bluetooth mode to DS5 Full Mode & remember admin startup\nUnlocks wireless HD haptics, adaptive triggers, and audio.")
                        : L.T("将触发一次管理员授权（仅一次 UAC），以管理员身份继续运行、自动切至 DS5 蓝牙全功能模式并记住管理员启动。",
                              "Triggers a single UAC prompt to relaunch elevated, switch Bluetooth mode to DS5 Full Mode, and remember admin startup.");
                    if(!await ConfirmAsync(xamlRoot,theme,
                        L.T("一键启用蓝牙全功能","One-Click BT Full Mode"),
                        msg,
                        primaryLabel:L.T("继续","Continue")))
                        return;
                    quickView?.SetBtFullBusy(true,L.T("等待授权…","Elevating…"));
                    await RequestBtFullBootstrapAsync(plan.NeedsUsbipInstall,index,rememberAdmin:true);
                    break;
            }
        }finally{
            quickView?.SetBtFullBusy(false);
            if(!quitting)Busy=false;
        }
        if(openDriversAfter && !quitting)
            OpenCompanion(CompanionRoute.SettingsDrivers,toggleIfSame:false);
    }

    internal async Task RunBtFullBootstrapCompletionAsync(BtFullLaunchArgs bt){
        if(Testing || quitting || StoreEnv.IsStoreBuild)return;
        try{
            int targetIdx=Math.Clamp(bt.ProfileIndex,0,Math.Max(0,Config.Profiles.Count-1));
            if(targetIdx!=index)Select(targetIdx);
            if(bt.RememberAdmin)SetPermission(true);

            if(bt.InstallUsbip){
                bool already=await Task.Run(VirtualSense.IsUsbipAvailable);
                if(!already){
                    Busy=true;
                    quickView?.SetBtFullBusy(true,L.T("安装驱动中…","Installing…"));
                    quickView?.ShowSaveFeedback(saving:true,customText:L.T("正在安装 USB/IP 驱动…","Installing USB/IP driver…"));
                    try{
                        await Task.Run(()=>VirtualSense.InstallUsbip());
                    }catch(Exception ex){
                        Log.Write("提权后安装 USB/IP 驱动失败："+ex.Message);
                        if(quickView?.XamlRoot!=null)
                            await ShowMessageAsync(quickView.XamlRoot,quickView.RequestedTheme,L.T("驱动安装未完成","Driver Installation Failed"),ex.Message);
                        return;
                    }finally{
                        quickView?.SetBtFullBusy(false);
                        Busy=false;
                    }
                    _ = Task.Run(()=>Components.Read(forceSony:true));
                }
            }

            if(Paused){Paused=false;if(engine!=null)engine.IsPaused=false;}
            Mode(OutputMode.DS5,bluetoothOverride:true);
            Save();
            CompleteOobe();
            ShowBtFullReadyTip(force:true);
        }catch(Exception ex){
            Log.Write("一键蓝牙全功能续接异常："+ex.Message);
            if(quickView?.XamlRoot!=null)
                await ShowMessageAsync(quickView.XamlRoot,quickView.RequestedTheme,"DualFusion",ex.Message);
        }
    }

    internal async Task<bool> RequestAdminAsync(bool tray=false,bool settings=false){
        if(Testing || VirtualSense.Elevated || quitting || StoreEnv.IsPackaged)return false;
        nint owner=quickWindow==null?0:Handle(settings && companionWindow!=null?companionWindow:quickWindow);
        try{
            if(dirty)Save();
            if(dirty)throw new IOException(L.T("请先保存方案，再申请权限。","Save profiles before requesting elevation."));
            var ticket=Guid.NewGuid();
            using var ready=new EventWaitHandle(false,EventResetMode.ManualReset,ReadyName(ticket));
            using var user=System.Security.Principal.WindowsIdentity.GetCurrent();
            string userSid=user.User?.Value??"";
            var start=new ProcessStartInfo(Environment.ProcessPath!,
                $"--restart-admin {ticket:N} {Environment.ProcessId} {userSid}"+ResumeFlags(tray,settings,Paused)){
                UseShellExecute=true,Verb="runas",WorkingDirectory=AppContext.BaseDirectory,
                ErrorDialogParentHandle=tray?0:owner
            };
            // Run both the UAC prompt wait (Process.Start with Verb="runas") and the child ready
            // rendezvous off the UI thread so the main window and tray never freeze.
            bool started=await Task.Run(()=>{
                using var child=Process.Start(start)??throw new IOException(L.T("无法启动管理员实例。","Failed to launch elevated instance."));
                long deadline=Environment.TickCount64+30_000;
                while(Environment.TickCount64<deadline){
                    if(ready.WaitOne(100))return !child.HasExited;
                    if(child.HasExited)return false;
                }
                return ready.WaitOne(0) && !child.HasExited;
            });
            if(!started)throw new IOException(L.T("管理员实例未能启动，当前实例继续运行。","Elevated instance did not start; continuing normally."));
            Quit();
            return true;
        }catch(Win32Exception ex) when(ex.NativeErrorCode==1223){
            // Windows UAC was declined. Do not retry during this session.
        }catch(Exception ex){
            Log.Write("申请权限："+ex.Message);
            if(!tray){
                var hostRoot=settings?companion?.XamlRoot:quickView?.XamlRoot;
                var hostTheme=settings?(companion?.RequestedTheme??ElementTheme.Default):(quickView?.RequestedTheme??ElementTheme.Default);
                if(hostRoot!=null)await ShowMessageAsync(hostRoot,hostTheme,"DualFusion",ex.Message);
                else Shell.MessageBox(owner,ex.Message,"DualFusion",48);
            }
        }
        return false;
    }

    void OfferPermission(FrameworkElement panel,Window host){
        if(Testing || StoreEnv.IsPackaged || !permissionPending || Busy)return;
        if(!panel.IsLoaded){
            void Ready(object sender,RoutedEventArgs e){
                panel.Loaded-=Ready;
                if(host.AppWindow.IsVisible)OfferPermission(panel,host);
            }
            panel.Loaded+=Ready;
            return;
        }
        permissionPending=false;
        bool isCompanion=host==companionWindow;
        Busy=true;
        if(isCompanion)quickView.IsEnabled=false;else if(companion!=null)companion.IsEnabled=false;
        panel.DispatcherQueue.TryEnqueue(async ()=>{
            try{
                if(AlwaysAdmin==true && !VirtualSense.Elevated)await RequestAdminAsync(settings:isCompanion);
            }catch(Exception e){
                Log.Write("启动权限："+e.Message);
                if(panel.XamlRoot!=null)await ShowMessageAsync(panel.XamlRoot,panel.RequestedTheme,L.T("启动权限","Startup Privileges"),e.Message);
            }finally{
                Busy=false;
                if(!quitting){quickView.IsEnabled=true;if(companion!=null)companion.IsEnabled=true;}
            }
        });
    }
}

public sealed partial class Dashboard
{
    Grid BuildPermissionInlineRow(){
        bool elevated=VirtualSense.Elevated;
        AdminToggle=CreateBoundToggle(L.T("每次启动以管理员运行","Always run as administrator"),app.AlwaysAdmin==true,app.SetPermission);
        FrameworkElement trailing=AdminToggle;
        if(!elevated){
            var elevateBtn=new Button{
                Content=L.T("提权重启","Elevate"),
                Height=26,
                Padding=new(8,0,8,0),
                CornerRadius=new(4),
                FontSize=11.5
            };
            elevateBtn.Click+=async (_,_)=>{
                if(app.Busy)return;
                app.Busy=true;
                try{await app.RequestAdminAsync(settings:true);}
                finally{app.Busy=false;}
            };
            trailing=new StackPanel{
                Orientation=Orientation.Horizontal,
                Spacing=8,
                VerticalAlignment=VerticalAlignment.Center,
                Children={elevateBtn,AdminToggle}
            };
        }
        string sub=elevated?L.T("当前：管理员权限","Active: Administrator"):L.T("当前：标准权限（1000Hz 与虚拟 DS5 需提权）","Standard (1000Hz & DS5 require admin)");
        return MakeInlineRow("\uEA18",L.T("管理员模式","Run as admin"),sub,trailing,compact:true);
    }
}

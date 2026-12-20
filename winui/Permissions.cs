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
    static string ReadyName(Guid ticket)=>@"Local\DualFusion.Relaunch."+ticket.ToString("N");
    static void AwaitPrevious(string[] args){
        if(!VirtualSense.Elevated || args.Length<4 || !Guid.TryParseExact(args[2],"N",out var ticket)
            || !int.TryParse(args[3],out int pid))throw new InvalidOperationException(L.T("重启参数无效。","Invalid restart parameters."));
        using var user=System.Security.Principal.WindowsIdentity.GetCurrent();
        if(args.Length<5 || user.User?.Value!=args[4])throw new InvalidOperationException(L.T("请使用同一 Windows 账户。","Please use the same Windows account."));
        using var previous=Process.GetProcessById(pid);
        using var current=Process.GetCurrentProcess();
        if(previous.SessionId!=current.SessionId ||
           !string.Equals(previous.MainModule?.FileName,Environment.ProcessPath,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(L.T("无法确认原程序。","Could not verify previous instance."));
        using var ready=EventWaitHandle.OpenExisting(ReadyName(ticket));
        ready.Set();
        if(!previous.WaitForExit(15000))throw new TimeoutException(L.T("原程序尚未退出，已取消重启。","Previous instance did not exit in time; restart canceled."));
    }
    internal static string ResumeFlags(bool tray,bool settings,bool paused)=>
        (tray?" --tray":settings?" --permissions":"")+(paused?" --paused":"");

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

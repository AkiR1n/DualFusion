// Compiled as a windowless .NET Framework executable by Build.ps1. Runs from
// NSIS's private plugin directory, never from the directory being replaced.
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using System.Windows.Automation;

internal static class SetupHost {
    static readonly string Local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    static readonly string App=Path.Combine(Local,@"Programs\DualFusion\DualFusion.exe");
    static readonly string Folder=Path.Combine(Local,"DualFusion");
    static readonly string Temp=AppDomain.CurrentDomain.BaseDirectory;
    static readonly string[] Names={"ViGEmBus","HidHide"};
    static readonly string[] Digests={
        "89220A7865076B342892F98865F3499FB7C4CFD673159E89D352C360FD014C6A",
        "F4BBBCB82E6258641B887C74BC81C4C5F66E4AA811808DFC304347687B7605F6"
    };
    static void Log(string message){
        Directory.CreateDirectory(Folder);
        string path=Path.Combine(Folder,"setup.log");
        if(File.Exists(path) && new FileInfo(path).Length>=512000){
            if(File.Exists(path+".old"))File.Replace(path,path+".old",null);
            else File.Move(path,path+".old");
        }
        File.AppendAllText(path,DateTimeOffset.Now.ToString("O")+"  "+message+Environment.NewLine);
    }
    static bool Installed(string name){
        using(var service=Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\"+name))
            return service!=null;
    }
    static void Verify(int index){
        using(var sha=SHA256.Create())
        using(var file=File.OpenRead(Path.Combine(Temp,Names[index]+".exe"))){
            if(BitConverter.ToString(sha.ComputeHash(file)).Replace("-","")!=Digests[index])
                throw new InvalidDataException(Names[index]+" package hash mismatch");
        }
    }
    static int Dependencies(){
        for(int i=0;i<Names.Length;i++){
            var name=Names[i];
            if(Installed(name)){Log(name+" present, skipped");continue;}
            Verify(i);
            var start=new ProcessStartInfo(Path.Combine(Temp,name+".exe"),"/exenoui /qn /norestart REBOOT=ReallySuppress"){
                WorkingDirectory=Temp,UseShellExecute=true,Verb="runas"
            };
            using(var setup=Process.Start(start)){
                setup.WaitForExit();
                Log(name+" setup exit "+setup.ExitCode);
                if(setup.ExitCode!=0 && setup.ExitCode!=3010)return setup.ExitCode;
                if(!Installed(name))return 1603;
            }
        }
        return 0;
    }

    delegate bool EnumProc(IntPtr h,IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc proc,IntPtr data);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h,out int pid);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr h,StringBuilder s,int size);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr h,StringBuilder s,int size);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h,int msg,IntPtr w,IntPtr l);
    static IntPtr Window(int pid,string type,string title){
        IntPtr found=IntPtr.Zero;
        EnumWindows(delegate(IntPtr h,IntPtr data){
            int owner;
            GetWindowThreadProcessId(h,out owner);
            if(owner!=pid)return true;
            var text=new StringBuilder(256);
            GetClassName(h,text,256);
            if(text.ToString()!=type)return true;
            if(title!=null){
                GetWindowText(h,text,256);
                if(text.ToString()!=title)return true;
            }else if(!IsWindowVisible(h))return true;
            found=h;return false;
        },IntPtr.Zero);
        return found;
    }
    // Legacy builds have no update event. Invoke only our own menu items.
    static bool InvokeItem(IntPtr root,int pid,string label,string automationId){
        if(root==IntPtr.Zero)return false;
        var element=AutomationElement.FromHandle(root);
        if(element==null || element.Current.ProcessId!=pid)return false;
        var condition=new OrCondition(new PropertyCondition(AutomationElement.NameProperty,label),
            new PropertyCondition(AutomationElement.AutomationIdProperty,automationId));
        foreach(AutomationElement item in element.FindAll(TreeScope.Descendants,condition)){
            if(item.Current.ProcessId!=pid || !item.Current.IsEnabled || item.Current.IsOffscreen)continue;
            object pattern;
            if(item.TryGetCurrentPattern(InvokePattern.Pattern,out pattern)){
                Log("Invoke "+label+" on "+pid);
                ((InvokePattern)pattern).Invoke();return true;
            }
            if(label=="更多操作" && item.TryGetCurrentPattern(ExpandCollapsePattern.Pattern,out pattern)){
                ((ExpandCollapsePattern)pattern).Expand();return true;
            }
        }
        return false;
    }
    static bool LegacyExit(int pid){
        var quick=Window(pid,"WinUIDesktopWin32WindowClass","DualFusion · 快捷面板");
        if(quick==IntPtr.Zero)return false;
        var full=Window(pid,"WinUIDesktopWin32WindowClass","DualFusion · 完整面板");
        var visible=IsWindowVisible(quick)?quick:full;
        try{
            if(visible!=IntPtr.Zero && IsWindowVisible(visible) && InvokeItem(visible,pid,"更多操作","MoreActions")){
                for(int i=0;i<15;i++){
                    Thread.Sleep(80);
                    var flyout=Window(pid,"Microsoft.UI.Content.PopupWindowSiteBridge",null);
                    if(InvokeItem(flyout,pid,"退出 DualFusion","Quit") ||
                       InvokeItem(visible,pid,"退出 DualFusion","Quit"))return true;
                }
            }
        }catch(Exception ex){Log("Panel exit: "+ex.GetType().Name);}
        if(Window(pid,"#32768",null)!=IntPtr.Zero){
            Log("DualFusion tray already open, waiting for manual exit.");
            return true;
        }
        if(!PostMessage(quick,0x8041,(IntPtr)1,(IntPtr)0x205))return false;
        for(int i=0;i<30;i++){
            Thread.Sleep(50);
            var popup=Window(pid,"#32768",null);
            if(popup==IntPtr.Zero)continue;
            try{
                if(InvokeItem(popup,pid,"退出","LegacyTrayExit"))return true;
            }catch(Exception ex){Log("Tray exit: "+ex.GetType().Name);break;}
        }
        Log("Legacy exit unavailable. Waiting for the tray exit command.");
        return true;
    }
    [DllImport("kernel32.dll")]static extern IntPtr OpenProcess(uint access,bool inherit,int pid);
    [DllImport("kernel32.dll")]static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)]static extern bool QueryFullProcessImageName(IntPtr handle,int flags,StringBuilder path,ref int size);
    [DllImport("advapi32.dll")]static extern bool OpenProcessToken(IntPtr handle,int access,out IntPtr token);
    [DllImport("advapi32.dll")]static extern bool GetTokenInformation(IntPtr token,int info,out int value,int size,out int length);
    // A standard process cannot read MainModule for an elevated installation.
    // Request the same Windows privilege level only for our own installed path.
    static int CheckLevel(){
        using(var identity=System.Security.Principal.WindowsIdentity.GetCurrent()){
            if(new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))return 0;
        }
        foreach(var p in Process.GetProcessesByName("DualFusion")){
            using(p){
                try{if(p.SessionId!=Process.GetCurrentProcess().SessionId)continue;}
                catch(InvalidOperationException){continue;}
                var handle=OpenProcess(4096,false,p.Id);
                if(handle==IntPtr.Zero)continue;
                try{
                    int size=32768;
                    var path=new StringBuilder(size);
                    if(!QueryFullProcessImageName(handle,0,path,ref size) || !string.Equals(path.ToString(),App,StringComparison.OrdinalIgnoreCase))continue;
                    IntPtr token;
                    if(!OpenProcessToken(handle,8,out token))return 32;
                    try{
                        int elevation,length;
                        if(!GetTokenInformation(token,20,out elevation,4,out length))return 32;
                        if(elevation!=0)return 740;
                    }finally{CloseHandle(token);}
                }finally{CloseHandle(handle);}
            }
        }
        return 0;
    }
    static bool Ours(Process p){
        try{
            return p.SessionId==Process.GetCurrentProcess().SessionId &&
                string.Equals(p.MainModule.FileName,App,StringComparison.OrdinalIgnoreCase);
        }catch(System.ComponentModel.Win32Exception){return false;}
        catch(InvalidOperationException){return false;}
    }
    static int Prepare(){
        var running=Process.GetProcessesByName("DualFusion").Where(Ours).ToArray();
        if(running.Length==0){Log("No installed process running");return 0;}
        Log("Installed processes: "+string.Join(", ",running.Select(p=>p.Id.ToString())));
        bool paused=false,requested=false;
        foreach(var p in running){
            if(p.HasExited)continue;
            EventWaitHandle signal;
            if(EventWaitHandle.TryOpenExisting(@"Local\DualFusion.Update."+p.Id,out signal)){
                using(signal)
                using(var ack=new EventWaitHandle(false,EventResetMode.ManualReset,@"Local\DualFusion.Paused."+p.Id)){
                    Log("Requesting graceful shutdown "+p.Id);
                    requested=true;
                    signal.Set();
                    if(!p.WaitForExit(15000)){signal.Reset();return 32;}
                    paused=ack.WaitOne(0);
                    break;
                }
            }
        }
        if(!requested){
            var version=FileVersionInfo.GetVersionInfo(App);
            if(version.FileMajorPart!=2 || version.FileMinorPart>4)return 32;
            foreach(var p in running){
                if(!p.HasExited && (LegacyExit(p.Id) || p.HasExited)){requested=true;break;}
            }
        }
        if(!requested)return 32;
        foreach(var p in running)if(!p.WaitForExit(20000)){
            Log("Exit timeout, version unchanged. Close DualFusion from the tray before retrying.");
            return 32;
        }
        Log("Stopped installed app and guard, paused="+paused);
        return paused?11:10;
    }
    static Version Order(string label){
        var parts=label.Split('+')[0].Split(new[]{"-preview."},StringSplitOptions.None);
        var core=new Version(parts[0]);
        int revision=parts.Length==1?65535:int.Parse(parts[1]);
        if(parts.Length>2 || revision<1 || (parts.Length==2 && revision>65534))throw new InvalidDataException();
        return new Version(core.Major,core.Minor,core.Build,revision);
    }
    static bool InstalledVersion(string expected){
        var version=FileVersionInfo.GetVersionInfo(App);
        return Order(version.ProductVersion)==Order(expected);
    }
    static int Start(bool paused,string expected){
        if(!InstalledVersion(expected)){Log("Installed app version mismatch");return 31;}
        using(var app=Process.Start(new ProcessStartInfo(App,paused?"--tray --setup-start --paused":"--tray --setup-start"){
            UseShellExecute=false,WorkingDirectory=Path.GetDirectoryName(App)
        })){
            for(int i=0;i<150;i++){
                if(app.WaitForExit(100)){Log("Launch exited "+app.ExitCode);return 31;}
                EventWaitHandle signal;
                if(EventWaitHandle.TryOpenExisting(@"Local\DualFusion.Update."+app.Id,out signal)){
                    signal.Dispose();
                    if(app.WaitForExit(800) || !Ours(app) || !InstalledVersion(expected))return 31;
                    Log("Ready in tray, version="+expected+", pid="+app.Id);return 0;
                }
            }
            Log("Startup acknowledgement timed out");return 1460;
        }
    }
    static bool AllowVersion(Version current,Version next,string dll){return current<=next;}
    [MTAThread] static int Main(string[] args){
        try{
            switch(args[0]){
                case "level":return CheckLevel();
                case "verify":
                    Verify(0);Verify(1);
                    return (Installed(Names[0])?0:1)|(Installed(Names[1])?0:2);
                case "prepare":
                    if(File.Exists(App)){
                        var installed=FileVersionInfo.GetVersionInfo(App);
                        if(!AllowVersion(Order(installed.ProductVersion),Order(args[1]),Path.ChangeExtension(App,"dll"))){
                            Log("Refusing downgrade");return 1638;
                        }
                    }
                    Log("Starting "+args[1]);
                    int result=Dependencies();
                    if(result!=0)return 1603;
                    return Prepare();
                case "launch":return Start(args[1]=="11",args[2]);
                case "error":{
                    string resultCode=args.Length>1?args[1]:"";
                    string step=args.Length>2?args[2]:"";
                    string errRaw=args.Length>3?args[3]:"";
                    string attempts=args.Length>4?args[4]:"";
                    if(string.IsNullOrEmpty(step)){
                        Log("Setup failed "+resultCode);
                    }else{
                        string win32Detail=errRaw;
                        int errNum;
                        if(int.TryParse(errRaw,out errNum) && errNum!=0){
                            try{win32Detail=errNum+" ("+new System.ComponentModel.Win32Exception(errNum).Message+")";}
                            catch{}
                        }
                        Log("Setup failed result="+resultCode+" step="+step+" win32="+win32Detail+
                            (string.IsNullOrEmpty(attempts) || attempts=="0"?"":" attempts="+attempts));
                    }
                    return 0;
                }
                default:return 87;
            }
        }catch(Exception e){
            try{Log(e.ToString());}catch{}
            return 1603;
        }
    }
}

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DualFusion;

internal readonly record struct BuildId(Version Core,int Preview=0):IComparable<BuildId>
{
    internal static BuildId Current=>Read(DebugReport.Version)??throw new InvalidDataException();
    internal static BuildId? Read(string text){
        var parts=text.Split("-preview.",StringSplitOptions.None);
        if(parts.Length>2 || !Version.TryParse(parts[0],out var core) || core.Build<0 ||
           core.Revision!=-1 || core.Major>65535 || core.Minor>65535 || core.Build>65535)return null;
        int n=0;
        if(parts.Length==2 && (!int.TryParse(parts[1],out n) || n is <1 or >65534))return null;
        var id=new BuildId(core,n);
        return id.ToString()==text?id:null;
    }
    public override string ToString()=>Preview==0?Core.ToString():Core+"-preview."+Preview;
    public int CompareTo(BuildId other){
        int result=Core.CompareTo(other.Core);
        if(result!=0)return result;
        return (Preview==0?int.MaxValue:Preview).CompareTo(other.Preview==0?int.MaxValue:other.Preview);
    }
}

// Shared by metadata, asset download and each explicitly followed redirect.
internal sealed class UpdateRound(HttpClient client, int maxRequests = 8)
{
    internal int Requests {get;private set;}
    internal static bool IsAllowedHost(string host)=>
        host.Equals("github.com",StringComparison.OrdinalIgnoreCase) ||
        host.Equals("api.github.com",StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".githubusercontent.com",StringComparison.OrdinalIgnoreCase);
    internal async Task<HttpResponseMessage> Get(Uri url,CancellationToken token){
        token.ThrowIfCancellationRequested();
        if(Requests>=maxRequests)throw new InvalidOperationException("request limit");
        Requests++;
        return await client.GetAsync(url,HttpCompletionOption.ResponseHeadersRead,token).ConfigureAwait(false);
    }
    internal async Task<HttpResponseMessage> Open(Uri url,CancellationToken token){
        while(true){
            var response=await Get(url,token).ConfigureAwait(false);
            if(response.StatusCode==HttpStatusCode.OK)return response;
            using(response){
                if((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308))
                    throw new HttpRequestException($"HTTP {(int)response.StatusCode}",null,response.StatusCode);
                var loc=response.Headers.Location;
                if(loc==null)throw new HttpRequestException("Missing redirect location",null,response.StatusCode);
                var next=loc.IsAbsoluteUri?loc:new Uri(url,loc);
                if(next.Scheme!="https" || !next.IsDefaultPort || !string.IsNullOrEmpty(next.UserInfo) || !IsAllowedHost(next.Host))
                    throw new HttpRequestException($"Disallowed redirect host: {next.Host}",null,response.StatusCode);
                url=next;
            }
        }
    }
}

internal sealed record Release(BuildId Version,Uri Url,long Size,string Hash)
{
    internal const string Latest=Dashboard.Repository+"/releases";
    internal const string Api="https://api.github.com/repos/"+Dashboard.Slug+"/releases";
    internal static readonly HttpClient Client=new(new HttpClientHandler{
        AllowAutoRedirect=false,
        UseCookies=false,
        AutomaticDecompression=DecompressionMethods.All
    }){
        Timeout=Timeout.InfiniteTimeSpan,
        DefaultRequestHeaders={
            {"User-Agent","DualFusion/"+DebugReport.Version},
            {"Accept","application/vnd.github+json"}
        }
    };
    internal static Release? Parse(string json,BuildId current,bool preview=false){
        using var doc=JsonDocument.Parse(json);
        var root=doc.RootElement;
        JsonElement selected=default;
        var highest=current;
        foreach(var item in root.ValueKind==JsonValueKind.Array?root.EnumerateArray().ToArray():new[]{root}){
            if(item.GetProperty("draft").GetBoolean())continue;
            string tag=item.GetProperty("tag_name").GetString()??"";
            bool pre=item.GetProperty("prerelease").GetBoolean();
            if(pre && !preview || !tag.StartsWith('v') || BuildId.Read(tag[1..]) is not BuildId candidate ||
                pre!=(candidate.Preview>0) || candidate.CompareTo(highest)<=0)continue;
            highest=candidate;
            selected=item;
        }
        if(selected.ValueKind==JsonValueKind.Undefined)return null;
        string name=$"DualFusion-{highest}-Setup.exe";
        var asset=selected.GetProperty("assets").EnumerateArray().Single(a=>a.GetProperty("name").GetString()==name);
        string url=Dashboard.Repository+"/releases/download/v"+highest+"/"+name;
        var size=asset.GetProperty("size").GetInt64();
        string hash=asset.GetProperty("digest").GetString()??"";
        if(asset.GetProperty("browser_download_url").GetString()!=url || size is <=0 or >268435456 ||
            !hash.StartsWith("sha256:",StringComparison.Ordinal) || hash.Length!=71 || !hash.Skip(7).All(Uri.IsHexDigit))
            throw new InvalidDataException();
        return new(highest,new Uri(url),size,hash[7..]);
    }
    internal static async Task<Release?> Check(UpdateRound round,bool preview,CancellationToken token){
        using var response=await round.Get(new Uri(Api+(preview?"?per_page=100":"/latest")),token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(8388608,token).ConfigureAwait(false);
        return Parse(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false),BuildId.Current,preview);
    }
    internal async Task VerifyCopy(Stream source,Stream dest,CancellationToken token,Action<long,long>? onProgress=null,int readStallMs=45000){
        using var sha=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer=new byte[81920];
        long received=0;
        long lastReport=0;
        onProgress?.Invoke(0,Size);
        while(true){
            using var chunkCts=CancellationTokenSource.CreateLinkedTokenSource(token);
            chunkCts.CancelAfter(readStallMs);
            int length=await source.ReadAsync(buffer,chunkCts.Token).ConfigureAwait(false);
            if(length==0)break;
            if((received+=length)>Size)throw new InvalidDataException();
            sha.AppendData(buffer,0,length);
            await dest.WriteAsync(buffer.AsMemory(0,length),token).ConfigureAwait(false);
            long now=Environment.TickCount64;
            if(onProgress!=null && (now-lastReport>=120 || received==Size)){
                lastReport=now;
                onProgress(received,Size);
            }
        }
        if(received!=Size || !Convert.ToHexString(sha.GetHashAndReset()).Equals(Hash,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
    }
    internal async Task<string> Download(UpdateRound round,CancellationToken token,Action<long,long>? onProgress=null){
        using var response=await round.Open(Url,token).ConfigureAwait(false);
        using var source=await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        Directory.CreateDirectory(Cache);
        string file=Path.Combine(Cache,Guid.NewGuid().ToString("N")+".exe");
        try{
            using var output=new FileStream(file+".partial",FileMode.CreateNew,FileAccess.Write,FileShare.None,81920,true);
            await VerifyCopy(source,output,token,onProgress).ConfigureAwait(false);
        }catch{try{File.Delete(file+".partial");}catch{}throw;}
        File.Move(file+".partial",file);
        return file;
    }
    internal static string Cache=>Path.Combine(Settings.Folder,"updates");
    internal static void Cleanup(){
        try{
            if(!Directory.Exists(Cache))return;
            foreach(var path in Directory.EnumerateFiles(Cache)){
                var name=Path.GetFileName(path);
                if(name.Length>32 && Guid.TryParseExact(name[..32],"N",out _) && name[32..] is ".exe" or ".exe.partial")
                    try{File.Delete(path);}catch(IOException){}
            }
        }catch(Exception e){Log.Write("更新缓存："+e.GetType().Name);}
    }
}

internal sealed record UpdateOptions(bool Startup=true,bool Automatic=false,bool Preview=false)
{
    internal static UpdateOptions Parse(string json)=>JsonSerializer.Deserialize<UpdateOptions>(json)??new();
}

public partial class App
{
    static string OptionsFile=>Path.Combine(Settings.Folder,"updates.json");
    internal UpdateOptions Updates {get;private set;}=new();
    internal bool Automatic=>Updates.Automatic;
    internal bool Updating {get;private set;}
    internal bool UpdateInstalling {get;private set;}
    internal string UpdateStatus {get;private set;}="";
    internal string DisplayUpdateStatus=>string.IsNullOrEmpty(UpdateStatus)?L.T("尚未检查","Not checked yet"):UpdateStatus;
    internal Release? Available {get;private set;}
    CancellationTokenSource? updateJob;
    bool updateUserCanceled;
    long checkDue=long.MaxValue,quietSince;
    const long Interval=12*60*60*1000L;
    bool pendingAuto,autoHandoff;
    internal void CancelUpdate(){
        if(!Updating || UpdateInstalling)return;
        updateUserCanceled=true;
        try{updateJob?.Cancel();}catch{}
    }
    static bool Installed=>string.Equals(Environment.ProcessPath,Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Programs","DualFusion","DualFusion.exe"),
        StringComparison.OrdinalIgnoreCase);
    void StartUpdates(){
        if(!Installed)return;
        Release.Cleanup();
        try{if(File.Exists(OptionsFile))Updates=UpdateOptions.Parse(File.ReadAllText(OptionsFile));}
        catch(Exception e){Updates=new(false);Log.Write("更新偏好："+e.GetType().Name);}
        checkDue=NextCheck(Environment.TickCount64,Updates,true);
    }
    internal static long NextCheck(long now,UpdateOptions prefs,bool start)=>
        start && prefs.Startup?now+5000:prefs.Automatic?now+Interval:long.MaxValue;
    internal void SetUpdates(UpdateOptions value){
        if(!Testing){
            if(!Installed)throw new InvalidOperationException();
            Directory.CreateDirectory(Settings.Folder);
            File.WriteAllText(OptionsFile+".tmp",JsonSerializer.Serialize(value));
            File.Move(OptionsFile+".tmp",OptionsFile,true);
        }
        bool channel=value.Preview!=Updates.Preview;
        Updates=value;
        pendingAuto=false;
        checkDue=NextCheck(Environment.TickCount64,value,false);
        if(channel){
            Available=null;
            UpdateStatus=L.T("渠道已切换，点「检查更新」获取版本","Channel changed — click Check to refresh");
        }else if(Available!=null)UpdateStatus=L.F("发现 {0}","Found {0}",Available.Version);
        updateUserCanceled=true;
        updateJob?.Cancel();
    }
    internal static bool SafeToRestart(bool visible,bool busy,bool hasApp,bool connected,bool paused,bool direct)=>
        !visible && !busy && !hasApp && !connected && (paused || direct);
    bool Idle()=>SafeToRestart(quickWindow.AppWindow.IsVisible || companionWindow.AppWindow.IsVisible ||
        radial?.IsOpen==true,Busy || dirty || Draft.IsDirty || ModeCandidate.Active || quitting || permissionPending,
        active?.Exe!="",engine?.Current.Connected==true,Paused,engine?.Current.Released==true);
    void ScheduleUpdates(long now){
        if(Updating || quitting)return;
        if(now>=checkDue){_=RunUpdate(false,true);return;}
        if(!Automatic || !pendingAuto)return;
        if(!Idle()){quietSince=0;return;}
        if(quietSince==0)quietSince=now;
        if(now-quietSince>=30000)_=RunUpdate(true,true);
    }
    static string FormatExitCode(int code)=>code switch{
        80=>L.T("安装目录非标准安装 (代码 80)，请从「发布」手动安装一次","Non-standard install folder (code 80); run installer from Releases once"),
        32=>L.T("旧版本未能自动退出 (代码 32)，请退出后重试","Previous instance did not exit (code 32); quit and retry"),
        740=>L.T("需要管理员权限完成安装 (代码 740)","Administrator elevation required (code 740)"),
        1618=>L.T("已有安装程序在运行 (代码 1618)，请稍候","Another installer is already running (code 1618)"),
        1638=>L.T("已安装更新版本，跳过降级 (代码 1638)","Newer version already installed (code 1638)"),
        1460=>L.T("新版本启动确认超时 (代码 1460)，请查看托盘","New version startup timed out (code 1460)"),
        _=>L.F("本次安装未完成 (代码 {0})，请查看 setup.log","Install did not finish (code {0}); check setup.log",code)
    };
    internal async Task RunUpdate(bool install,bool background=false){
        if(Testing || Updating || quitting || (background && install && !Automatic))return;
        Updating=true;UpdateInstalling=false;updateUserCanceled=false;pendingAuto=false;quietSince=0;
        using var job=updateJob=new CancellationTokenSource(install?TimeSpan.FromMinutes(15):TimeSpan.FromSeconds(20));
        checkDue=NextCheck(Environment.TickCount64,Updates,false);
        string? path=null;
        try{
            if(!install){
                UpdateStatus=L.T("正在检查…","Checking…");companion.RefreshUpdate();
                Available=null;
                var checkRound=new UpdateRound(Release.Client);
                var latest=await Release.Check(checkRound,Updates.Preview,job.Token);
                job.Token.ThrowIfCancellationRequested();
                Available=latest;
                if(Available==null){UpdateStatus=L.T("已是最新版本","Up to date");return;}
                pendingAuto=background && Automatic;
                UpdateStatus=L.F("发现 {0}{1}","Found {0}{1}",Available.Version,pendingAuto?L.T("，等待空闲"," (waiting until idle)"):"");
                if(background)shell?.Notify(UpdateStatus+L.T("。打开「关于」查看。",". Open About to install."));
                return;
            }
            if(Available is not Release release || !Installed){UpdateStatus=L.T("请从发布页下载安装包","Download the installer from Releases");return;}
            UpdateStatus=L.F("正在连接下载 {0}…","Connecting to download {0}…",release.Version);companion.RefreshUpdate();
            void ReportProgress(long got,long total){
                if(quitting || total<=0)return;
                double mbGot=got/1048576.0,mbTotal=total/1048576.0;
                int pct=(int)Math.Clamp(got*100L/total,0,100);
                string status=L.F("正在下载 {0:0.0} / {1:0.0} MB ({2}%)…","Downloading {0:0.0} / {1:0.0} MB ({2}%)…",mbGot,mbTotal,pct);
                companion.DispatcherQueue.TryEnqueue(()=>{
                    if(!Updating || UpdateInstalling || quitting)return;
                    UpdateStatus=status;
                    companion.RefreshUpdate();
                });
            }
            for(int attempt=0;;attempt++){
                try{
                    var dlRound=new UpdateRound(Release.Client);
                    path=await release.Download(dlRound,job.Token,ReportProgress);
                    break;
                }catch(Exception ex) when (attempt==0 && !updateUserCanceled && !job.IsCancellationRequested &&
                    (ex is HttpRequestException || ex is IOException || ex is OperationCanceledException)){
                    Log.Write($"更新下载第 1 次失败，准备重试：{ex.GetType().Name} {ex.Message}");
                    UpdateStatus=L.T("连接波动，正在自动重试下载…","Connection interrupted, retrying download…");
                    companion.RefreshUpdate();
                    await Task.Delay(1200,job.Token);
                }
            }
            UpdateStatus=L.T("正在校验安装包…","Verifying installer checksum…");companion.RefreshUpdate();
            using var guard=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
            var digest=await SHA256.HashDataAsync(guard,job.Token);
            if(!Convert.ToHexString(digest).Equals(release.Hash,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException();
            job.Token.ThrowIfCancellationRequested();
            if(quitting)return;
            if(background && (!Automatic || !Idle())){
                UpdateStatus=L.T("已恢复使用，暂停安装。下次检查时再试。","Controller active; auto-install deferred.");return;
            }
            if(!background && Busy){UpdateStatus=L.T("请先关闭对话框，再重新安装","Close open dialogs and retry install");return;}
            autoHandoff=background;
            UpdateInstalling=true;
            UpdateStatus=L.T("正在安装并重启…","Installing & restarting…");companion.RefreshUpdate();
            using var setup=Process.Start(new ProcessStartInfo(path,"/S"){UseShellExecute=false,WorkingDirectory=Release.Cache})!;
            guard.Dispose();
            await setup.WaitForExitAsync();
            Log.Write($"更新安装器退出：code={setup.ExitCode}");
            UpdateStatus=FormatExitCode(setup.ExitCode);
        }catch(Exception e){
            if(!install)Available=null;
            if(!updateUserCanceled)checkDue=long.MaxValue;
            UpdateStatus=e switch{
                InvalidDataException=>L.T("更新包校验失败，未安装","Checksum verification failed"),
                OperationCanceledException when updateUserCanceled=>Available!=null
                    ?L.F("已取消下载，仍可点「更新并重启」安装 {0}","Download canceled — click Install to retry {0}",Available.Version)
                    :L.T("已取消检查","Update check canceled"),
                OperationCanceledException=>L.T("连接或下载超时，请重试或点击右侧「发布」","Connection or download timed out; retry or open Releases"),
                HttpRequestException h when h.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests=>
                    L.T("GitHub API 限流，请稍后再试或点击「发布」","GitHub API rate-limited; retry later or open Releases"),
                HttpRequestException h when h.StatusCode is HttpStatusCode code=>
                    L.F("网络请求失败 (HTTP {0})，请重试或点「发布」","Network request failed (HTTP {0}); retry or open Releases",(int)code),
                InvalidOperationException when e.Message=="request limit"=>L.T("重定向次数过多，请点击「发布」手动下载","Too many redirects; download from Releases"),
                _=>L.T("更新失败，请稍后重试或点击「发布」","Update failed; retry later or visit Releases")};
            if(!quitting){
                string detail=e.InnerException!=null?$"{e.GetType().Name}: {e.Message} ({e.InnerException.GetType().Name}: {e.InnerException.Message})":$"{e.GetType().Name}: {e.Message}";
                Log.Write("更新："+detail);
            }
            if(!quitting && !updateUserCanceled && (background || e is OperationCanceledException))shell?.Notify(UpdateStatus);
        }finally{
            if(path!=null)try{File.Delete(path);}catch(Exception){}
            updateJob=null;Updating=false;UpdateInstalling=false;updateUserCanceled=false;autoHandoff=false;
            if(!quitting)companion.RefreshUpdate();
        }
    }
}

public sealed partial class Dashboard
{
    internal Button? CheckUpdate,InstallUpdate,CancelUpdateBtn;
    internal ToggleSwitch? AutoUpdate;
    internal PageComboBox? UpdateChannel;
    TextBlock? updateText;
    internal void RefreshUpdate(){
        if(CheckUpdate==null || updateText==null || InstallUpdate==null)return;
        CheckUpdate.IsEnabled=!app.Updating;
        CheckUpdate.Visibility=app.Updating && !app.UpdateInstalling?Visibility.Collapsed:Visibility.Visible;
        if(CancelUpdateBtn!=null)CancelUpdateBtn.Visibility=app.Updating && !app.UpdateInstalling?Visibility.Visible:Visibility.Collapsed;
        InstallUpdate.Visibility=app.Available!=null && !app.Updating?Visibility.Visible:Visibility.Collapsed;
        InstallUpdate.IsEnabled=!app.Updating;
        updateText.Text=app.DisplayUpdateStatus;
    }
    void UpdateSettingsRows(){
        SettingsSection(Page,L.T("软件更新","Updates"));

        CheckUpdate=new Button{Content=L.T("检查更新","Check"),Height=26,Padding=new(9,0,9,0),CornerRadius=new(4),FontSize=12};
        CancelUpdateBtn=new Button{Content=L.T("取消","Cancel"),Height=26,Padding=new(9,0,9,0),CornerRadius=new(4),FontSize=12,Visibility=Visibility.Collapsed};
        InstallUpdate=new Button{Content=L.T("更新并重启","Install & Restart"),Height=26,Padding=new(9,0,9,0),CornerRadius=new(4),FontSize=12,Style=(Style)Application.Current.Resources["AccentButtonStyle"]};
        CheckUpdate.Click+=async (_,_)=>await app.RunUpdate(false);
        CancelUpdateBtn.Click+=(_,_)=>app.CancelUpdate();
        InstallUpdate.Click+=async (_,_)=>{
            if(App.Testing || await app.ConfirmAsync(XamlRoot,RequestedTheme,L.T("更新并重启","Install & Restart"),L.T("安装时会短暂断开手柄并重启到托盘，确定现在更新？","Controller will briefly disconnect while updating and restarting to tray. Continue?")))
                await app.RunUpdate(true);
        };
        var row1Grid=MakeInlineRow("\uE895",L.T("检查更新","Check for updates"),app.DisplayUpdateStatus,
            new StackPanel{Orientation=Orientation.Horizontal,Spacing=6,Children={CheckUpdate,CancelUpdateBtn,InstallUpdate,ProjectLink(L.T("发布","Releases"),Release.Latest)}});
        updateText=(TextBlock)((StackPanel)row1Grid.Children[1]).Children[1];

        var startupToggle=CreateBoundToggle(L.T("启动时自动检查","Check on startup"),app.Updates.Startup,v=>app.SetUpdates(app.Updates with{Startup=v}));
        var row2=MakeInlineRow("\uE777",L.T("启动时自动检查","Check on startup"),null,startupToggle);

        AutoUpdate=CreateBoundToggle(L.T("空闲时自动安装","Auto-install when idle"),app.Automatic,v=>app.SetUpdates(app.Updates with{Automatic=v}));
        var row3=MakeInlineRow("\uE896",L.T("空闲时自动安装","Auto-install when idle"),L.T("收起面板且直连或暂停时","When hidden & Direct or paused"),AutoUpdate);

        var channel=UpdateChannel=new PageComboBox{ItemsSource=new[]{L.T("正式版","Stable"),L.T("预览版","Preview")},SelectedIndex=app.Updates.Preview?1:0,Width=124};
        var row4=MakeInlineRow("\uE74C",L.T("更新渠道","Update channel"),null,channel);
        bool restoring=false;
        channel.SelectionChanged+=(_,_)=>{
            if(restoring || channel.SelectedIndex<0 || Tab!=6)return;
            bool preview=channel.SelectedIndex==1;
            if(preview==app.Updates.Preview)return;
            try{app.SetUpdates(app.Updates with{Preview=preview});RefreshUpdate();}
            catch{
                restoring=true;channel.SelectedIndex=app.Updates.Preview?1:0;restoring=false;
                if(updateText!=null)updateText.Text=L.T("无法保存，请使用已安装的版本。","Cannot save; requires installed version.");
            }
        };
        Page.Children.Add(SettingsGroupCard(row1Grid,row2,row3,row4));
        RefreshUpdate();
    }
}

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

internal enum MirrorMode
{
    Default = 0,
    Direct = 1,
    Custom = 2
}

internal static class MirrorUrl
{
    internal const string DefaultPrimary = "https://gh-proxy.org/";
    internal const string DefaultSecondary = "https://hk.gh-proxy.org/";

    internal static string? Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim();
        if (s.Any(char.IsWhiteSpace)) return null;
        if (!s.Contains("://", StringComparison.Ordinal)) s = "https://" + s;
        bool hasTemplate = s.Contains("{url}", StringComparison.Ordinal);
        string probe = hasTemplate ? s.Replace("{url}", "https://github.com/a/b", StringComparison.Ordinal) : s;
        if (!Uri.TryCreate(probe, UriKind.Absolute, out var uri) ||
            !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(uri.Host) ||
            !string.IsNullOrEmpty(uri.UserInfo))
            return null;
        if (!hasTemplate && !s.EndsWith('/')) s += "/";
        return s;
    }

    internal static string HostOf(string? mirror)
    {
        string? norm = Normalize(mirror);
        if (norm == null) return "";
        string probe = norm.Replace("{url}", "https://github.com/", StringComparison.Ordinal);
        return Uri.TryCreate(probe, UriKind.Absolute, out var u) ? u.Host : "";
    }

    internal static (Uri Url, string? MirrorHost, string Label) Apply(string mirror, Uri target)
    {
        string norm = Normalize(mirror) ?? throw new InvalidDataException("Invalid mirror URL");
        string full = norm.Contains("{url}", StringComparison.Ordinal)
            ? norm.Replace("{url}", target.AbsoluteUri, StringComparison.Ordinal)
            : norm + target.AbsoluteUri;
        var built = new Uri(full);
        string host = HostOf(norm);
        return (built, host, host);
    }

    internal static (Uri Url, string? MirrorHost, string Label)[] CheckRoutes(UpdateOptions opts, Uri apiUri) => opts.Mirror switch
    {
        MirrorMode.Direct => [(apiUri, null, "GitHub")],
        MirrorMode.Custom when Normalize(opts.CustomMirror) is string custom => [Apply(custom, apiUri), (apiUri, null, "GitHub")],
        _ => [Apply(DefaultPrimary, apiUri), (apiUri, null, "GitHub")]
    };

    internal static (Uri Url, string? MirrorHost, string Label)[] DownloadRoutes(UpdateOptions opts, Uri assetUri) => opts.Mirror switch
    {
        MirrorMode.Direct => [(assetUri, null, "GitHub")],
        MirrorMode.Custom when Normalize(opts.CustomMirror) is string custom => [Apply(custom, assetUri), (assetUri, null, "GitHub")],
        _ => [Apply(DefaultPrimary, assetUri), Apply(DefaultSecondary, assetUri), (assetUri, null, "GitHub")]
    };
}

// Shared by metadata, asset download and each explicitly followed redirect.
internal sealed class UpdateRound(HttpClient client, int maxRequests = 8, string? extraAllowedHost = null)
{
    internal int Requests {get;private set;}
    internal static bool IsAllowedHost(string host, string? extraAllowedHost = null)=>
        host.Equals("github.com",StringComparison.OrdinalIgnoreCase) ||
        host.Equals("api.github.com",StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".githubusercontent.com",StringComparison.OrdinalIgnoreCase) ||
        (!string.IsNullOrEmpty(extraAllowedHost) &&
            (host.Equals(extraAllowedHost,StringComparison.OrdinalIgnoreCase) ||
             host.EndsWith("."+extraAllowedHost,StringComparison.OrdinalIgnoreCase)));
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
                if(next.Scheme!="https" || !next.IsDefaultPort || !string.IsNullOrEmpty(next.UserInfo) || !IsAllowedHost(next.Host,extraAllowedHost))
                    throw new HttpRequestException($"Disallowed redirect host: {next.Host}",null,response.StatusCode);
                url=next;
            }
        }
    }
}

internal sealed record Release(BuildId Version,Uri Url,long Size,string Hash,Uri? ReleasePageUrl=null)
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
    internal static Release? Parse(string json,BuildId current,bool preview=false,bool preferPortable=false){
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
        string setupName=$"DualFusion-{highest}-Setup.exe";
        string portableName=$"DualFusion-{highest}-Portable.zip";
        var assets=selected.GetProperty("assets").EnumerateArray().ToArray();
        string name=setupName;
        var asset=preferPortable ? assets.FirstOrDefault(a=>a.GetProperty("name").GetString()==portableName) : default;
        if(asset.ValueKind!=JsonValueKind.Undefined) name=portableName;
        else asset=assets.FirstOrDefault(a=>a.GetProperty("name").GetString()==setupName);
        if(asset.ValueKind==JsonValueKind.Undefined)return null;
        string url=Dashboard.Repository+"/releases/download/v"+highest+"/"+name;
        var size=asset.GetProperty("size").GetInt64();
        string hash=asset.GetProperty("digest").GetString()??"";
        if(asset.GetProperty("browser_download_url").GetString()!=url || size is <=0 or >268435456 ||
            !hash.StartsWith("sha256:",StringComparison.Ordinal) || hash.Length!=71 || !hash.Skip(7).All(Uri.IsHexDigit))
            throw new InvalidDataException();
        return new(highest,new Uri(url),size,hash[7..],new Uri(Dashboard.Repository+"/releases/tag/v"+highest));
    }
    internal static async Task<Release?> Check(UpdateRound round,bool preview,CancellationToken token,Uri? apiOverride=null){
        var target=apiOverride??new Uri(Api+(preview?"?per_page=100":"/latest"));
        using var response=await round.Open(target,token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(8388608,token).ConfigureAwait(false);
        return Parse(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false),BuildId.Current,preview,Settings.IsPortable);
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
    internal async Task<string> Download(UpdateRound round,CancellationToken token,Action<long,long>? onProgress=null,Uri? urlOverride=null){
        using var response=await round.Open(urlOverride??Url,token).ConfigureAwait(false);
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

internal sealed record UpdateOptions(bool Startup=true,bool Automatic=false,bool Preview=false,MirrorMode Mirror=MirrorMode.Default,string CustomMirror="")
{
    internal static UpdateOptions Parse(string json){
        var parsed=JsonSerializer.Deserialize(json,AppJsonContext.Default.UpdateOptions)??new();
        var mirror=Enum.IsDefined(parsed.Mirror)?parsed.Mirror:MirrorMode.Default;
        string custom=MirrorUrl.Normalize(parsed.CustomMirror)??"";
        return parsed with{Mirror=mirror,CustomMirror=custom};
    }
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
    static bool Installed=>CoreRuntime.IsInstalled;
    static bool CanCheckUpdates=>CoreRuntime.IsInstalled || Settings.IsPortable;
    void StartUpdates(){
        if(StoreEnv.IsStoreBuild || !CanCheckUpdates)return;
        Release.Cleanup();
        try{if(File.Exists(OptionsFile))Updates=UpdateOptions.Parse(File.ReadAllText(OptionsFile));}
        catch(Exception e){Updates=new(false);Log.Write("更新偏好："+e.GetType().Name);}
        if(Settings.IsPortable && Updates.Automatic)Updates=Updates with{Automatic=false};
        checkDue=NextCheck(Environment.TickCount64,Updates,true);
    }
    internal static long NextCheck(long now,UpdateOptions prefs,bool start)=>
        start && prefs.Startup?now+5000:!Settings.IsPortable && prefs.Automatic?now+Interval:long.MaxValue;
    internal void SetUpdates(UpdateOptions value){
        if(Settings.IsPortable && value.Automatic)value=value with{Automatic=false};
        if(!Testing){
            if(!CanCheckUpdates)throw new InvalidOperationException();
            Directory.CreateDirectory(Settings.Folder);
            File.WriteAllText(OptionsFile+".tmp",JsonSerializer.Serialize(value,AppJsonContext.Default.UpdateOptions));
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
    bool Idle()=>SafeToRestart(quickWindow.AppWindow.IsVisible || companionWindow?.AppWindow.IsVisible==true ||
        onboarding?.IsVisible==true || radial?.IsOpen==true,Busy || dirty || Draft.IsDirty || ModeCandidate.Active || quitting || permissionPending,
        active?.Exe!="",engine?.Current.Connected==true,Paused,engine?.Current.Released==true);
    void ScheduleUpdates(long now){
        if(StoreEnv.IsStoreBuild || Updating || quitting)return;
        if(now>=checkDue){_=RunUpdate(false,true);return;}
        if(!Automatic || !pendingAuto)return;
        if(!Idle()){quietSince=0;return;}
        if(quietSince==0)quietSince=now;
        if(now-quietSince>=30000)_=RunUpdate(true,true);
    }
    static string FormatExitCode(int code)=>code switch{
        5=>L.T("安装目录无写入权限 (代码 5)，请以管理员运行或从「发布」重新选择安装目录","No write permission to install folder (code 5); run as admin or reinstall to a writable folder"),
        80=>L.T("安装目录无效或已被其他文件占用 (代码 80)，请从「发布」手动安装一次","Install folder is invalid or occupied by other files (code 80); run installer from Releases once"),
        32=>L.T("旧版本未能自动退出 (代码 32)，请退出后重试","Previous instance did not exit (code 32); quit and retry"),
        740=>L.T("需要管理员权限完成安装 (代码 740)","Administrator elevation required (code 740)"),
        1010=>L.T("开机自启动注册表项同步失败 (代码 1010)，请检查安全软件拦截或查看 setup.log","Login startup registry sync failed (code 1010); check security software or setup.log"),
        1618=>L.T("已有安装程序在运行 (代码 1618)，请稍候","Another installer is already running (code 1618)"),
        1627=>L.T("开机启动任务或安装注册信息同步/回滚失败 (代码 1627)，请查看 setup.log","Startup task or registration sync/rollback failed (code 1627); check setup.log"),
        1638=>L.T("已安装更新版本，跳过降级 (代码 1638)","Newer version already installed (code 1638)"),
        1460=>L.T("新版本启动确认超时 (代码 1460)，请查看托盘","New version startup timed out (code 1460)"),
        _=>L.F("本次安装未完成 (代码 {0})，请查看 setup.log","Install did not finish (code {0}); check setup.log",code)
    };
    internal async Task RunUpdate(bool install,bool background=false){
        if(StoreEnv.IsStoreBuild || Testing || Updating || quitting || (background && install && !Automatic))return;
        Updating=true;UpdateInstalling=false;updateUserCanceled=false;pendingAuto=false;quietSince=0;
        using var job=updateJob=new CancellationTokenSource(install?TimeSpan.FromMinutes(15):TimeSpan.FromSeconds(20));
        checkDue=NextCheck(Environment.TickCount64,Updates,false);
        string? path=null;
        try{
            if(!install){
                UpdateStatus=L.T("正在检查…","Checking…");companion?.RefreshUpdate();
                Available=null;
                var apiUri=new Uri(Release.Api+(Updates.Preview?"?per_page=100":"/latest"));
                var routes=MirrorUrl.CheckRoutes(Updates,apiUri);
                Release? latest=null;
                Exception? lastErr=null;
                for(int r=0;r<routes.Length;r++){
                    var (routeUrl,mirrorHost,label)=routes[r];
                    try{
                        using var routeCts=CancellationTokenSource.CreateLinkedTokenSource(job.Token);
                        if(r<routes.Length-1)routeCts.CancelAfter(TimeSpan.FromSeconds(10));
                        var checkRound=new UpdateRound(Release.Client,extraAllowedHost:mirrorHost);
                        latest=await Release.Check(checkRound,Updates.Preview,routeCts.Token,routeUrl);
                        lastErr=null;
                        break;
                    }catch(Exception ex) when (!updateUserCanceled && !job.IsCancellationRequested && r<routes.Length-1){
                        lastErr=ex;
                        Log.Write($"检查更新经由 {label} 失败，自动回退下一线路：{ex.GetType().Name} {ex.Message}");
                        UpdateStatus=L.F("镜像检查失败，正在尝试 {0}…","Mirror failed, trying {0}…",routes[r+1].Label);
                        companion?.RefreshUpdate();
                    }
                }
                if(lastErr!=null)throw lastErr;
                job.Token.ThrowIfCancellationRequested();
                Available=latest;
                if(Available==null){UpdateStatus=L.T("已是最新版本","Up to date");return;}
                pendingAuto=background && Automatic && Installed;
                UpdateStatus=L.F("发现 {0}{1}","Found {0}{1}",Available.Version,pendingAuto?L.T("，等待空闲"," (waiting until idle)"):Settings.IsPortable?L.T("（便携版请到发布页下载）"," (download Portable.zip from Releases)"):"");
                if(background)shell?.Notify(UpdateStatus+L.T("。打开「关于」查看。",". Open About to install."));
                return;
            }
            if(Settings.IsPortable){
                StoreEnv.OpenUrl(Available?.ReleasePageUrl?.AbsoluteUri ?? Release.Latest);
                UpdateStatus=L.T("便携版请从发布页下载 Portable.zip 解压覆盖","Download Portable.zip from Releases to update");
                return;
            }
            if(Available is not Release release || !Installed){UpdateStatus=L.T("请从发布页下载安装包","Download the installer from Releases");return;}
            var dlRoutes=MirrorUrl.DownloadRoutes(Updates,release.Url);
            Exception? dlErr=null;
            for(int r=0;r<dlRoutes.Length;r++){
                var (routeUrl,mirrorHost,label)=dlRoutes[r];
                UpdateStatus=L.F("正在通过 {0} 下载 {1}…","Downloading {1} via {0}…",label,release.Version);companion?.RefreshUpdate();
                void ReportProgress(long got,long total){
                    if(quitting || total<=0)return;
                    double mbGot=got/1048576.0,mbTotal=total/1048576.0;
                    int pct=(int)Math.Clamp(got*100L/total,0,100);
                    string status=L.F("正在下载 {0:0.0} / {1:0.0} MB ({2}%) · {3}","Downloading {0:0.0} / {1:0.0} MB ({2}%) · {3}",mbGot,mbTotal,pct,label);
                    quickWindow.DispatcherQueue.TryEnqueue(()=>{
                        if(!Updating || UpdateInstalling || quitting)return;
                        UpdateStatus=status;
                        companion?.RefreshUpdate();
                    });
                }
                try{
                    var dlRound=new UpdateRound(Release.Client,extraAllowedHost:mirrorHost);
                    path=await release.Download(dlRound,job.Token,ReportProgress,routeUrl);
                    dlErr=null;
                    break;
                }catch(Exception ex) when (!updateUserCanceled && !job.IsCancellationRequested && r<dlRoutes.Length-1 &&
                    (ex is HttpRequestException || ex is IOException || ex is InvalidDataException || ex is OperationCanceledException)){
                    dlErr=ex;
                    Log.Write($"更新下载经由 {label} 失败，自动切换 {dlRoutes[r+1].Label}：{ex.GetType().Name} {ex.Message}");
                    UpdateStatus=L.F("{0} 下载失败，正在切换 {1}…","{0} failed, switching to {1}…",label,dlRoutes[r+1].Label);
                    companion?.RefreshUpdate();
                    await Task.Delay(500,job.Token);
                }
            }
            if(dlErr!=null || path==null)throw dlErr??new HttpRequestException("Download failed");
            UpdateStatus=L.T("正在校验安装包…","Verifying installer checksum…");companion?.RefreshUpdate();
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
            UpdateStatus=L.T("正在安装并重启…","Installing & restarting…");companion?.RefreshUpdate();
            using var setup=Process.Start(new ProcessStartInfo(path,"/S"){UseShellExecute=false,WorkingDirectory=Release.Cache})!;
            guard.Dispose();
            await setup.WaitForExitAsync();
            Log.Write($"更新安装器退出：code={setup.ExitCode}");
            UpdateStatus=FormatExitCode(setup.ExitCode);
        }catch(Exception e){
            if(!install)Available=null;
            if(!updateUserCanceled)checkDue=NextCheck(Environment.TickCount64,Updates,false);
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
            if(!quitting)companion?.RefreshUpdate();
        }
    }
}

public sealed partial class Dashboard
{
    internal Button? CheckUpdate,InstallUpdate,CancelUpdateBtn,EditMirrorBtn;
    internal ToggleSwitch? AutoUpdate;
    internal PageComboBox? UpdateChannel,UpdateMirror;
    TextBlock? updateText,mirrorSubText;
    internal void RefreshUpdate(){
        if(CheckUpdate==null || updateText==null || InstallUpdate==null)return;
        CheckUpdate.IsEnabled=!app.Updating;
        CheckUpdate.Visibility=app.Updating && !app.UpdateInstalling?Visibility.Collapsed:Visibility.Visible;
        if(CancelUpdateBtn!=null)CancelUpdateBtn.Visibility=app.Updating && !app.UpdateInstalling?Visibility.Visible:Visibility.Collapsed;
        InstallUpdate.Visibility=app.Available!=null && !app.Updating?Visibility.Visible:Visibility.Collapsed;
        InstallUpdate.IsEnabled=!app.Updating;
        updateText.Text=app.DisplayUpdateStatus;
        RefreshMirrorSummary();
    }
    void RefreshMirrorSummary(){
        if(mirrorSubText==null)return;
        string host=MirrorUrl.HostOf(app.Updates.CustomMirror);
        mirrorSubText.Text=app.Updates.Mirror switch{
            MirrorMode.Direct=>L.T("直连 GitHub 官方源","Direct official GitHub"),
            MirrorMode.Custom when !string.IsNullOrEmpty(host)=>L.F("{0}（失败自动回退直连）","{0} (auto-fallback)",host),
            MirrorMode.Custom=>L.T("未填写地址，将使用默认镜像","Not set — using default mirror"),
            _=>L.T("gh-proxy.org（失败自动回退直连）","gh-proxy.org (auto-fallback)")
        };
        if(EditMirrorBtn!=null)EditMirrorBtn.Visibility=app.Updates.Mirror==MirrorMode.Custom?Visibility.Visible:Visibility.Collapsed;
    }
    async Task<bool> EditCustomMirrorAsync(){
        var box=new TextBox{
            Text=string.IsNullOrEmpty(app.Updates.CustomMirror)?MirrorUrl.DefaultPrimary:app.Updates.CustomMirror,
            PlaceholderText=MirrorUrl.DefaultPrimary,
            FontSize=12.5
        };
        var err=new TextBlock{
            FontSize=11.5,
            Foreground=new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255,240,104,104)),
            TextWrapping=TextWrapping.Wrap,
            Visibility=Visibility.Collapsed
        };
        var hint=new TextBlock{
            Text=L.T(
                "输入 HTTPS 镜像前缀（如 https://gh-proxy.org/）或包含 {url} 的模板；下载安装包会强制校验官方 SHA-256，失败自动回退直连。",
                "Enter an HTTPS mirror prefix (e.g. https://gh-proxy.org/) or a template with {url}. All downloads verify official SHA-256 and fall back to direct GitHub."),
            FontSize=11.5,
            Opacity=0.72,
            TextWrapping=TextWrapping.Wrap
        };
        var body=new StackPanel{Spacing=8,Children={box,err,hint}};
        var dialog=new ContentDialog{
            Title=L.T("自定义 GitHub 镜像","Custom GitHub Mirror"),
            Content=body,
            PrimaryButtonText=L.T("保存","Save"),
            CloseButtonText=L.T("取消","Cancel"),
            DefaultButton=ContentDialogButton.Primary,
            XamlRoot=XamlRoot,
            RequestedTheme=RequestedTheme
        };
        string? validated=null;
        dialog.PrimaryButtonClick+=(_,e)=>{
            string? norm=MirrorUrl.Normalize(box.Text);
            if(norm==null){
                e.Cancel=true;
                err.Text=L.T("请输入有效的 HTTPS 镜像地址（例如 https://gh-proxy.org/）。","Enter a valid HTTPS mirror URL (e.g. https://gh-proxy.org/).");
                err.Visibility=Visibility.Visible;
                return;
            }
            validated=norm;
        };
        if(await dialog.ShowAsync()!=ContentDialogResult.Primary || validated==null)return false;
        app.SetUpdates(app.Updates with{Mirror=MirrorMode.Custom,CustomMirror=validated});
        RefreshUpdate();
        return true;
    }
    void UpdateSettingsRows(){
        SettingsSection(Page,L.T("软件更新","Updates"));
        if(StoreEnv.IsStoreBuild){
            var storeBtn=new Button{
                Content=L.T("打开微软商店 ↗","Open Store ↗"),
                Height=26,Padding=new(9,0,9,0),CornerRadius=new(4),FontSize=12
            };
            storeBtn.Click+=(_,_)=>StoreEnv.OpenUrl(StoreEnv.StoreUpdatesUri);
            var storeRow=MakeInlineRow("\uE895",
                L.T("Microsoft Store 自动更新","Managed by Microsoft Store"),
                L.T("新版本将通过微软商店自动静默推送与校验","Updates are verified and delivered automatically via Microsoft Store"),
                storeBtn,compact:true);
            var standaloneRow=MakeInlineRow("\uE774",
                L.T("开源仓库与独立版","Open Source & Standalone"),
                L.T("GitHub 独立版含驱动一键部署、自动四声道与免弹窗自启","GitHub edition adds 1-click driver setup, auto 4ch & UAC-free autostart"),
                ProjectLink(L.T("GitHub ↗","GitHub ↗"),StoreEnv.GitHubReleasesUrl),compact:true);
            var privacyRow=MakeInlineRow("\uE72E",
                L.T("隐私政策","Privacy Policy"),
                L.T("零遥测、零云端上传，所有配置与音频流仅在本机处理","Zero telemetry or cloud uploads; all data stays on your PC"),
                ProjectLink(L.T("查看","View"),StoreEnv.PrivacyPolicyUrl),compact:true);
            Page.Children.Add(SettingsGroupCardCompact(storeRow,standaloneRow,privacyRow));
            return;
        }

        CheckUpdate=new Button{Content=L.T("检查更新","Check"),Height=26,Padding=new(9,0,9,0),CornerRadius=new(4),FontSize=12};
        CancelUpdateBtn=new Button{Content=L.T("取消","Cancel"),Height=26,Padding=new(9,0,9,0),CornerRadius=new(4),FontSize=12,Visibility=Visibility.Collapsed};
        InstallUpdate=new Button{Content=Settings.IsPortable?L.T("前往下载 ↗","Download ↗"):L.T("更新并重启","Install & Restart"),Height=26,Padding=new(9,0,9,0),CornerRadius=new(4),FontSize=12,Style=(Style)Application.Current.Resources["AccentButtonStyle"]};
        CheckUpdate.Click+=async (_,_)=>await app.RunUpdate(false);
        CancelUpdateBtn.Click+=(_,_)=>app.CancelUpdate();
        InstallUpdate.Click+=async (_,_)=>{
            if(Settings.IsPortable){await app.RunUpdate(true);return;}
            if(App.Testing || await app.ConfirmAsync(XamlRoot,RequestedTheme,L.T("更新并重启","Install & Restart"),L.T("安装时会短暂断开手柄并重启到托盘，确定现在更新？","Controller will briefly disconnect while updating and restarting to tray. Continue?")))
                await app.RunUpdate(true);
        };
        var row1Grid=MakeInlineRow("\uE895",L.T("检查更新","Check for updates"),app.DisplayUpdateStatus,
            new StackPanel{Orientation=Orientation.Horizontal,Spacing=6,Children={CheckUpdate,CancelUpdateBtn,InstallUpdate,ProjectLink(L.T("发布","Releases"),Release.Latest)}},compact:true);
        updateText=(TextBlock)((StackPanel)row1Grid.Children[1]).Children[1];

        var startupToggle=CreateBoundToggle(L.T("启动时自动检查","Check on startup"),app.Updates.Startup,v=>app.SetUpdates(app.Updates with{Startup=v}));
        var row2=MakeInlineRow("\uE777",L.T("启动时自动检查","Check on startup"),null,startupToggle,compact:true);

        AutoUpdate=CreateBoundToggle(L.T("空闲时自动安装","Auto-install when idle"),app.Automatic,v=>app.SetUpdates(app.Updates with{Automatic=v}));
        var row3=MakeInlineRow("\uE896",L.T("空闲时自动安装","Auto-install when idle"),L.T("收起面板且直连或暂停时","When hidden & Direct or paused"),AutoUpdate,compact:true);

        var channel=UpdateChannel=new PageComboBox{ItemsSource=new[]{L.T("正式版","Stable"),L.T("预览版","Preview")},SelectedIndex=app.Updates.Preview?1:0,Width=116};
        var row4=MakeInlineRow("\uE74C",L.T("更新渠道","Update channel"),null,channel,compact:true);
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

        var mirror=UpdateMirror=new PageComboBox{
            ItemsSource=new[]{L.T("默认镜像","Default"),L.T("直连 GitHub","Direct"),L.T("自定义","Custom")},
            SelectedIndex=(int)app.Updates.Mirror,
            Width=116
        };
        EditMirrorBtn=new Button{
            Content=L.T("地址…","URL…"),
            Height=28,
            Padding=new(8,0,8,0),
            CornerRadius=new(4),
            FontSize=12,
            Visibility=app.Updates.Mirror==MirrorMode.Custom?Visibility.Visible:Visibility.Collapsed
        };
        EditMirrorBtn.Click+=async (_,_)=>await Guard(async ()=>{ await EditCustomMirrorAsync(); });
        var row5=MakeInlineRow("\uE774",L.T("GitHub 镜像","GitHub mirror")," ",
            new StackPanel{Orientation=Orientation.Horizontal,Spacing=6,Children={EditMirrorBtn,mirror}},compact:true);
        mirrorSubText=(TextBlock)((StackPanel)row5.Children[1]).Children[1];
        bool restoringMirror=false;
        mirror.SelectionChanged+=async (_,_)=>{
            if(restoringMirror || mirror.SelectedIndex<0 || Tab!=6)return;
            var next=(MirrorMode)mirror.SelectedIndex;
            if(next==app.Updates.Mirror)return;
            if(next==MirrorMode.Custom && string.IsNullOrEmpty(app.Updates.CustomMirror)){
                try{
                    bool saved=await EditCustomMirrorAsync();
                    if(!saved){
                        restoringMirror=true;mirror.SelectedIndex=(int)app.Updates.Mirror;restoringMirror=false;
                    }
                }catch{
                    restoringMirror=true;mirror.SelectedIndex=(int)app.Updates.Mirror;restoringMirror=false;
                    if(updateText!=null)updateText.Text=L.T("无法保存，请使用已安装的版本。","Cannot save; requires installed version.");
                }
                return;
            }
            try{app.SetUpdates(app.Updates with{Mirror=next});RefreshUpdate();}
            catch{
                restoringMirror=true;mirror.SelectedIndex=(int)app.Updates.Mirror;restoringMirror=false;
                if(updateText!=null)updateText.Text=L.T("无法保存，请使用已安装的版本。","Cannot save; requires installed version.");
            }
        };

        if(Settings.IsPortable){
            AutoUpdate=null;
            Page.Children.Add(SettingsGroupCardCompact(row1Grid,row2,row4,row5));
        }else{
            Page.Children.Add(SettingsGroupCardCompact(row1Grid,row2,row3,row4,row5));
        }
        RefreshUpdate();
    }
}

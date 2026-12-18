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
internal sealed class UpdateRound(HttpClient client)
{
    internal int Requests {get;private set;}
    internal async Task<HttpResponseMessage> Get(Uri url,CancellationToken token){
        token.ThrowIfCancellationRequested();
        if(Requests>=3)throw new InvalidOperationException("request limit");
        Requests++;
        return await client.GetAsync(url,HttpCompletionOption.ResponseHeadersRead,token).ConfigureAwait(false);
    }
    internal async Task<HttpResponseMessage> Open(Uri url,CancellationToken token){
        while(true){
            var response=await Get(url,token).ConfigureAwait(false);
            if(response.StatusCode==HttpStatusCode.OK)return response;
            using(response){
                if((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) ||
                    response.Headers.Location is not {IsAbsoluteUri:true,Scheme:"https",IsDefaultPort:true,UserInfo:""} next ||
                    next.Host is not ("release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                    throw new HttpRequestException();
                url=next;
            }
        }
    }
}

internal sealed record Release(BuildId Version,Uri Url,long Size,string Hash)
{
    internal const string Latest=Dashboard.Repository+"/releases";
    internal const string Api="https://api.github.com/repos/"+Dashboard.Slug+"/releases";
    internal static readonly HttpClient Client=new(new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false}){
        Timeout=TimeSpan.FromSeconds(15),DefaultRequestHeaders={{"User-Agent","DualFusion/"+DebugReport.Version}}};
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
    internal async Task VerifyCopy(Stream source,Stream dest,CancellationToken token){
        using var sha=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer=new byte[81920];
        long received=0;
        while(true){
            int length=await source.ReadAsync(buffer,token).ConfigureAwait(false);
            if(length==0)break;
            if((received+=length)>Size)throw new InvalidDataException();
            sha.AppendData(buffer,0,length);
            await dest.WriteAsync(buffer.AsMemory(0,length),token).ConfigureAwait(false);
        }
        if(received!=Size || !Convert.ToHexString(sha.GetHashAndReset()).Equals(Hash,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
    }
    internal async Task<string> Download(UpdateRound round,CancellationToken token){
        using var response=await round.Open(Url,token).ConfigureAwait(false);
        using var source=await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        Directory.CreateDirectory(Cache);
        string file=Path.Combine(Cache,Guid.NewGuid().ToString("N")+".exe");
        try{
            using var output=new FileStream(file+".partial",FileMode.CreateNew,FileAccess.Write,FileShare.None,81920,true);
            await VerifyCopy(source,output,token).ConfigureAwait(false);
        }catch{File.Delete(file+".partial");throw;}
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
    internal string UpdateStatus {get;private set;}="";
    internal string DisplayUpdateStatus=>string.IsNullOrEmpty(UpdateStatus)?L.T("尚未检查","Not checked yet"):UpdateStatus;
    internal Release? Available {get;private set;}
    CancellationTokenSource? updateJob;
    UpdateRound? round;
    long checkDue=long.MaxValue,quietSince;
    const long Interval=12*60*60*1000L;
    bool pendingAuto,autoHandoff;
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
            Available=null;round=null;
            UpdateStatus=L.T("渠道已切换，点「检查更新」获取版本","Channel changed — click Check to refresh");
        }else if(Available!=null)UpdateStatus=L.F("发现 {0}","Found {0}",Available.Version);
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
    internal async Task RunUpdate(bool install,bool background=false){
        if(Testing || Updating || quitting || (background && install && !Automatic))return;
        Updating=true;pendingAuto=false;quietSince=0;
        using var job=updateJob=new CancellationTokenSource(install?TimeSpan.FromMinutes(5):TimeSpan.FromSeconds(15));
        checkDue=NextCheck(Environment.TickCount64,Updates,false);
        string? path=null;
        try{
            if(!install){
                UpdateStatus=L.T("正在检查…","Checking…");companion.RefreshUpdate();
                Available=null;
                round=new(Release.Client);
                var latest=await Release.Check(round,Updates.Preview,job.Token);
                job.Token.ThrowIfCancellationRequested();
                Available=latest;
                if(Available==null){UpdateStatus=L.T("已是最新版本","Up to date");return;}
                pendingAuto=background && Automatic;
                UpdateStatus=L.F("发现 {0}{1}","Found {0}{1}",Available.Version,pendingAuto?L.T("，等待空闲"," (waiting until idle)"):"");
                if(background)shell?.Notify(UpdateStatus+L.T("。打开「关于」查看。",". Open About to install."));
                return;
            }
            if(Available is not Release release || !Installed){UpdateStatus=L.T("请从发布页下载安装包","Download the installer from Releases");return;}
            UpdateStatus=L.T("正在下载并校验…","Downloading & verifying…");companion.RefreshUpdate();
            var download=round??throw new InvalidOperationException();
            path=await release.Download(download,job.Token);
            using var guard=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
            var digest=await SHA256.HashDataAsync(guard,job.Token);
            if(!Convert.ToHexString(digest).Equals(release.Hash,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException();
            job.Token.ThrowIfCancellationRequested();
            if(quitting)return;
            if(background && (!Automatic || !Idle())){
                Available=null;
                UpdateStatus=L.T("已恢复使用，暂停安装。下次检查时再试。","Controller active; auto-install deferred.");return;
            }
            if(!background && Busy){Available=null;UpdateStatus=L.T("请先关闭对话框，再重新检查","Close open dialogs and check again");return;}
            Available=null;autoHandoff=background;
            UpdateStatus=L.T("正在安装…","Installing…");companion.RefreshUpdate();
            using var setup=Process.Start(new ProcessStartInfo(path,"/S"){UseShellExecute=false,WorkingDirectory=Release.Cache})!;
            guard.Dispose();
            await setup.WaitForExitAsync();
            UpdateStatus=L.T("本次安装未完成，请查看安装日志","Install did not finish; check setup.log");
        }catch(Exception e){
            Available=null;round=null;
            checkDue=long.MaxValue;
            UpdateStatus=e switch{
                InvalidDataException=>L.T("更新包校验失败，未安装","Checksum verification failed"),
                OperationCanceledException=>L.T("更新请求已超时或取消，已停止。请手动重新检查。","Update timed out or canceled. Try checking again."),
                InvalidOperationException when e.Message=="request limit"=>L.T("已达到 3 次请求上限，已停止。","Request limit reached (3)."),
                _=>L.T("更新失败，请稍后重试或查看发布页","Update failed; retry later or visit Releases")};
            if(!quitting)Log.Write("更新："+e.GetType().Name);
            if(!quitting && (background || e is OperationCanceledException))shell?.Notify(UpdateStatus);
        }finally{
            if(path!=null)try{File.Delete(path);}catch(Exception){}
            updateJob=null;Updating=false;autoHandoff=false;
            if(!quitting)companion.RefreshUpdate();
        }
    }
}

public sealed partial class Dashboard
{
    internal Button? CheckUpdate,InstallUpdate;
    internal ToggleSwitch? AutoUpdate;
    internal PageComboBox? UpdateChannel;
    TextBlock? updateText;
    internal void RefreshUpdate(){
        if(CheckUpdate==null || updateText==null || InstallUpdate==null)return;
        CheckUpdate.IsEnabled=!app.Updating;
        InstallUpdate.Visibility=app.Available!=null?Visibility.Visible:Visibility.Collapsed;
        InstallUpdate.IsEnabled=!app.Updating;
        updateText.Text=app.DisplayUpdateStatus;
    }
    void UpdateSettingsRows(){
        SettingsSection(Page,L.T("软件更新","Updates"));

        CheckUpdate=new Button{Content=L.T("检查更新","Check"),Height=26,Padding=new(9,0,9,0),CornerRadius=new(4),FontSize=12};
        InstallUpdate=new Button{Content=L.T("更新并重启","Install & Restart"),Height=26,Padding=new(9,0,9,0),CornerRadius=new(4),FontSize=12,Style=(Style)Application.Current.Resources["AccentButtonStyle"]};
        CheckUpdate.Click+=async (_,_)=>await app.RunUpdate(false);
        InstallUpdate.Click+=async (_,_)=>{
            if(App.Testing || await app.ConfirmAsync(XamlRoot,RequestedTheme,L.T("更新并重启","Install & Restart"),L.T("安装时会短暂断开手柄并重启到托盘，确定现在更新？","Controller will briefly disconnect while updating and restarting to tray. Continue?")))
                await app.RunUpdate(true);
        };
        var row1Grid=MakeInlineRow("\uE895",L.T("检查更新","Check for updates"),app.DisplayUpdateStatus,
            new StackPanel{Orientation=Orientation.Horizontal,Spacing=6,Children={CheckUpdate,InstallUpdate,ProjectLink(L.T("发布","Releases"),Release.Latest)}});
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

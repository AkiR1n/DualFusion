using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Win32;
using Windows.Graphics;

namespace DualFusion;

internal enum OverlayPosition
{
    Center = 0,
    TopLeft = 1,
    TopCenter = 2,
    TopRight = 3,
    BottomLeft = 4,
    BottomCenter = 5,
    BottomRight = 6
}

internal static class OverlayPlacement
{
    internal static string[] Labels =>
    [
        L.T("屏幕中央", "Center"),
        L.T("左上", "Top Left"),
        L.T("顶部居中", "Top Center"),
        L.T("右上", "Top Right"),
        L.T("左下", "Bottom Left"),
        L.T("底部居中", "Bottom Center"),
        L.T("右下", "Bottom Right")
    ];

    internal static (int X, int Y) Compute(RectInt32 area, int width, int height, OverlayPosition position, int edgeMarginPx, int bottomLiftPx)
    {
        int minX = area.X + 8;
        int maxX = Math.Max(minX, area.X + area.Width - width - 8);
        int minY = area.Y + 8;
        int maxY = Math.Max(minY, area.Y + area.Height - height - 8);

        int centerX = area.X + (area.Width - width) / 2;
        int centerY = area.Y + (area.Height - height) / 2;
        int leftX = area.X + edgeMarginPx;
        int rightX = area.X + area.Width - width - edgeMarginPx;
        int topY = area.Y + edgeMarginPx;
        int bottomEdgeY = area.Y + area.Height - height - edgeMarginPx;
        int bottomLiftY = area.Y + area.Height - height - bottomLiftPx;

        var (rawX, rawY) = position switch
        {
            OverlayPosition.TopLeft => (leftX, topY),
            OverlayPosition.TopCenter => (centerX, topY),
            OverlayPosition.TopRight => (rightX, topY),
            OverlayPosition.BottomLeft => (leftX, bottomEdgeY),
            OverlayPosition.BottomCenter => (centerX, bottomLiftY),
            OverlayPosition.BottomRight => (rightX, bottomEdgeY),
            _ => (centerX, centerY)
        };
        return (Math.Clamp(rawX, minX, maxX), Math.Clamp(rawY, minY, maxY));
    }
}

internal readonly record struct Shortcut(uint Modifiers,uint Key)
{
    internal const int Count=5;
    internal static string[] Labels =>
    [
        L.T("暂停 / 恢复", "Pause / Resume"),
        L.T("打开主面板", "Open Panel"),
        L.T("软件设置", "Settings"),
        L.T("操作日志", "Input Log"),
        L.T("轮盘浮窗", "Radial Menu")
    ];
    internal static readonly uint[] Masks=[3,6,5,7,2,1,4];
    internal static readonly uint[] Keys=Enumerable.Range(112,12).Concat(Enumerable.Range(65,26))
        .Concat(Enumerable.Range(48,10)).Select(n=>(uint)n).ToArray();
    internal static string KeyName(uint key)=>key>=112?"F"+(key-111):((char)key).ToString();
    internal static string ModifierName(uint mask)=>string.Join(" + ",new[]{"Ctrl","Alt","Shift"}
        .Where((_,i)=>(mask & (i==0?2:i==1?1:4))!=0));
    internal bool Valid=>this==default || Masks.Contains(Modifiers) && Keys.Contains(Key)
        && !(Modifiers==4 && Key<112) && !(Modifiers==1 && Key==115);
    public override string ToString()=>this==default?L.T("未设置","None"):ModifierName(Modifiers)+" + "+KeyName(Key);
}

internal sealed record GeneralOptions
{
    internal const int CurrentOnboardingVersion = 2;
    public bool Silent {get;set;}
    public bool HudEnabled {get;set;}=true;
    public bool TrayScroll {get;set;}=true;
    public bool LaunchAnimation {get;set;}=true;
    public AppLanguage Language {get;set;}=AppLanguage.System;
    public RadialTrigger RadialTrigger {get;set;}=RadialTrigger.MuteHold;
    public OverlayPosition HudPosition {get;set;}=OverlayPosition.BottomCenter;
    public OverlayPosition RadialPosition {get;set;}=OverlayPosition.Center;
    public int BtIdleDisconnectMinutes {get;set;}
    public bool BtAntiSniff {get;set;}=true;
    public int OnboardingVersion {get;set;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? HeadphoneSafeCap {get;set;}
    [System.Text.Json.Serialization.JsonIgnore]
    public bool EffectiveHeadphoneSafeCap=>HeadphoneSafeCap ?? !StoreEnv.IsStoreBuild;
    public Shortcut[] Bindings {get;set;}=[new(3,123),default,default,default,default];
    internal static GeneralOptions Parse(string json){
        var prefs=JsonSerializer.Deserialize(json,AppJsonContext.Default.GeneralOptions)??throw new InvalidDataException();
        var bindings=prefs.Bindings;
        if(bindings is {Length:4})bindings=[..bindings,default];
        if(bindings is not {Length:Shortcut.Count} || bindings.Any(k=>!k.Valid) ||
            bindings.Where(k=>k!=default).GroupBy(k=>k).Any(group=>group.Count()>1))
            throw new InvalidDataException();
        if(!Enum.IsDefined(prefs.Language) || !Enum.IsDefined(prefs.RadialTrigger) || !Enum.IsDefined(prefs.HudPosition) || !Enum.IsDefined(prefs.RadialPosition) || !BtIdleTracker.IsValidMinutes(prefs.BtIdleDisconnectMinutes))
            throw new InvalidDataException();
        return prefs with{Bindings=bindings};
    }
}

public partial class App
{
    internal GeneralOptions General {get;private set;}=new();
    internal bool StartAtLogin {get;private set;}
    internal bool LoginAvailable=>StoreEnv.IsPackaged || (!StoreEnv.IsStoreBuild && CoreRuntime.CanConfigureStartup) || Testing;
    const string RunKey=@"Software\Microsoft\Windows\CurrentVersion\Run";
    const string LoginName="DualFusion";
    internal static string LoginCommand(string path)=>"\""+path+"\" --login";
    static string GeneralFile=>Path.Combine(Settings.Folder,"general.json");
    internal static bool StartInTray(string mode,bool silent,bool forced)=>
        forced || (mode is "" or "--login" && silent);

    void LoadGeneral(){
        General=CoreRuntime.LoadGeneralOptions();
        LoadLoginState();
    }
    void LoadLoginState(){
        if(StoreEnv.IsPackaged){
            _ = RefreshPackagedLoginAsync();
            return;
        }
        if(StoreEnv.IsStoreBuild || !CoreRuntime.CanConfigureStartup)return;
        try{
            using var run=Registry.CurrentUser.OpenSubKey(RunKey);
            bool hasRun=string.Equals(run?.GetValue(LoginName) as string,LoginCommand(Environment.ProcessPath!),StringComparison.OrdinalIgnoreCase);
            StartAtLogin=hasRun || (CoreRuntime.IsInstalled && ElevatedStartupTask.CachedExists);
            if(CoreRuntime.IsInstalled){
                int epoch=System.Threading.Volatile.Read(ref loginMutationEpoch);
                var dq=Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
                _ = Task.Run(()=>{
                    bool hasTask=ElevatedStartupTask.Exists();
                    if(hasTask){
                        TryEnqueueUi(dq ?? quickWindow?.DispatcherQueue,()=>{
                            if(!StartAtLogin && System.Threading.Volatile.Read(ref loginMutationEpoch)==epoch){
                                StartAtLogin=true;
                                companion?.SyncLoginToggle();
                            }
                        },"SyncLoginTask");
                    }
                });
            }
        }catch(Exception ex){Log.Write("登录启动："+ex.GetType().Name);}
    }
    async Task RefreshPackagedLoginAsync(){
        try{
            bool enabled=await StoreEnv.IsStartupTaskEnabledAsync().ConfigureAwait(false);
            StartAtLogin=enabled;
            var dq=quickWindow?.DispatcherQueue;
            if(dq!=null)dq.TryEnqueue(()=>companion?.SyncLoginToggle());
        }catch(Exception ex){Log.Write("登录启动："+ex.GetType().Name);}
    }
    int loginMutationEpoch;
    internal void SetLogin(bool enable){
        System.Threading.Interlocked.Increment(ref loginMutationEpoch);
        if(!Testing){
            if(StoreEnv.IsPackaged || StoreEnv.IsStoreBuild)throw new InvalidOperationException("Use SetLoginAsync for packaged apps.");
            if(!CoreRuntime.CanConfigureStartup)throw new InvalidOperationException(L.T("请先安装 DualFusion 或使用便携版。","Please install DualFusion or use the Portable edition."));
            ElevatedStartupTask.SyncStartup(enable,AlwaysAdmin==true,Environment.ProcessPath!);
        }
        StartAtLogin=enable;
    }
    internal void SyncLoginStorageForPermission(bool alwaysAdmin){
        System.Threading.Interlocked.Increment(ref loginMutationEpoch);
        if(Testing || StoreEnv.IsPackaged || StoreEnv.IsStoreBuild || !CoreRuntime.IsInstalled)return;
        ElevatedStartupTask.SyncPermissionChange(alwaysAdmin,StartAtLogin,Environment.ProcessPath!);
    }
    internal async Task SetLoginAsync(bool enable){
        System.Threading.Interlocked.Increment(ref loginMutationEpoch);
        if(Testing || !StoreEnv.IsPackaged){
            SetLogin(enable);
            return;
        }
        StartAtLogin=await StoreEnv.SetStartupTaskAsync(enable);
    }
    internal void SaveGeneral(GeneralOptions next){
        bool langChanged = next.Language != General.Language;
        if(!Testing){
            Directory.CreateDirectory(Settings.Folder);
            File.WriteAllText(GeneralFile+".tmp",JsonSerializer.Serialize(next,AppJsonContext.Default.GeneralOptions));
            File.Move(GeneralFile+".tmp",GeneralFile,true);
        }
        General=next;
        L.Set(next.Language);
        if(engine!=null){
            engine.RadialMode=next.RadialTrigger;
            engine.BtIdleDisconnectMinutes=next.BtIdleDisconnectMinutes;
            engine.BtAntiSniffEnabled=next.BtAntiSniff;
        }
        shell?.SetTrayScrollEnabled(next.TrayScroll);
        hud?.SetPosition(next.HudPosition);
        radial?.SetPosition(next.RadialPosition);
        if(langChanged)ApplyLanguage();
    }
    internal bool Bound(int slot)=>shell?.Bound(slot)==true;
    void RegisterShortcuts(){
        for(int i=0;i<Shortcut.Count;i++)
            if(General.Bindings[i]!=default && !shell!.Assign(i,General.Bindings[i],()=>{}))
                Log.Write("快捷键不可用："+Shortcut.Labels[i]);
        RefreshShortcutHint();
    }
    void RefreshShortcutHint(){
        // Shortcut status is shown live inside Software Settings -> General.
    }
    internal string ChangeShortcut(int slot,Shortcut key){
        if(!key.Valid)return L.T("请选择其他组合，避免影响正常输入或关闭窗口。","Choose another key combination to avoid typing or window conflicts.");
        var bindings=(Shortcut[])General.Bindings.Clone();
        if(key==bindings[slot] && (key==default || Bound(slot)))return "";
        int duplicate=Array.IndexOf(bindings,key);
        if(key!=default && duplicate>=0 && duplicate!=slot)return L.F("该组合已用于「{0}」。","Already used by “{0}”.",Shortcut.Labels[duplicate]);
        bindings[slot]=key;
        try{
            if(!shell!.Assign(slot,key,()=>SaveGeneral(General with {Bindings=bindings})))
                return L.T("该快捷键已被占用或由系统保留，请换一组。","This hotkey is already in use or reserved by Windows.");
        }catch(Exception){return L.T("保存失败，原快捷键未更改。","Save failed; previous hotkey unchanged.");}
        RefreshShortcutHint();
        return "";
    }
}

public sealed partial class Dashboard
{
    internal ToggleSwitch? LoginToggle,SilentToggle,AdminToggle,HudToggle,TrayScrollToggle,BtAntiSniffToggle;
    bool syncingLoginToggle;
    internal void SyncLoginToggle(){
        if(LoginToggle==null || LoginToggle.IsOn==app.StartAtLogin)return;
        syncingLoginToggle=true;
        LoginToggle.IsOn=app.StartAtLogin;
        syncingLoginToggle=false;
    }
    internal PageComboBox? LanguageChoice,BtIdleChoice;
    internal Button[] BindingButtons=new Button[Shortcut.Count];
    ToggleSwitch GeneralSwitch(string label,bool enabled,Action<bool> apply,Panel? host=null,int labelWidth=200){
        var toggle=new ToggleSwitch{IsOn=enabled,OnContent="",OffContent="",MinWidth=0,Width=40,HorizontalAlignment=HorizontalAlignment.Right};
        Describe(toggle,label);
        SwitchRow(host??Page,label,toggle);
        bool rollback=false;
        toggle.Toggled+=async (_,_)=>{
            if(rollback)return;
            try{apply(toggle.IsOn);}
            catch(Exception ex){
                rollback=true;toggle.IsOn=!toggle.IsOn;rollback=false;
                await app.ShowMessageAsync(XamlRoot,RequestedTheme,L.T("无法保存设置","Cannot Save Setting"),ex.Message);
            }
        };
        return toggle;
    }
    void GeneralPage(){
        Page.Spacing=4;
        SettingsSection(Page,L.T("启动与浮层","Startup & Overlays"));
        if(StoreEnv.IsPackaged && !App.Testing){
            var loginSw=new ToggleSwitch{IsOn=app.StartAtLogin,OnContent="",OffContent="",MinWidth=0,Width=40,HorizontalAlignment=HorizontalAlignment.Right};
            Describe(loginSw,L.T("开机自启动","Run at login"));
            bool rollbackLogin=false;
            loginSw.Toggled+=async (_,_)=>{
                if(rollbackLogin || syncingLoginToggle)return;
                loginSw.IsEnabled=false;
                try{await app.SetLoginAsync(loginSw.IsOn);}
                catch(Exception ex){
                    rollbackLogin=true;loginSw.IsOn=!loginSw.IsOn;rollbackLogin=false;
                    await app.ShowMessageAsync(XamlRoot,RequestedTheme,L.T("无法保存设置","Cannot Save Setting"),ex.Message);
                }finally{loginSw.IsEnabled=app.LoginAvailable;}
            };
            LoginToggle=loginSw;
        }else{
            LoginToggle=CreateBoundToggle(L.T("开机自启动","Run at login"),app.StartAtLogin,app.SetLogin);
        }
        LoginToggle.IsEnabled=app.LoginAvailable;
        SilentToggle=CreateBoundToggle(L.T("启动静默至托盘","Start in tray"),app.General.Silent,v=>app.SaveGeneral(app.General with {Silent=v}));
        TrayScrollToggle=CreateBoundToggle(L.T("托盘滚轮切模式","Tray scroll"),app.General.TrayScroll,v=>app.SaveGeneral(app.General with {TrayScroll=v}));
        HudToggle=CreateBoundToggle(L.T("状态切换提示","Status HUD"),app.General.HudEnabled,v=>app.SaveGeneral(app.General with {HudEnabled=v}));

        var toggleGrid=new Grid{ColumnSpacing=18,RowSpacing=1};
        toggleGrid.ColumnDefinitions.Add(new());
        toggleGrid.ColumnDefinitions.Add(new());
        toggleGrid.RowDefinitions.Add(new(){Height=GridLength.Auto});
        toggleGrid.RowDefinitions.Add(new(){Height=GridLength.Auto});
        void AddToggleCell(int r,int c,string label,ToggleSwitch sw){
            var cell=MakeInlineRow(null,label,null,sw,compact:true);
            Grid.SetRow(cell,r);Grid.SetColumn(cell,c);
            toggleGrid.Children.Add(cell);
        }
        AddToggleCell(0,0,L.T("开机自启动","Run at login"),LoginToggle);
        AddToggleCell(0,1,L.T("静默收至托盘","Start in tray"),SilentToggle);
        AddToggleCell(1,0,L.T("托盘滚轮切模式","Tray scroll"),TrayScrollToggle);
        AddToggleCell(1,1,L.T("状态切换提示","Status HUD"),HudToggle);
        Page.Children.Add(SettingsCard(toggleGrid,new Thickness(12,3,12,3)));

        var prefSec=SettingsSection(Page,StoreEnv.IsPackaged || StoreEnv.IsStoreBuild
            ? L.T("偏好设置","Preferences")
            : L.T("偏好与权限","Preferences & Access"));
        prefSec.Margin=new Thickness(2,1,0,0);
        LanguageChoice=new PageComboBox{
            ItemsSource=L.LanguageLabels,
            SelectedIndex=(int)app.General.Language,
            MinWidth=156,
            HorizontalAlignment=HorizontalAlignment.Right
        };
        Describe(LanguageChoice,L.T("界面语言","Display language"));
        LanguageChoice.SelectionChanged+=(_,_)=>{
            if(LanguageChoice.SelectedIndex<0 || syncing)return;
            var next=(AppLanguage)LanguageChoice.SelectedIndex;
            if(next==app.General.Language)return;
            app.SaveGeneral(app.General with{Language=next});
        };
        var langRow=MakeInlineRow("\uE774",L.T("界面语言","Language"),null,LanguageChoice,compact:true);

        var radialChoice=new PageComboBox{
            ItemsSource=RadialTriggers.Labels,
            SelectedIndex=(int)app.General.RadialTrigger,
            MinWidth=164,
            HorizontalAlignment=HorizontalAlignment.Right
        };
        Describe(radialChoice,L.T("呼出轮盘组合键","Radial overlay trigger"));
        var radialSaveBtn=new Button{
            Content=L.T("保存","Save"),
            Height=28,
            Padding=new(9,0,9,0),
            CornerRadius=new(4),
            FontSize=12,
            Style=(Style)Application.Current.Resources["AccentButtonStyle"],
            Visibility=Visibility.Collapsed
        };
        var radialTrailing=new StackPanel{
            Orientation=Orientation.Horizontal,
            Spacing=6,
            Children={radialChoice,radialSaveBtn}
        };
        radialChoice.SelectionChanged+=(_,_)=>{
            if(radialChoice.SelectedIndex<0 || syncing)return;
            bool dirty=(RadialTrigger)radialChoice.SelectedIndex!=app.General.RadialTrigger;
            radialSaveBtn.Visibility=dirty?Visibility.Visible:Visibility.Collapsed;
        };
        radialSaveBtn.Click+=(_,_)=>{
            if(radialChoice.SelectedIndex<0)return;
            app.SaveGeneral(app.General with{RadialTrigger=(RadialTrigger)radialChoice.SelectedIndex});
            radialSaveBtn.Visibility=Visibility.Collapsed;
        };
        var radialIcon=KeyVisual.RadialWheelIcon(RowIconFontSize);
        radialIcon.Opacity=0.82;
        var radialRow=MakeInlineRowIcon(radialIcon,L.T("呼出轮盘","Radial trigger"),null,radialTrailing,compact:true);

        BtIdleChoice=new PageComboBox{
            ItemsSource=BtIdleTracker.Labels,
            SelectedIndex=BtIdleTracker.IndexOfMinutes(app.General.BtIdleDisconnectMinutes),
            MinWidth=88,
            HorizontalAlignment=HorizontalAlignment.Right
        };
        Describe(BtIdleChoice,L.T("蓝牙空闲自动关机（仅蓝牙模式生效，忽略轻微摇杆漂移与陀螺仪噪点）","Bluetooth idle auto-off (Bluetooth only; ignores minor stick drift and gyro noise)"));
        BtIdleChoice.SelectionChanged+=(_,_)=>{
            if(BtIdleChoice.SelectedIndex<0 || syncing)return;
            int mins=BtIdleTracker.MinutesAtIndex(BtIdleChoice.SelectedIndex);
            if(mins==app.General.BtIdleDisconnectMinutes)return;
            app.SaveGeneral(app.General with{BtIdleDisconnectMinutes=mins});
        };
        BtAntiSniffToggle=CreateBoundToggle(L.T("蓝牙防 Sniff 保活","BT anti-sniff keepalive"),app.General.BtAntiSniff,v=>app.SaveGeneral(app.General with{BtAntiSniff=v}));

        var btRow=new Grid{ColumnSpacing=14,MinHeight=32};
        btRow.ColumnDefinitions.Add(new(){Width=new GridLength(1.25,GridUnitType.Star)});
        btRow.ColumnDefinitions.Add(new(){Width=new GridLength(1.0,GridUnitType.Star)});
        var btIdleCell=MakeInlineRow("\uE702",L.T("蓝牙自动关机","BT auto-off"),null,BtIdleChoice,compact:true);
        ToolTipService.SetToolTip(btIdleCell,L.T("蓝牙连接下连续无操作达设定时长后，自动断开蓝牙令手柄熄灯关机（仅蓝牙模式生效）","Disconnects Bluetooth to power off the controller after inactivity (Bluetooth only)"));
        var btSniffCell=MakeInlineRow(null,L.T("蓝牙防 Sniff","BT anti-sniff"),null,BtAntiSniffToggle,compact:true);
        ToolTipService.SetToolTip(btSniffCell,L.T("蓝牙操作期间发送轻量 0x31 保活以减少 30–33Hz Sniff 省电降频；静置 5 秒自动停发不耗电","Sends lightweight 0x31 keepalives during active BT use to mitigate 30–33 Hz Sniff throttling; stops after 5 s idle"));
        Grid.SetColumn(btIdleCell,0);
        Grid.SetColumn(btSniffCell,1);
        btRow.Children.Add(btIdleCell);
        btRow.Children.Add(btSniffCell);

        if(StoreEnv.IsPackaged || StoreEnv.IsStoreBuild)
            Page.Children.Add(SettingsGroupCardStyled(1,new Thickness(12,3,12,3),langRow,radialRow,btRow));
        else
            Page.Children.Add(SettingsGroupCardStyled(1,new Thickness(12,3,12,3),langRow,radialRow,btRow,BuildPermissionInlineRow()));

        var shortcutSec=SettingsSection(Page,L.T("全局快捷键","Global Hotkeys"));
        shortcutSec.Margin=new Thickness(2,1,0,0);
        var shortcutGrid=new Grid{ColumnSpacing=12,RowSpacing=2};
        shortcutGrid.ColumnDefinitions.Add(new());
        shortcutGrid.ColumnDefinitions.Add(new());
        for(int r=0;r<3;r++)shortcutGrid.RowDefinitions.Add(new(){Height=GridLength.Auto});
        var shortcutLabels=Shortcut.Labels;
        for(int i=0;i<Shortcut.Count;i++){
            int slot=i;
            var button=BindingButtons[i]=new Button{
                Height=32,
                MinWidth=92,
                Padding=new(7,0,7,0),
                CornerRadius=new(4),
                FontSize=11.5,
                HorizontalAlignment=HorizontalAlignment.Right,
                VerticalContentAlignment=VerticalAlignment.Center
            };
            void Refresh(){
                var key=app.General.Bindings[slot];
                string name=key.ToString()+(key!=default && !app.Bound(slot)?L.T("（占用）"," (In use)"):"");
                button.Content=name;
                Describe(button,shortcutLabels[slot]+" · "+name);
            }
            Refresh();
            button.Click+=async (_,_)=>await Guard(async ()=>{
                await EditShortcut(slot);
                Refresh();
            });
            var cell=new Grid{ColumnSpacing=6};
            cell.ColumnDefinitions.Add(new());
            cell.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
            cell.Children.Add(new TextBlock{
                Text=shortcutLabels[i],
                FontSize=12,
                VerticalAlignment=VerticalAlignment.Center,
                TextTrimming=TextTrimming.CharacterEllipsis
            });
            Grid.SetColumn(button,1);
            cell.Children.Add(button);
            Grid.SetRow(cell,i/2);
            Grid.SetColumn(cell,i%2);
            if(i==Shortcut.Count-1 && Shortcut.Count%2==1)Grid.SetColumnSpan(cell,2);
            shortcutGrid.Children.Add(cell);
        }
        Page.Children.Add(SettingsCard(shortcutGrid,new Thickness(12,3,12,3)));
    }
    internal ContentDialog ShortcutDialog(int slot)=>
        HotkeyBox.CreateShortcutDialog(XamlRoot,RequestedTheme,Shortcut.Labels[slot],app.General.Bindings[slot],key=>app.ChangeShortcut(slot,key));
    async System.Threading.Tasks.Task EditShortcut(int slot){
        await ShortcutDialog(slot).ShowAsync();
    }
}

using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;

namespace DualFusion;

public sealed partial class Dashboard
{
    internal DebugReport Snapshot(bool bundle,bool operations){
        var profile=app.active??app.Config.Profiles[0];
        var history=operations && bundle?app.Events.Snapshot():default;
        return new(app.engine?.Current??new Status(),profile.Copy() with{Exe=""},
            app.Config.Profiles.IndexOf(profile),app.index,app.Paused,app.Manage,app.Config.Auto,
            app.Config.KeepRunning,app.AlwaysAdmin,app.engine?.GameBarFocused==true,app.Triggers,
            ActualTheme.ToString(),XamlRoot?.RasterizationScale??1,
            bundle?DebugReport.SettingsSnapshot(app):null,history.Rows,history.Dropped,
            app.engine?.GetBtDebugSnapshot()??default,app.engine?.IsUsbAudioBridgeActive==true,
            app.General.BtAntiSniff,app.engine?.BtKeepAliveSent??0,app.engine?.BtEnhancedRetries??0,app.ForegroundTrackedCount);
    }
    internal Task<string> ExportDebug(string folder,bool operations=true,bool original=false){
        var snapshot=Snapshot(true,operations);
        return Task.Run(()=>snapshot.Export(folder,App.Testing?null:Settings.Folder,original));
    }
    internal FolderPicker DebugFolder()=>new(window.AppWindow.Id);
    internal Button? DebugExport;
    internal const string Slug="AkiR1n/DualFusion";
    internal const string Repository="https://github.com/"+Slug;
    internal const string NewIssue=Repository+"/issues/new";
    static HyperlinkButton ProjectLink(string caption,string address){
        var link=new HyperlinkButton{NavigateUri=new Uri(address),Padding=new(5,0,5,0),MinHeight=28,
            VerticalContentAlignment=VerticalAlignment.Center,CornerRadius=new(4),FontSize=11.5,
            Content=new StackPanel{Orientation=Orientation.Horizontal,Spacing=3,Children={
                new TextBlock{Text=caption,VerticalAlignment=VerticalAlignment.Center},
                new FontIcon{Glyph="\uE8A7",FontFamily=GlassBackdrop.IconFont,FontSize=9.5,VerticalAlignment=VerticalAlignment.Center}}}};
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(link,caption);
        ToolTipService.SetToolTip(link,address);
        return link;
    }
    StackPanel SupportGroup(string title,string glyph,FrameworkElement? trailing=null){
        var group=new StackPanel{Spacing=7};
        var titleLeft=new StackPanel{Orientation=Orientation.Horizontal,Spacing=9,Children={
            new FontIcon{Glyph=glyph,FontFamily=GlassBackdrop.IconFont,FontSize=16,VerticalAlignment=VerticalAlignment.Center},
            new TextBlock{Text=title,FontSize=16,FontWeight=FontWeights.SemiBold,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,-1,0,1)}}};
        if(trailing==null){
            group.Children.Add(titleLeft);
        }else{
            var head=new Grid{ColumnSpacing=8};
            head.ColumnDefinitions.Add(new());
            head.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
            head.Children.Add(titleLeft);
            Grid.SetColumn(trailing,1);
            head.Children.Add(trailing);
            group.Children.Add(head);
        }
        Page.Children.Add(new Border{Style=(Style)Resources["Card"],Child=group});
        return group;
    }

    // ---- Tab 4: 调试 (Single-Row Compact Toolbar + Accent Export SplitButton + Live 操作日志 + Tabular Status Bar) ----
    void BuildDebugPage(){
        string? lastExportedZip=null;
        var exportResultText=new TextBlock{
            FontSize=11.5,
            Opacity=.86,
            VerticalAlignment=VerticalAlignment.Center,
            TextTrimming=TextTrimming.CharacterEllipsis
        };
        var revealBtn=new Button{
            Content=L.T("定位文件","Show File"),
            Height=24,
            Padding=new(8,0,8,0),
            CornerRadius=new(4),
            FontSize=11.5
        };
        revealBtn.Click+=(_,_)=>{
            if(!string.IsNullOrEmpty(lastExportedZip) && File.Exists(lastExportedZip))
                try{Process.Start(new ProcessStartInfo("explorer.exe",$"/select,\"{lastExportedZip}\""){UseShellExecute=true});}catch{}
        };
        var issueBtn=new Button{
            Content=L.T("去 GitHub 反馈 ↗","Report Issue ↗"),
            Height=24,
            Padding=new(8,0,8,0),
            CornerRadius=new(4),
            FontSize=11.5,
            Style=(Style)Application.Current.Resources["AccentButtonStyle"]
        };
        issueBtn.Click+=(_,_)=>{
            try{Process.Start(new ProcessStartInfo(NewIssue){UseShellExecute=true});}catch{}
        };
        var exportResultGrid=new Grid{ColumnSpacing=6};
        exportResultGrid.ColumnDefinitions.Add(new());
        exportResultGrid.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        exportResultGrid.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        exportResultGrid.Children.Add(exportResultText);
        Grid.SetColumn(revealBtn,1);exportResultGrid.Children.Add(revealBtn);
        Grid.SetColumn(issueBtn,2);exportResultGrid.Children.Add(issueBtn);
        var exportResultCard=SettingsCard(exportResultGrid,new Thickness(10,5,10,5));
        exportResultCard.Visibility=Visibility.Collapsed;

        void ShowNoticeStrip(string text,bool showReveal){
            exportResultText.Text=text;
            revealBtn.Visibility=showReveal?Visibility.Visible:Visibility.Collapsed;
            exportResultCard.Visibility=Visibility.Visible;
        }

        var exportBtn=DebugExport=new Button{
            Height=28,
            Padding=new(10,0,9,0),
            CornerRadius=new(4,0,0,4),
            FontSize=12,
            Style=(Style)Application.Current.Resources["AccentButtonStyle"],
            Content=new StackPanel{Orientation=Orientation.Horizontal,Spacing=5,Children={
                new FontIcon{Glyph="\uEDE1",FontFamily=GlassBackdrop.IconFont,FontSize=12,VerticalAlignment=VerticalAlignment.Center},
                new TextBlock{Text=L.T("导出调试包","Export ZIP"),VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,-1,0,1)}}}
        };
        ToolTipService.SetToolTip(exportBtn,L.T("导出脱敏调试包 (ZIP) 并自动复制环境摘要；点击右侧箭头可仅复制摘要或打开日志目录","Export redacted debug bundle (ZIP) and copy summary; use dropdown to copy summary or open logs"));
        exportBtn.Click+=async (_,_)=>await Guard(async ()=>{
            var events=new CheckBox{Content=L.T("附带手柄按键记录","Include controller input log"),IsChecked=true};
            var original=new CheckBox{Content=L.T("保留日志原文（含路径与设备标识）","Keep unredacted raw logs (paths & device IDs)")};
            var note=new TextBlock{TextWrapping=TextWrapping.Wrap,FontSize=12,Opacity=.76};
            void Privacy()=>note.Text=original.IsChecked==true
                ?L.T("原文含用户名与路径，请勿直接发到公开页面。","Raw logs include username and paths; do not post publicly.")
                :L.T("默认遮盖常见路径与设备标识，仅保存到本机。","Common paths and device IDs are redacted locally before saving.");
            Privacy();original.Click+=(_,_)=>Privacy();
            var content=new StackPanel{Spacing=8,Children={events,original,note}};
            var dlg=new ContentDialog{
                Title=L.T("导出调试包 (ZIP)","Export Debug Bundle (ZIP)"),
                XamlRoot=XamlRoot,
                RequestedTheme=RequestedTheme,
                Content=content,
                PrimaryButtonText=L.T("选择目录并导出","Choose Folder & Export"),
                CloseButtonText=L.T("取消","Cancel"),
                DefaultButton=ContentDialogButton.Primary
            };
            if(await dlg.ShowAsync()!=ContentDialogResult.Primary)return;
            var folder=await DebugFolder().PickSingleFolderAsync();
            if(string.IsNullOrEmpty(folder?.Path))return;
            ShowNoticeStrip(L.T("正在打包调试信息…","Packaging debug bundle…"),showReveal:false);
            try{
                string savedPath=await ExportDebug(folder.Path,events.IsChecked==true,original.IsChecked==true);
                lastExportedZip=savedPath;
                bool copied=false;
                try{
                    var report=Snapshot(false,false);
                    var summary=await Task.Run(()=>report.Summary(Components.Read()));
                    var pkg=new DataPackage();pkg.SetText(summary);
                    Clipboard.SetContent(pkg);Clipboard.Flush();
                    copied=true;
                }catch{}
                ShowNoticeStrip(copied
                    ?L.F("已导出 {0}（摘要已复制）","Exported {0} (summary copied)",Path.GetFileName(savedPath))
                    :L.F("已导出 {0}","Exported {0}",Path.GetFileName(savedPath)),showReveal:true);
            }catch(Exception ex){ShowNoticeStrip(L.T("导出失败：","Export failed: ")+ex.Message,showReveal:false);}
        });

        var copyItem=new MenuFlyoutItem{
            Text=L.T("复制环境摘要","Copy Environment Summary"),
            Icon=new FontIcon{Glyph="\uE8C8",FontFamily=GlassBackdrop.IconFont}
        };
        copyItem.Click+=async (_,_)=>await Guard(async ()=>{
            ShowNoticeStrip(L.T("正在生成脱敏环境摘要…","Generating summary…"),showReveal:false);
            try{
                var report=Snapshot(false,false);
                var summary=await Task.Run(()=>report.Summary(Components.Read()));
                var data=new DataPackage();
                data.SetText(summary);
                Clipboard.SetContent(data);
                Clipboard.Flush();
                ShowNoticeStrip(L.T("已复制脱敏环境摘要，可直接粘贴到反馈中","Redacted environment summary copied to clipboard"),showReveal:false);
            }catch{ShowNoticeStrip(L.T("复制环境摘要失败","Failed to copy summary"),showReveal:false);}
        });

        var folderItem=new MenuFlyoutItem{
            Text=L.T("打开日志目录","Open Logs Folder"),
            Icon=new FontIcon{Glyph="\uE8B7",FontFamily=GlassBackdrop.IconFont}
        };
        folderItem.Click+=(_,_)=>{
            Directory.CreateDirectory(Settings.Folder);
            Process.Start(new ProcessStartInfo(Settings.Folder){UseShellExecute=true});
        };

        var issueItem=new MenuFlyoutItem{
            Text=L.T("去 GitHub 反馈 ↗","Report Issue on GitHub ↗"),
            Icon=new FontIcon{Glyph="\uE8A7",FontFamily=GlassBackdrop.IconFont}
        };
        issueItem.Click+=(_,_)=>{
            try{Process.Start(new ProcessStartInfo(NewIssue){UseShellExecute=true});}catch{}
        };

        var exportMenu=new MenuFlyout{Placement=FlyoutPlacementMode.BottomEdgeAlignedRight};
        exportMenu.Items.Add(copyItem);
        exportMenu.Items.Add(folderItem);
        exportMenu.Items.Add(new MenuFlyoutSeparator());
        exportMenu.Items.Add(issueItem);

        var exportDropBtn=new Button{
            Width=26,
            Height=28,
            Padding=new(0),
            CornerRadius=new(0,4,4,0),
            Style=(Style)Application.Current.Resources["AccentButtonStyle"],
            Content=new FontIcon{Glyph="\uE70D",FontFamily=GlassBackdrop.IconFont,FontSize=9.5,VerticalAlignment=VerticalAlignment.Center},
            Flyout=exportMenu
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(exportDropBtn,L.T("更多诊断与反馈操作","More diagnostics & feedback actions"));
        ToolTipService.SetToolTip(exportDropBtn,L.T("复制环境摘要 / 打开日志目录 / 去 GitHub 反馈","Copy summary / Open logs / Report issue"));

        var splitExport=new StackPanel{
            Orientation=Orientation.Horizontal,
            Spacing=1,
            Children={exportBtn,exportDropBtn}
        };

        var telemetryBtn=new Button{
            Height=28,
            Padding=new(9,0,9,0),
            CornerRadius=new(4),
            FontSize=12,
            Content=new StackPanel{Orientation=Orientation.Horizontal,Spacing=5,Children={
                new FontIcon{Glyph="\uE9D9",FontFamily=GlassBackdrop.IconFont,FontSize=12,VerticalAlignment=VerticalAlignment.Center},
                new TextBlock{Text=L.T("硬件测试","HW Test"),VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,-1,0,1)}}}
        };
        ToolTipService.SetToolTip(telemetryBtn,L.T("打开摇杆、扳机、回报率与按键硬件测试面板","Open sticks, triggers, polling & button test panel"));
        telemetryBtn.Click+=(_,_)=>app.OpenCompanion(CompanionRoute.Telemetry,toggleIfSame:false,returnTo:CompanionRoute.SettingsDebug);

        var btDbgBtn=new Button{
            Height=28,
            Padding=new(9,0,9,0),
            CornerRadius=new(4),
            FontSize=12,
            Content=new StackPanel{Orientation=Orientation.Horizontal,Spacing=5,Children={
                new FontIcon{Glyph="\uE702",FontFamily=GlassBackdrop.IconFont,FontSize=12,VerticalAlignment=VerticalAlignment.Center},
                new TextBlock{Text=L.T("蓝牙调试","BT Debug"),VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,-1,0,1)}}}
        };
        ToolTipService.SetToolTip(btDbgBtn,L.T("打开蓝牙触觉与音频实时调试面板","Open Bluetooth haptics & audio debug panel"));
        btDbgBtn.Click+=(_,_)=>app.OpenCompanion(CompanionRoute.BtDebug,toggleIfSame:false,returnTo:CompanionRoute.SettingsDebug);

        var toolbarGrid=new Grid{ColumnSpacing=8};
        toolbarGrid.ColumnDefinitions.Add(new());
        toolbarGrid.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        toolbarGrid.Children.Add(new StackPanel{
            Orientation=Orientation.Horizontal,
            Spacing=6,
            Children={telemetryBtn,btDbgBtn}
        });
        Grid.SetColumn(splitExport,1);
        toolbarGrid.Children.Add(splitExport);
        var toolbarCard=SettingsCard(toolbarGrid,new Thickness(10,6,10,6));

        embeddedLog=new InputPreview(app.Events){
            RequestedTheme=RequestedTheme,
            IsTabStop=true
        };
        var family=app.Look.Font==""?FontFamily.XamlAutoFontFamily:new FontFamily(app.Look.Font);
        var brush=ThemeSurface.Panel(app.Look,ActualTheme==ElementTheme.Dark,app.BackgroundPhoto!=null);
        embeddedLog.ApplyLook(app.Look,ActualTheme==ElementTheme.Dark,app.BackgroundPhoto,family,brush);

        var cur=app.engine?.Current??new Status();
        string initWarn=app.CurrentWarningText;
        var (diagLeft,diagRight,diagHasWarn)=FormatDebugDiagParts(cur,initWarn);
        diag=new TextBlock{
            FontSize=11.5,
            FontWeight=FontWeights.SemiBold,
            Opacity=.86,
            TextTrimming=TextTrimming.CharacterEllipsis,
            Text=diagLeft
        };
        diagDetail=new TextBlock{
            FontSize=11.5,
            Opacity=.68,
            HorizontalAlignment=HorizontalAlignment.Right,
            TextTrimming=TextTrimming.CharacterEllipsis,
            MaxWidth=210,
            Text=diagRight
        };
        lastDiagWarnKey=(diagHasWarn,ActualTheme==ElementTheme.Dark);
        lastDiagTextKey=null;
        lastReadingsKey=null;
        lastReadingsLive=null;
        lastReadingsReleased=null;
        if(diagHasWarn)
            diagDetail.Foreground=new SolidColorBrush(lastDiagWarnKey.Value.Dark?ProtocolTheme.AmberWarn:ProtocolTheme.AmberWarnDarkText);
        var diagHead=new Grid{ColumnSpacing=8};
        diagHead.ColumnDefinitions.Add(new());
        diagHead.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        diagHead.Children.Add(diag);
        Grid.SetColumn(diagDetail,1);
        diagHead.Children.Add(diagDetail);

        var monoFont=new FontFamily("Cascadia Mono, Consolas, Courier New");
        readSticks=new TextBlock{FontFamily=monoFont,FontSize=11.5,Opacity=.78,Text="L 128,128  R 128,128"};
        readTriggers=new TextBlock{FontFamily=monoFont,FontSize=11.5,Opacity=.78,HorizontalAlignment=HorizontalAlignment.Center,Text="LT   0  RT   0"};
        readButtons=new TextBlock{FontFamily=monoFont,FontSize=11.5,Opacity=.78,HorizontalAlignment=HorizontalAlignment.Right,Text="BTN 0x0000"};
        readingsGrid=new Grid{ColumnSpacing=8,Visibility=Visibility.Collapsed};
        readingsGrid.ColumnDefinitions.Add(new());
        readingsGrid.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        readingsGrid.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        readingsGrid.Children.Add(readSticks);
        Grid.SetColumn(readTriggers,1);readingsGrid.Children.Add(readTriggers);
        Grid.SetColumn(readButtons,2);readingsGrid.Children.Add(readButtons);

        readings=new TextBlock{
            FontSize=11.5,
            Opacity=.62,
            TextTrimming=TextTrimming.CharacterEllipsis,
            Text=cur.Released?L.T("原生直连 · 未采集输入","Direct · Capture paused"):L.T("等待手柄输入","Waiting for input")
        };
        var diagCard=SettingsCard(new StackPanel{Spacing=4,Children={diagHead,readingsGrid,readings}},new Thickness(10,6,10,6));

        var hostGrid=new Grid{RowSpacing=7};
        hostGrid.RowDefinitions.Add(new(){Height=GridLength.Auto});
        hostGrid.RowDefinitions.Add(new(){Height=GridLength.Auto});
        hostGrid.RowDefinitions.Add(new(){Height=new GridLength(1,GridUnitType.Star)});
        hostGrid.RowDefinitions.Add(new(){Height=GridLength.Auto});
        hostGrid.Children.Add(toolbarCard);
        Grid.SetRow(exportResultCard,1);
        hostGrid.Children.Add(exportResultCard);
        Grid.SetRow(embeddedLog,2);
        hostGrid.Children.Add(embeddedLog);
        Grid.SetRow(diagCard,3);
        hostGrid.Children.Add(diagCard);

        LogHost.Children.Clear();
        LogHost.Children.Add(hostGrid);
    }

    (string Left,string Right,bool HasWarn) FormatDebugDiagParts(Status s,string warning){
        string note=s.DisplayNote;
        string pname=!string.IsNullOrWhiteSpace(s.Name)?L.ProfileName(s.Name):Edited.Title;
        string left=!string.IsNullOrWhiteSpace(note) && !string.IsNullOrWhiteSpace(pname)
            ? note+" · "+pname
            : !string.IsNullOrWhiteSpace(note) ? note
            : !string.IsNullOrWhiteSpace(pname) ? pname
            : L.T("等待连接","Waiting");
        string activeWarn=!string.IsNullOrWhiteSpace(warning)?warning:s.Warning;
        bool hasWarn=!string.IsNullOrWhiteSpace(activeWarn);
        string right=hasWarn?activeWarn:(app.Audio??"");
        return (left,right,hasWarn);
    }

    // ---- Tab 5: 关于 (Brand Banner + Flat Update Rows + Compact Runtime Versions, Zero Scroll) ----
    void AboutPage(){
        FrameworkElement brandLogo;
        string logoPath=App.FileInApp("controller.png");
        if(File.Exists(logoPath)){
            brandLogo=new Image{
                Source=new BitmapImage(new Uri(logoPath)),
                Width=36,Height=36,
                VerticalAlignment=VerticalAlignment.Center
            };
        }else{
            var mini=new DualCircleOrb(OrbSize.Mini){VerticalAlignment=VerticalAlignment.Center};
            mini.Update("DualSense",OutputMode.Direct,false,false,true,dark:ActualTheme==ElementTheme.Dark);
            brandLogo=mini;
        }

        var brandGrid=new Grid{ColumnSpacing=11};
        brandGrid.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        brandGrid.ColumnDefinitions.Add(new());
        brandGrid.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        brandGrid.Children.Add(brandLogo);

        var titleCol=new StackPanel{Spacing=1,VerticalAlignment=VerticalAlignment.Center};
        titleCol.Children.Add(new TextBlock{Text=Settings.IsPortable?"DualFusion · "+L.T("便携版","Portable"):"DualFusion",FontSize=15.5,FontWeight=FontWeights.SemiBold});
        string editionSub=StoreEnv.IsStoreBuild
            ? $"v{DebugReport.Version} · {L.T("Microsoft Store 版","Microsoft Store")}"
            : Settings.IsPortable
                ? $"v{DebugReport.Version} · {L.T("便携版 (./data)","Portable (./data)")}"
                : $"v{DebugReport.Version} · {L.T("DualSense 助手","DualSense")}";
        titleCol.Children.Add(new TextBlock{Text=editionSub,FontSize=11.5,Opacity=.68,TextTrimming=TextTrimming.CharacterEllipsis});
        Grid.SetColumn(titleCol,1);
        brandGrid.Children.Add(titleCol);

        var links=new StackPanel{
            Orientation=Orientation.Horizontal,
            Spacing=2,
            VerticalAlignment=VerticalAlignment.Center,
            Children={ProjectLink(L.T("主页","GitHub"),Repository),ProjectLink(L.T("指南","Guide"),StoreEnv.GuideUrl),ProjectLink(L.T("反馈","Issues"),NewIssue),ProjectLink(L.T("隐私","Privacy"),StoreEnv.PrivacyPolicyUrl)}
        };
        Grid.SetColumn(links,2);
        brandGrid.Children.Add(links);
        Page.Children.Add(SettingsCard(brandGrid,new Thickness(12,9,10,9)));

        UpdateSettingsRows();
        RuntimeLibrariesSection();
    }
}

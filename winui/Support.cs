using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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
            bundle?DebugReport.SettingsSnapshot(app):null,history.Rows,history.Dropped);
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
            new TextBlock{Text=title,FontSize=16,FontWeight=FontWeights.SemiBold,VerticalAlignment=VerticalAlignment.Center}}};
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

    // ---- Tab 4: 调试 (Non-Scrolling Toolbar + Live Embedded 操作日志 + Compact Diagnostics Strip) ----
    void BuildDebugPage(){
        var statusText=new TextBlock{
            FontSize=11.5,
            Opacity=.74,
            VerticalAlignment=VerticalAlignment.Center,
            HorizontalAlignment=HorizontalAlignment.Right,
            TextTrimming=TextTrimming.CharacterEllipsis
        };

        var copyBtn=new Button{
            Content=L.T("复制环境","Copy Info"),
            Height=28,
            Padding=new(10,0,10,0),
            CornerRadius=new(4),
            FontSize=12,
            Style=(Style)Application.Current.Resources["AccentButtonStyle"]
        };
        ToolTipService.SetToolTip(copyBtn,L.T("复制脱敏环境与驱动摘要到剪贴板","Copy redacted environment & driver summary"));
        copyBtn.Click+=async (_,_)=>await Guard(async ()=>{
            copyBtn.IsEnabled=false;
            statusText.Text=L.T("读取中…","Reading…");
            try{
                var report=Snapshot(false,false);
                var summary=await Task.Run(()=>report.Summary(Components.Read()));
                var data=new DataPackage();
                data.SetText(summary);
                Clipboard.SetContent(data);
                Clipboard.Flush();
                statusText.Text=L.T("已复制","Copied");
            }catch{statusText.Text=L.T("复制失败","Copy failed");}
            finally{copyBtn.IsEnabled=true;}
        });

        var exportBtn=DebugExport=new Button{
            Content=L.T("导出调试包…","Export ZIP…"),
            Height=28,
            Padding=new(10,0,10,0),
            CornerRadius=new(4),
            FontSize=12
        };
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
            statusText.Text=L.T("打包中…","Packaging…");
            try{
                string savedPath=await ExportDebug(folder.Path,events.IsChecked==true,original.IsChecked==true);
                statusText.Text=L.T("已导出 ","Exported ")+Path.GetFileName(savedPath);
            }catch(Exception ex){statusText.Text=L.T("导出失败：","Export failed: ")+ex.Message;}
        });

        var folderBtn=new Button{
            Height=28,
            Padding=new(9,0,9,0),
            CornerRadius=new(4),
            FontSize=12,
            Content=new StackPanel{Orientation=Orientation.Horizontal,Spacing=5,Children={
                new FontIcon{Glyph="\uE8B7",FontFamily=GlassBackdrop.IconFont,FontSize=12,VerticalAlignment=VerticalAlignment.Center},
                new TextBlock{Text=L.T("目录","Folder"),VerticalAlignment=VerticalAlignment.Center}}}
        };
        ToolTipService.SetToolTip(folderBtn,L.T("打开配置与日志目录","Open config & logs folder"));
        folderBtn.Click+=(_,_)=>{
            Directory.CreateDirectory(Settings.Folder);
            Process.Start(new ProcessStartInfo(Settings.Folder){UseShellExecute=true});
        };

        var telemetryBtn=new Button{
            Height=28,
            Padding=new(9,0,9,0),
            CornerRadius=new(4),
            FontSize=12,
            Content=new StackPanel{Orientation=Orientation.Horizontal,Spacing=5,Children={
                new FontIcon{Glyph="\uE9D9",FontFamily=GlassBackdrop.IconFont,FontSize=12,VerticalAlignment=VerticalAlignment.Center},
                new TextBlock{Text=L.T("硬件测试","HW Test"),VerticalAlignment=VerticalAlignment.Center}}}
        };
        ToolTipService.SetToolTip(telemetryBtn,L.T("打开硬件测试面板","Open hardware test panel"));
        telemetryBtn.Click+=(_,_)=>app.OpenCompanion(CompanionRoute.Telemetry,toggleIfSame:false,returnTo:CompanionRoute.SettingsDebug);

        var btDbgBtn=new Button{
            Height=28,
            Padding=new(9,0,9,0),
            CornerRadius=new(4),
            FontSize=12,
            Content=new StackPanel{Orientation=Orientation.Horizontal,Spacing=5,Children={
                new FontIcon{Glyph="\uE702",FontFamily=GlassBackdrop.IconFont,FontSize=12,VerticalAlignment=VerticalAlignment.Center},
                new TextBlock{Text=L.T("蓝牙调试","BT Debug"),VerticalAlignment=VerticalAlignment.Center}}}
        };
        ToolTipService.SetToolTip(btDbgBtn,L.T("打开蓝牙触觉与音频实时调试面板","Open Bluetooth haptics & audio debug panel"));
        btDbgBtn.Click+=(_,_)=>app.OpenCompanion(CompanionRoute.BtDebug,toggleIfSame:false,returnTo:CompanionRoute.SettingsDebug);

        var barGrid=new Grid{ColumnSpacing=6};
        barGrid.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        barGrid.ColumnDefinitions.Add(new());
        barGrid.Children.Add(new StackPanel{
            Orientation=Orientation.Horizontal,
            Spacing=5,
            Children={copyBtn,exportBtn,folderBtn,telemetryBtn,btDbgBtn}
        });
        Grid.SetColumn(statusText,1);
        barGrid.Children.Add(statusText);
        var toolbarCard=SettingsCard(barGrid,new Thickness(10,6,10,6));

        embeddedLog=new InputPreview(app.Events){
            RequestedTheme=RequestedTheme,
            IsTabStop=true
        };
        var family=app.Look.Font==""?FontFamily.XamlAutoFontFamily:new FontFamily(app.Look.Font);
        var brush=ThemeSurface.Panel(app.Look,ActualTheme==ElementTheme.Dark,app.BackgroundPhoto!=null);
        embeddedLog.ApplyLook(app.Look,ActualTheme==ElementTheme.Dark,app.BackgroundPhoto,family,brush);

        var cur=app.engine?.Current??new Status();
        diag=new TextBlock{
            FontSize=11.5,
            Opacity=.78,
            TextTrimming=TextTrimming.CharacterEllipsis,
            Text=FormatDebugDiag(cur)
        };
        readings=new TextBlock{
            FontSize=11.5,
            Opacity=.68,
            TextTrimming=TextTrimming.CharacterEllipsis,
            Text=cur.Released?L.T("原生直连 · 已停止采集","Direct · Capture paused"):L.T("等待手柄输入","Waiting for input")
        };
        var diagCard=SettingsCard(new StackPanel{Spacing=3,Children={diag,readings}},new Thickness(10,6,10,6));

        var hostGrid=new Grid{RowSpacing=8};
        hostGrid.RowDefinitions.Add(new(){Height=GridLength.Auto});
        hostGrid.RowDefinitions.Add(new(){Height=new GridLength(1,GridUnitType.Star)});
        hostGrid.RowDefinitions.Add(new(){Height=GridLength.Auto});
        hostGrid.Children.Add(toolbarCard);
        Grid.SetRow(embeddedLog,1);
        hostGrid.Children.Add(embeddedLog);
        Grid.SetRow(diagCard,2);
        hostGrid.Children.Add(diagCard);

        LogHost.Children.Clear();
        LogHost.Children.Add(hostGrid);
    }

    string FormatDebugDiag(Status s){
        var parts=new System.Collections.Generic.List<string>(4);
        if(!string.IsNullOrWhiteSpace(s.DisplayNote))parts.Add(s.DisplayNote);
        string pname=!string.IsNullOrWhiteSpace(s.Name)?L.ProfileName(s.Name):Edited.Title;
        if(!string.IsNullOrWhiteSpace(pname))parts.Add(L.T("方案 ","Profile ")+pname);
        if(!string.IsNullOrWhiteSpace(app.Audio))parts.Add(app.Audio);
        if(!string.IsNullOrWhiteSpace(s.Warning))parts.Add(s.Warning);
        return parts.Count>0?string.Join(" · ",parts):L.T("等待连接","Waiting");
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
        string editionSub=Settings.IsPortable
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

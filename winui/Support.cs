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
        var link=new HyperlinkButton{NavigateUri=new Uri(address),Padding=new(8,0,8,0),MinHeight=28,
            VerticalContentAlignment=VerticalAlignment.Center,CornerRadius=new(4),FontSize=12,
            Content=new StackPanel{Orientation=Orientation.Horizontal,Spacing=4,Children={
                new TextBlock{Text=caption,VerticalAlignment=VerticalAlignment.Center},
                new FontIcon{Glyph="\uE8A7",FontSize=10,VerticalAlignment=VerticalAlignment.Center}}}};
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(link,caption);
        ToolTipService.SetToolTip(link,address);
        return link;
    }
    StackPanel SupportGroup(string title,string glyph,FrameworkElement? trailing=null){
        var group=new StackPanel{Spacing=7};
        var titleLeft=new StackPanel{Orientation=Orientation.Horizontal,Spacing=9,Children={
            new FontIcon{Glyph=glyph,FontSize=16,VerticalAlignment=VerticalAlignment.Center},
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
            Content="复制环境",
            Height=28,
            Padding=new(10,0,10,0),
            CornerRadius=new(4),
            FontSize=12,
            Style=(Style)Application.Current.Resources["AccentButtonStyle"]
        };
        ToolTipService.SetToolTip(copyBtn,"复制脱敏环境与驱动摘要到剪贴板");
        copyBtn.Click+=async (_,_)=>await Guard(async ()=>{
            copyBtn.IsEnabled=false;
            statusText.Text="读取中…";
            try{
                var report=Snapshot(false,false);
                var summary=await Task.Run(()=>report.Summary(Components.Read()));
                var data=new DataPackage();
                data.SetText(summary);
                Clipboard.SetContent(data);
                Clipboard.Flush();
                statusText.Text="已复制";
            }catch{statusText.Text="复制失败";}
            finally{copyBtn.IsEnabled=true;}
        });

        var exportBtn=DebugExport=new Button{
            Content="导出调试包…",
            Height=28,
            Padding=new(10,0,10,0),
            CornerRadius=new(4),
            FontSize=12
        };
        exportBtn.Click+=async (_,_)=>await Guard(async ()=>{
            var events=new CheckBox{Content="附带手柄按键记录",IsChecked=true};
            var original=new CheckBox{Content="保留日志原文（含路径与设备标识）"};
            var note=new TextBlock{TextWrapping=TextWrapping.Wrap,FontSize=12,Opacity=.76};
            void Privacy()=>note.Text=original.IsChecked==true
                ?"原文含用户名与路径，请勿直接发到公开页面。"
                :"默认遮盖常见路径与设备标识，仅保存到本机。";
            Privacy();original.Click+=(_,_)=>Privacy();
            var content=new StackPanel{Spacing=8,Children={events,original,note}};
            var dlg=new ContentDialog{
                Title="导出调试包 (ZIP)",
                XamlRoot=XamlRoot,
                RequestedTheme=RequestedTheme,
                Content=content,
                PrimaryButtonText="选择目录并导出",
                CloseButtonText="取消",
                DefaultButton=ContentDialogButton.Primary
            };
            if(await dlg.ShowAsync()!=ContentDialogResult.Primary)return;
            var folder=await DebugFolder().PickSingleFolderAsync();
            if(string.IsNullOrEmpty(folder?.Path))return;
            statusText.Text="打包中…";
            try{
                string savedPath=await ExportDebug(folder.Path,events.IsChecked==true,original.IsChecked==true);
                statusText.Text="已导出 "+Path.GetFileName(savedPath);
            }catch(Exception ex){statusText.Text="导出失败："+ex.Message;}
        });

        var folderBtn=new Button{
            Height=28,
            Padding=new(9,0,9,0),
            CornerRadius=new(4),
            FontSize=12,
            Content=new StackPanel{Orientation=Orientation.Horizontal,Spacing=5,Children={
                new FontIcon{Glyph="\uE8B7",FontSize=12,VerticalAlignment=VerticalAlignment.Center},
                new TextBlock{Text="目录",VerticalAlignment=VerticalAlignment.Center}}}
        };
        ToolTipService.SetToolTip(folderBtn,"打开配置与日志目录");
        folderBtn.Click+=(_,_)=>{
            Directory.CreateDirectory(Settings.Folder);
            Process.Start(new ProcessStartInfo(Settings.Folder){UseShellExecute=true});
        };

        var barGrid=new Grid{ColumnSpacing=6};
        barGrid.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        barGrid.ColumnDefinitions.Add(new());
        barGrid.Children.Add(new StackPanel{
            Orientation=Orientation.Horizontal,
            Spacing=6,
            Children={copyBtn,exportBtn,folderBtn}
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
            Text=cur.Released?"原生直连 · 已停止采集":"等待手柄输入"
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
        if(!string.IsNullOrWhiteSpace(s.Note))parts.Add(s.Note);
        string pname=!string.IsNullOrWhiteSpace(s.Name)?s.Name:Edited.Title;
        if(!string.IsNullOrWhiteSpace(pname))parts.Add("方案 "+pname);
        if(!string.IsNullOrWhiteSpace(app.Audio))parts.Add(app.Audio);
        if(!string.IsNullOrWhiteSpace(s.Warning))parts.Add(s.Warning);
        return parts.Count>0?string.Join(" · ",parts):"等待连接";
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
        titleCol.Children.Add(new TextBlock{Text="DualFusion",FontSize=15.5,FontWeight=FontWeights.SemiBold});
        titleCol.Children.Add(new TextBlock{Text=$"v{DebugReport.Version} · DualSense 多协议融合助手",FontSize=11.5,Opacity=.68,TextTrimming=TextTrimming.CharacterEllipsis});
        Grid.SetColumn(titleCol,1);
        brandGrid.Children.Add(titleCol);

        var links=new StackPanel{
            Orientation=Orientation.Horizontal,
            Spacing=2,
            VerticalAlignment=VerticalAlignment.Center,
            Children={ProjectLink("主页",Repository),ProjectLink("反馈",NewIssue)}
        };
        Grid.SetColumn(links,2);
        brandGrid.Children.Add(links);
        Page.Children.Add(SettingsCard(brandGrid,new Thickness(12,9,10,9)));

        UpdateSettingsRows();
        RuntimeLibrariesSection();
    }
}

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace DualFusion;
internal sealed partial class GamePicker : ContentDialog
{
    static readonly HashSet<string> Launchers=new(StringComparer.OrdinalIgnoreCase){
        "steam.exe","steamwebhelper.exe","epicgameslauncher.exe","eadesktop.exe",
        "upc.exe","ubisoftconnect.exe","battle.net.exe","riotclientservices.exe",
        "riotclientux.exe","wegame.exe","hyp.exe","launcher.exe",
        "gog galaxy.exe","playnite.desktopapp.exe"
    };
    internal static bool IsLauncher(string exe)=>!string.IsNullOrEmpty(exe) && Launchers.Contains(Path.GetFileName(exe));

    internal sealed record Entry(string Exe,string Title,bool Windowed,bool Bound){
        public bool Launcher=>IsLauncher(Exe);
        public string Caption=>Title.Length==0?Path.GetFileName(Exe):Path.GetFileName(Exe)+"  ·  "+Title;
        public string Status=>Bound?L.T("已绑定","Bound"):Launcher?L.T("启动器","Launcher"):Windowed?"":L.T("后台","Background");
        public string Details=>Caption+Environment.NewLine+Exe+(Launcher && !Bound?Environment.NewLine+L.T("提示：这是启动器，建议选游戏本体","Tip: this looks like a launcher; prefer the actual game .exe"):"");
    }
    readonly HashSet<string> bound;
    Entry[] entries=[];

    internal readonly TextBox Query=new(){PlaceholderText=L.T("搜索进程名、标题或路径","Search process name, window title, or path"),MinWidth=0,MinHeight=36,HorizontalAlignment=HorizontalAlignment.Stretch};
    internal readonly CheckBox BackgroundApps=new(){Content=L.T("显示后台进程","Show background apps"),MinWidth=0};
    internal readonly Button RefreshButton=new(){
        HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center,
        HorizontalContentAlignment=HorizontalAlignment.Center,VerticalContentAlignment=VerticalAlignment.Center,
        Width=36,Height=36,MinWidth=0,Padding=new(0),CornerRadius=new(8)
    };
    readonly FontIcon refreshIcon=new(){Glyph="\uE72C",FontSize=16};
    readonly ProgressRing progress=new(){Width=18,Height=18,IsActive=false,Visibility=Visibility.Collapsed};
    internal FrameworkElement RefreshGlyph=>busy?progress:refreshIcon;
    internal void RefreshState(bool reading){
        busy=reading;
        RefreshButton.IsEnabled=!reading;
        refreshIcon.Visibility=reading?Visibility.Collapsed:Visibility.Visible;
        progress.Visibility=reading?Visibility.Visible:Visibility.Collapsed;
        progress.IsActive=reading;
    }
    internal readonly TextBlock CountLabel=new(){Text=L.T("读取中…","Scanning…"),VerticalAlignment=VerticalAlignment.Center,FontSize=12,Opacity=.75,TextTrimming=TextTrimming.CharacterEllipsis};
    internal readonly ListView Rows=new(){Height=218,SelectionMode=ListViewSelectionMode.Single};
    internal string? SelectedPath= null;
    bool closed,busy;
    readonly string recent;
    internal GamePicker(Settings config,string recent=""){
        this.recent=recent;
        bound=new(config.Profiles.Select(p=>p.Exe),StringComparer.OrdinalIgnoreCase);
        Title=L.T("绑定应用","Bind Game / App");PrimaryButtonText=L.T("绑定","Bind");SecondaryButtonText=L.T("浏览文件","Browse…");CloseButtonText=L.T("取消","Cancel");IsPrimaryButtonEnabled=false;
        DefaultButton=ContentDialogButton.Primary;
        RefreshButton.Content=new Grid{Children={refreshIcon,progress}};
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(RefreshButton,L.T("刷新进程列表","Refresh process list"));
        ToolTipService.SetToolTip(RefreshButton,L.T("刷新进程列表 (F5)","Refresh process list (F5)"));
        // Keep the entire TextBox row free for its focus border and built-in clear button.
        var options=new Grid{ColumnSpacing=8};
        options.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        options.ColumnDefinitions.Add(new());
        options.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        Grid.SetColumn(CountLabel,1);
        Grid.SetColumn(BackgroundApps,2);
        BackgroundApps.VerticalAlignment=VerticalAlignment.Center;
        options.Children.Add(RefreshButton);
        options.Children.Add(CountLabel);
        options.Children.Add(BackgroundApps);
        Content=new StackPanel{Spacing=8,Children={Query,options,Rows}};
        RefreshButton.Click+=async (_,_)=>await Refresh();
        Query.TextChanged+=(_,_)=>Filter();
        BackgroundApps.Click+=(_,_)=>Filter();
        Rows.SelectionChanged+=(_,_)=>{
            var item=(Rows.SelectedItem as ListViewItem)?.Tag as Entry;
            SelectedPath=item?.Exe;IsPrimaryButtonEnabled=item!=null;
            PrimaryButtonText=item?.Bound==true?L.T("选择方案","Select Profile"):L.T("绑定","Bind");
        };
        KeyDown+=async (_,e)=>{if(e.Key==VirtualKey.F5){e.Handled=true;await Refresh();}};
        Opened+=async (_,_)=>{Query.Focus(FocusState.Programmatic);if(!App.Testing)await Refresh();};
        Closed+=(_,_)=>closed=true;
    }
    // The saved path must agree with the foreground matcher, including for duplicate names.
    internal Entry[] Scan(){
        var results=new List<Entry>();
        using var current=Process.GetCurrentProcess();
        int session=current.SessionId;
        foreach(var process in Process.GetProcesses()){
            using(process){
                try{
                    if(process.Id==Environment.ProcessId || process.SessionId!=session ||
                       process.ProcessName.Equals("DualFusion",StringComparison.OrdinalIgnoreCase))continue;
                    string path=Native.ImagePath(process.Id);
                    if(string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path) ||
                       !path.EndsWith(".exe",StringComparison.OrdinalIgnoreCase))continue;
                    bool window=process.MainWindowHandle!=IntPtr.Zero;
                    string title=window?process.MainWindowTitle.Trim():"";
                    results.Add(new(path,title,window,bound.Contains(path)));
                }catch(Exception ex) when(ex is Win32Exception or InvalidOperationException or NotSupportedException or ArgumentException){
                    // The process exited or Windows denied access to the image path.
                }
            }
        }
        return results.ToArray();
    }

    async Task Refresh(){
        if(busy || closed)return;
        RefreshState(true);CountLabel.Text=L.T("读取中…","Scanning…");
        try{
            var result=await Task.Run(Scan);
            if(!closed){entries=result;Filter();}
        }catch(Exception){CountLabel.Text=L.T("请从文件选择","Use Browse to pick an .exe");}
        finally{RefreshState(false);}
    }
    internal void Populate(Entry[] data){entries=data;Filter();}
    internal void Filter(){
        var term=Query.Text.Trim();
        string? previous=SelectedPath;
        bool Recent(Entry item)=>item.Exe.Equals(recent,StringComparison.OrdinalIgnoreCase);
        var items=entries.Where(i=>(i.Windowed || Recent(i) || BackgroundApps.IsChecked==true) &&
            (i.Exe.Contains(term,StringComparison.OrdinalIgnoreCase) || i.Title.Contains(term,StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(i=>i.Windowed).ThenByDescending(i=>i.Title.Length>0)
            .DistinctBy(i=>i.Exe,StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(Recent).ThenByDescending(i=>i.Windowed).ThenBy(i=>i.Caption,StringComparer.CurrentCultureIgnoreCase).ToArray();
        Rows.Items.Clear();
        CountLabel.Text=items.Length>0?L.F("{0} 个程序","{0} app(s)",items.Length):L.T("无匹配程序","No matching apps");
        foreach(var entry in items){
            var rowGrid=new Grid{ColumnSpacing=10};
            rowGrid.ColumnDefinitions.Add(new(){Width=new(20)});
            rowGrid.ColumnDefinitions.Add(new(){Width=new(1,GridUnitType.Star)});

            UIElement icon=ExeIcon.Get(entry.Exe,large:false) is { } img
                ? new Image{Source=img,Width=20,Height=20,VerticalAlignment=VerticalAlignment.Center}
                : new FontIcon{Glyph="\uE756",FontSize=15,Opacity=0.72,HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center};
            rowGrid.Children.Add(icon);

            var text=new StackPanel{Spacing=2,Margin=new(0,4,0,4)};
            string label=Recent(entry)?L.T("最近前台","Recent"):entry.Status;
            text.Children.Add(new TextBlock{Text=(label==""?"":"["+label+"]  ")+entry.Caption,
                FontWeight=Microsoft.UI.Text.FontWeights.SemiBold,TextTrimming=TextTrimming.CharacterEllipsis});
            string subtitle=entry.Launcher && !entry.Bound?entry.Exe+L.T(" · 建议选游戏本体"," · Prefer game .exe"):entry.Exe;
            text.Children.Add(new TextBlock{Text=subtitle,FontSize=11,Opacity=.75,TextTrimming=TextTrimming.CharacterEllipsis});
            Grid.SetColumn(text,1);
            rowGrid.Children.Add(text);

            var row=new ListViewItem{Tag=entry,Content=rowGrid,HorizontalContentAlignment=HorizontalAlignment.Stretch,Padding=new(7,2,7,2)};
            ToolTipService.SetToolTip(row,entry.Details);
            row.DoubleTapped+=(_,_)=>{SelectedPath=entry.Exe;Accepted=true;Hide();};
            Rows.Items.Add(row);
            if(entry.Exe.Equals(previous,StringComparison.OrdinalIgnoreCase) || (items.Length==1 && term!=""))Rows.SelectedItem=row;
        }
        if(Rows.SelectedItem!=null)Rows.ScrollIntoView(Rows.SelectedItem);
    }
    internal bool Accepted;
}
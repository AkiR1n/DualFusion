using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.UI;
namespace DualFusion;

internal enum PanelLayout
{
    Standard = 0,
    Orbs = 1
}

internal sealed class Appearance
{
    public GlassLevel Glass{get;set;}=GlassLevel.Solid;
    public PanelLayout Layout{get;set;}=PanelLayout.Standard;
    public string Picture{get;set;}="";
    public string Font{get;set;}="";
    public int Palette{get;set;}
    public uint Custom{get;set;}=0x2882ed;
    public bool FollowSystem{get;set;}=true;
    public int Transparency{get;set;}=32;
    public int Frost{get;set;}=25;
    // Retired legacy Win10 reveal field kept only for backwards-compatible JSON deserialization.
    public bool PointerLight{get;set;}
    public bool AutoDim{get;set;}=true;
    public int Dim{get;set;}=42;
    public static Appearance Parse(string json){
        var a=JsonSerializer.Deserialize(json,AppJsonContext.Default.Appearance)??new();
        a.Glass = Enum.IsDefined(a.Glass) ? a.Glass : GlassLevel.Solid;
        a.Layout = PanelLayout.Standard;
        a.Picture??="";a.Font??="";a.Palette=Math.Clamp(a.Palette,0,3);
        a.Transparency=Math.Clamp(a.Transparency,0,100);
        a.Frost=Math.Clamp(a.Frost,0,100);
        a.Dim=Math.Clamp(a.Dim,0,100);
        a.PointerLight=false;
        return a;
    }
}

internal sealed record Wallpaper(int Width,int Height,byte[] Pixels)
{
    internal static async Task<Wallpaper> Read(string path){
        using var stream=File.OpenRead(path);
        using var input=stream.AsRandomAccessStream();
        var decoder=await BitmapDecoder.CreateAsync(input);
        double scale=Math.Min(1,1600d/Math.Max(decoder.PixelWidth,decoder.PixelHeight));
        var transform=new BitmapTransform{ScaledWidth=Math.Max(1,(uint)(decoder.PixelWidth*scale)),
            ScaledHeight=Math.Max(1,(uint)(decoder.PixelHeight*scale))};
        using var bitmap=await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8,BitmapAlphaMode.Premultiplied,
            transform,ExifOrientationMode.RespectExifOrientation,ColorManagementMode.ColorManageToSRgb);
        var pixels=new byte[bitmap.PixelWidth*bitmap.PixelHeight*4];
        bitmap.CopyToBuffer(pixels.AsBuffer());
        return new(bitmap.PixelWidth,bitmap.PixelHeight,pixels);
    }
    internal byte[] Blur(int strength){
        if(strength==0)return Pixels;
        int radius=Math.Max(1,Math.Max(Width,Height)*strength/5000);
        var a=(byte[])Pixels.Clone();var b=new byte[a.Length];
        for(int i=0;i<3;i++){
            Pass(a,b,Width,Height);Pass(b,a,Height,Width);
        }
        return a;
        void Pass(byte[] src,byte[] dest,int w,int h){
            int span=2*radius+1;
            for(int y=0;y<h;y++){
                int row=y*w*4;
                for(int c=0;c<4;c++){
                    int sum=0;
                    for(int j=-radius;j<=radius;j++)sum+=src[row+4*Math.Clamp(j,0,w-1)+c];
                    for(int x=0;x<w;x++){
                        dest[(x*h+y)*4+c]=(byte)(sum/span);
                        sum+=src[row+4*Math.Min(w-1,x+radius+1)+c]-src[row+4*Math.Max(0,x-radius)+c];
                    }
                }
            }
        }
    }
}

public sealed partial class ThemeSurface : Grid
{
    internal readonly Image Photo=new(){Stretch=Stretch.UniformToFill};
    internal readonly Border Shade=new(){Background=new SolidColorBrush(Microsoft.UI.Colors.Black)};
    readonly Border veil=new();
    public ThemeSurface(){Children.Add(Photo);Children.Add(Shade);Children.Add(veil);}
    internal void Apply(Appearance a,bool dark,ImageSource? image){
        Photo.Source=image;
        Shade.Opacity=dark && a.AutoDim && image!=null?a.Dim/100d:0;
        veil.Background=new SolidColorBrush(dark?Microsoft.UI.Colors.Black:Microsoft.UI.Colors.White);
        veil.Opacity=image==null?0:(1-a.Transparency/100d)*.82;
    }
    internal static Brush Panel(Appearance a,bool dark,bool photo){
        if(!photo)return GlassBackdrop.CardFill(dark,a.Glass);
        byte tint=dark?(byte)42:(byte)255;
        double alpha=1-a.Transparency*.0085;
        return new SolidColorBrush(Color.FromArgb((byte)(255*alpha),tint,tint,tint));
    }
}

public partial class App
{
    internal Appearance Look=new();
    internal WriteableBitmap? BackgroundPhoto;
    Wallpaper? original;
    string? wallpaperLoadingPath;
    long themeDue;
    int generation;
    internal string PictureError="";
    static string LookFile=>Path.Combine(Settings.Folder,"theme.json");
    internal bool HasWallpaperCache => BackgroundPhoto != null || original != null || wallpaperLoadingPath != null;

    internal void ReleaseWallpaperCache()
    {
        generation++;
        wallpaperLoadingPath = null;
        BackgroundPhoto = null;
        original = null;
    }

    internal void EnsureWallpaperPrewarmed()
    {
        if (quitting || Look.Picture.Length == 0 || (BackgroundPhoto != null && original != null)) return;
        if (string.Equals(wallpaperLoadingPath, Look.Picture, StringComparison.OrdinalIgnoreCase)) return;
        _ = LoadPicture(Look.Picture, save: false);
    }

    void LoadAppearance(){
        if(Testing)return;
        try{if(File.Exists(LookFile))Look=Appearance.Parse(File.ReadAllText(LookFile));}
        catch(Exception e){Log.Write("主题："+e.Message);}
        if(Look.FollowSystem)dark=SystemDark;
        if(Look.Picture.Length>0)_=LoadPicture(Look.Picture,false);
    }
    internal async Task LoadPicture(string path,bool save=true){
        int ticket=++generation;
        int latestTicket=ticket;
        wallpaperLoadingPath=path.Length==0?null:path;
        try{
            var decoded=path.Length==0?null:await Wallpaper.Read(path);
            if(ticket!=generation)return;
            original=decoded;pictureColor=decoded==null?null:Extract(decoded);Look.Picture=path;PictureError="";
            latestTicket=await RenderBlurCoreAsync(delay:false);
            if(latestTicket!=generation)return;
            ApplyAppearance(save);
        }catch(Exception e){
            if(ticket!=generation)return;
            PictureError=L.T("背景图无法读取，请重新选择","Unable to read background image; choose another file.");
            if(!Testing)Log.Write(e.Message);
        }finally{
            if(latestTicket==generation || ticket==generation)wallpaperLoadingPath=null;
        }
        if(companion!=null && companion.Route==CompanionRoute.SettingsAppearance)companion.BuildEditor();
    }
    internal async Task BlurPicture(bool delay){
        int ticket=await RenderBlurCoreAsync(delay);
        if(ticket!=generation)return;
        if(companion!=null)ApplyAppearance(false);
    }
    async Task<int> RenderBlurCoreAsync(bool delay){
        int ticket=++generation;
        if(delay)await Task.Delay(130);
        if(ticket!=generation)return ticket;
        if(original==null && Look.Picture.Length>0){
            wallpaperLoadingPath=Look.Picture;
            try{
                var decoded=await Wallpaper.Read(Look.Picture);
                if(ticket!=generation)return ticket;
                original=decoded;
                pictureColor=Extract(decoded);
                PictureError="";
            }catch(Exception e){
                if(ticket!=generation)return ticket;
                PictureError=L.T("背景图无法读取，请重新选择","Unable to read background image; choose another file.");
                if(!Testing)Log.Write(e.Message);
                return ticket;
            }finally{
                if(ticket==generation)wallpaperLoadingPath=null;
            }
        }
        if(original is {} photo){
            int strength=Look.Frost;
            var data=await Task.Run(()=>photo.Blur(strength));
            if(ticket!=generation)return ticket;
            var bmp=BackgroundPhoto is {} current && current.PixelWidth==photo.Width && current.PixelHeight==photo.Height
                ?current:new WriteableBitmap(photo.Width,photo.Height);
            using(var output=bmp.PixelBuffer.AsStream())output.Write(data);
            bmp.Invalidate();BackgroundPhoto=bmp;
        }else BackgroundPhoto=null;
        return ticket;
    }
    internal void ApplyAppearance(bool save=true){
        if(save && !Testing)themeDue=Environment.TickCount64+350;
        var family=Look.Font==""?FontFamily.XamlAutoFontFamily:new FontFamily(Look.Font);
        var brush=ThemeSurface.Panel(Look,dark,BackgroundPhoto!=null);
        var acc=Accent;
        quickView?.ApplyLook(dark,Look.Glass,acc);
        onboarding?.ApplyLook(dark,Look.Glass);
        Coordinator?.SetChromeDark(dark);
        companion?.ApplyLook(Look,dark,BackgroundPhoto,family,brush);
        hud?.SetTheme(dark,Look.Glass,acc);
        radial?.SetTheme(dark,Look.Glass,acc);
    }
    void SaveAppearance(){
        if(Testing || themeDue==0)return;
        themeDue=0;
        try{
            Directory.CreateDirectory(Settings.Folder);
            File.WriteAllText(LookFile+".tmp",JsonSerializer.Serialize(Look,AppJsonContext.Default.Appearance));
            File.Move(LookFile+".tmp",LookFile,true);
        }catch(Exception e){Log.Write("主题保存失败："+e.Message);}
    }
}

public sealed partial class Dashboard
{
    internal PageComboBox? HudPositionChoice, RadialPositionChoice;
    internal ToggleSwitch? LaunchAnimToggle;
    internal double Dimming=>Surface.Shade.Opacity;
    internal ImageSource? WallpaperSource=>Surface.Photo.Source;
    internal void ApplyLook(Appearance a,bool dark,ImageSource? image,FontFamily family,Brush brush){
        FontFamily=family;
        backdrop?.Apply(dark,a.Glass);
        ShellBorder.Background=image!=null
            ?new SolidColorBrush(Microsoft.UI.Colors.Transparent)
            :GlassBackdrop.WindowFallbackFill(dark,a.Glass,backdrop?.Supported==true);
        double scale = XamlRoot?.RasterizationScale ?? 1.0;
        bool hc = GlassBackdrop.IsHighContrast();
        var corner = GlassBackdrop.WindowCornerRadius(8);
        ShellBorder.CornerRadius = corner;
        BloomLayer.CornerRadius = corner;
        ShellBorder.BorderThickness = GlassBackdrop.WindowBorderThickness(hc, scale);
        ShellBorder.BorderBrush = GlassBackdrop.WindowBorderBrush(dark, hc);
        Surface.Apply(a,dark,image);
        embeddedLog?.ApplyLook(a,dark,image,family,brush);
        if(componentRows!=null && lastComponents!=null)ApplyComponents(componentRows,lastComponents);
        ApplyAccent();
    }
    static readonly Lazy<string[]> CachedSystemFonts=new(SystemFonts);
    internal static void PrewarmFonts()=>_=CachedSystemFonts.Value;
    static string[] Fonts()=>new[]{L.T("系统默认","System Default")}.Concat(CachedSystemFonts.Value).ToArray();
    static string[] SystemFonts(){
        var list=new System.Collections.Generic.SortedSet<string>(StringComparer.CurrentCultureIgnoreCase);
        using var key=Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts");
        foreach(var entry in key?.GetValueNames()??[]){
            string name=entry.Split(" (")[0];
            if(name.Contains(" & ") || name.Contains(" Bold") || name.Contains(" Italic") || name.StartsWith("@"))continue;
            list.Add(name);
        }
        list.UnionWith(GlassBackdrop.IsWin11
            ? new[]{"Microsoft YaHei UI","Microsoft YaHei","Segoe UI","Segoe UI Variable","SimSun","SimHei"}
            : new[]{"Microsoft YaHei UI","Microsoft YaHei","Segoe UI","SimSun","SimHei"});
        return list.ToArray();
    }
    internal static readonly string[] PictureTypes=[".jpg",".jpeg",".png",".bmp",".webp"];
    void ThemePage(){
        var look=app.Look;
        SettingsSection(Page,L.T("主题与材质","Theme & Material"));

        var mode=new PageComboBox{ItemsSource=new[]{L.T("浅色","Light"),L.T("深色","Dark"),L.T("跟随系统","Follow system")},SelectedIndex=look.FollowSystem?2:RequestedTheme==ElementTheme.Dark?1:0,Width=156};
        mode.SelectionChanged+=async (_,_)=>{
            if(mode.SelectedIndex<0)return;
            look.FollowSystem=mode.SelectedIndex==2;app.ApplyAppearance();
            await app.SwitchTheme(look.FollowSystem?app.SystemDark:mode.SelectedIndex==1);
        };

        var glass=new PageComboBox{ItemsSource=new[]{L.T("极透","Ultra"),L.T("高透","High"),L.T("实底（默认）","Solid (Default)")},SelectedIndex=(int)look.Glass,Width=156};
        glass.SelectionChanged+=(_,_)=>{
            if(glass.SelectedIndex<0)return;
            look.Glass=(GlassLevel)glass.SelectedIndex;
            app.ApplyAppearance();
        };
        Page.Children.Add(SettingsGroupCard(
            MakeInlineRow("\uE793",L.T("明暗模式","Color mode"),null,mode),
            MakeInlineRow("\uE790",L.T("玻璃透度","Acrylic level"),null,glass)));

        PaletteSettingsRow();

        var names=Fonts();
        var font=new PageComboBox{ItemsSource=names,SelectedIndex=look.Font==""?0:Math.Max(0,Array.IndexOf(names,look.Font)),Width=168};
        font.SelectionChanged+=(_,_)=>{look.Font=font.SelectedIndex<=0?"":names[font.SelectedIndex];app.ApplyAppearance();};
        SettingsRow(Page,"\uE8D2",L.T("界面字体","Font"),null,font,minHeight:38);

        SettingsSection(Page,L.T("浮窗与动效","Overlays & Motion"));
        var posLabels=OverlayPlacement.Labels;
        HudPositionChoice=new PageComboBox{
            ItemsSource=posLabels,
            SelectedIndex=(int)app.General.HudPosition,
            MinWidth=104,
            HorizontalAlignment=HorizontalAlignment.Right
        };
        Describe(HudPositionChoice,L.T("状态浮窗位置","Status HUD position"));
        HudPositionChoice.SelectionChanged+=(_,_)=>{
            if(HudPositionChoice.SelectedIndex<0 || syncing)return;
            var next=(OverlayPosition)HudPositionChoice.SelectedIndex;
            if(next==app.General.HudPosition)return;
            app.SaveGeneral(app.General with {HudPosition=next});
            if(!App.Testing)app.NotifyHud(L.T("状态浮窗位置","Status HUD Position"),OverlayPlacement.Labels[(int)next],1400);
        };
        RadialPositionChoice=new PageComboBox{
            ItemsSource=posLabels,
            SelectedIndex=(int)app.General.RadialPosition,
            MinWidth=104,
            HorizontalAlignment=HorizontalAlignment.Right
        };
        Describe(RadialPositionChoice,L.T("快捷轮盘位置","Radial menu position"));
        RadialPositionChoice.SelectionChanged+=(_,_)=>{
            if(RadialPositionChoice.SelectedIndex<0 || syncing)return;
            var next=(OverlayPosition)RadialPositionChoice.SelectedIndex;
            if(next==app.General.RadialPosition)return;
            app.SaveGeneral(app.General with {RadialPosition=next});
            if(!App.Testing)app.NotifyHud(L.T("快捷轮盘位置","Radial Menu Position"),OverlayPlacement.Labels[(int)next],1400);
        };
        var overlayGrid=new Grid{ColumnSpacing=10};
        overlayGrid.ColumnDefinitions.Add(new(){Width=new GridLength(1.15,GridUnitType.Star)});
        overlayGrid.ColumnDefinitions.Add(new(){Width=new GridLength(1.0,GridUnitType.Star)});
        var hudCell=MakeInlineRow("\uE7F4",L.T("状态浮窗","HUD"),null,HudPositionChoice);
        var radialCell=MakeInlineRow(null,L.T("快捷轮盘","Radial"),null,RadialPositionChoice);
        Grid.SetColumn(hudCell,0);
        Grid.SetColumn(radialCell,1);
        overlayGrid.Children.Add(hudCell);
        overlayGrid.Children.Add(radialCell);
        LaunchAnimToggle=CreateBoundToggle(L.T("面板打开融合动画","Panel open animation"),app.General.LaunchAnimation,v=>app.SaveGeneral(app.General with {LaunchAnimation=v}));
        Page.Children.Add(SettingsGroupCard(
            overlayGrid,
            MakeInlineRow("\uE768",L.T("面板打开融合动画","Panel open animation"),null,LaunchAnimToggle)));

        SettingsSection(Page,L.T("自定义背景","Background"));
        var choose=new Button{Content=L.T("选择…","Browse…"),Height=28,Padding=new(10,0,10,0),CornerRadius=new(4),FontSize=12};
        var remove=new Button{Content=L.T("移除","Clear"),Height=28,Padding=new(8,0,8,0),CornerRadius=new(4),FontSize=12,IsEnabled=look.Picture!=""};
        var reset=new Button{Content=L.T("恢复默认","Reset"),Height=28,Padding=new(8,0,8,0),CornerRadius=new(4),FontSize=12};
        choose.Click+=async (_,_)=>await Guard(async ()=>{
            var file=await Open(PictureTypes);
            if(!string.IsNullOrEmpty(file))await app.LoadPicture(file);
        });
        remove.Click+=async (_,_)=>await app.LoadPicture("");
        reset.Click+=async (_,_)=>{
            app.Look=new();await app.LoadPicture("");app.SetTheme(app.SystemDark);
        };
        string picSub=app.PictureError!=""?app.PictureError:look.Picture!=""?Path.GetFileName(look.Picture)
            :look.Glass==GlassLevel.Solid?L.T("未设置 · 实底表面","None · Solid surface"):L.T("未设置 · 使用系统亚克力","None · System acrylic");
        SettingsRow(Page,"\uEB9F",L.T("背景图片","Wallpaper"),picSub,new StackPanel{Orientation=Orientation.Horizontal,Spacing=6,Children={choose,remove,reset}},minHeight:42);

        void CompactRangeRow(string glyph,string title,int current,Action<int> change,bool enabled=true,Action<PageSlider>? bind=null){
            var slider=new PageSlider{Maximum=100,StepFrequency=1,Value=current,Width=148,IsEnabled=enabled,VerticalAlignment=VerticalAlignment.Center};
            var num=new TextBlock{Text=current+"%",Width=36,FontSize=12,TextAlignment=TextAlignment.Right,VerticalAlignment=VerticalAlignment.Center};
            slider.ValueChanged+=(_,e)=>{int n=(int)e.NewValue;num.Text=n+"%";change(n);app.ApplyAppearance();};
            SettingsRow(Page,glyph,title,null,new StackPanel{Orientation=Orientation.Horizontal,Spacing=6,Children={slider,num}},minHeight:36);
            bind?.Invoke(slider);
        }

        if(look.Picture!=""){
            CompactRangeRow("\uE793",L.T("背景透明度","Transparency"),look.Transparency,n=>look.Transparency=n);
            CompactRangeRow("\uE790",L.T("磨砂强度","Blur"),look.Frost,n=>{look.Frost=n;_=app.BlurPicture(true);});
            var dimToggle=new ToggleSwitch{OnContent="",OffContent="",MinWidth=0,Width=40,IsOn=look.AutoDim,VerticalAlignment=VerticalAlignment.Center};
            var dimSlider=new PageSlider{Maximum=100,StepFrequency=1,Value=look.Dim,Width=112,IsEnabled=look.AutoDim,VerticalAlignment=VerticalAlignment.Center};
            var dimNum=new TextBlock{Text=look.Dim+"%",Width=34,FontSize=12,TextAlignment=TextAlignment.Right,VerticalAlignment=VerticalAlignment.Center};
            dimSlider.ValueChanged+=(_,e)=>{int n=(int)e.NewValue;dimNum.Text=n+"%";look.Dim=n;app.ApplyAppearance();};
            dimToggle.Toggled+=(_,_)=>{dimSlider.IsEnabled=look.AutoDim=dimToggle.IsOn;app.ApplyAppearance();};
            SettingsRow(Page,"\uE708",L.T("深色压暗","Dark dim"),null,new StackPanel{Orientation=Orientation.Horizontal,Spacing=6,Children={dimSlider,dimNum,dimToggle}},minHeight:38);
        }
    }
}

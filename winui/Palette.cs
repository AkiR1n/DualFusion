using System;
using System.IO;
using System.Text;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;
namespace DualFusion;

public partial class App
{
    readonly UISettings systemColors=new();
    bool lastSystemDark=true;
    Color lastSystemAccent=ProtocolTheme.DS5Light;
    internal bool SystemDark{
        get{
            try{return lastSystemDark=systemColors.GetColorValue(UIColorType.Background).R<128;}
            catch{return lastSystemDark;}
        }
    }
    Color? desktopColor,pictureColor;
    string desktopKey="";
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]
    static extern bool SystemParametersInfo(uint action,uint size,StringBuilder data,uint flags);
    internal static Color Extract(Wallpaper image){
        var pixels=image.Pixels;
        long r=0,g=0,b=0,total=0;
        int stride=4*Math.Max(1,pixels.Length/4/30000);
        for(int i=0;i<pixels.Length;i+=stride){
            if(pixels[i+3]<200)continue;
            int red=pixels[i+2],green=pixels[i+1],blue=pixels[i];
            int range=Math.Max(red,Math.Max(green,blue))-Math.Min(red,Math.Min(green,blue));
            int weight=12+range*range;
            total+=weight;r+=red*weight;g+=green*weight;b+=blue*weight;
        }
        return total==0?Microsoft.UI.Colors.SlateBlue:Color.FromArgb(255,(byte)(r/total),(byte)(g/total),(byte)(b/total));
    }
    Color ReadSystemAccent(){
        try{return lastSystemAccent=systemColors.GetColorValue(dark?UIColorType.AccentLight2:UIColorType.AccentDark1);}
        catch{return lastSystemAccent;}
    }
    internal Color Accent=>Look.Palette switch{
        1 when desktopColor!=null=>desktopColor.Value,
        2 when pictureColor!=null=>pictureColor.Value,
        3=>Color.FromArgb(255,(byte)(Look.Custom>>16),(byte)(Look.Custom>>8),(byte)Look.Custom),
        _=>ReadSystemAccent()
    };
    internal async System.Threading.Tasks.Task RefreshPalette(){
        try{
            if(Look.FollowSystem && SystemDark!=dark)await SwitchTheme(SystemDark);
            if(Look.Palette==1){
                try{
                    var buffer=new StringBuilder(1024);
                    SystemParametersInfo(0x73,1024,buffer,0);
                    var path=buffer.ToString();
                    string key=string.IsNullOrEmpty(path)?"":path+File.GetLastWriteTimeUtc(path).Ticks;
                    if(key!=desktopKey){
                        desktopKey=key;desktopColor=null;
                        if(File.Exists(path)){
                            var image=await Wallpaper.Read(path);
                            if(key==desktopKey)desktopColor=Extract(image);
                        }
                    }
                }catch{desktopKey="";desktopColor=null;}
            }
            if(!quitting){
                var acc=Accent;
                if(companion!=null && companion.appliedColor!=acc)companion.ApplyAccent();
                quickView?.ApplyAccent(acc,dark);
                hud?.SetTheme(dark,Look.Glass,acc);
                radial?.SetTheme(dark,Look.Glass,acc);
            }
        }catch(Exception ex){
            if(!Testing && !quitting){
                Log.Write($"主题色刷新已安全跳过：{ex.GetType().Name} (0x{ex.HResult:X8})");
                ReportGuardedUiException(ex,"RefreshPalette",alreadyLogged:true);
            }
        }
    }
}
public sealed partial class Dashboard
{
    internal Color? appliedColor;
    static readonly string[] PaletteKeys=["SliderTrackValueFill",
        "SliderTrackValueFillPointerOver",
        "SliderTrackValueFillPressed",
        "SliderThumbBackground",
        "ToggleSwitchFillOn",
        "ToggleSwitchFillOnPointerOver",
        "ToggleSwitchFillOnPressed",
        "ToggleSwitchStrokeOn",
        "ToggleSwitchStrokeOnPointerOver",
        "ToggleSwitchStrokeOnPressed",
        "SelectorBarItemSelectedBorderBrush",
        "AccentButtonBackground",
        "AccentButtonBackgroundPointerOver",
        "AccentButtonBackgroundPressed",
        "ToggleSwitchKnobFillOn",
        "ToggleSwitchKnobFillOnPointerOver",
        "ToggleSwitchKnobFillOnPressed",
        "AccentButtonForeground",
        "AccentButtonForegroundPointerOver",
        "AccentButtonForegroundPressed"];
    Border? swatch;
    internal static Color AccentInk(Color color){
        static double Linear(byte channel){
            double c=channel/255d;
            return c<=.04045?c/12.92:Math.Pow((c+.055)/1.055,2.4);
        }
        double l=.2126*Linear(color.R)+.7152*Linear(color.G)+.0722*Linear(color.B);
        return (l+.05)*(l+.05)>.0525?Microsoft.UI.Colors.Black:Microsoft.UI.Colors.White;
    }
    internal static void ApplyAccentResources(ResourceDictionary target,Color color,bool isDark){
        Color hover=ProtocolTheme.Mix(color,isDark?Microsoft.UI.Colors.White:Microsoft.UI.Colors.Black,0.10);
        Color pressed=ProtocolTheme.Mix(color,isDark?Microsoft.UI.Colors.Black:Microsoft.UI.Colors.White,0.14);
        var ink=AccentInk(color);
        var pressedInk=Color.FromArgb(204,ink.R,ink.G,ink.B);
        foreach(string key in PaletteKeys){
            Color c;
            if(key.StartsWith("ToggleSwitchKnob") || key.StartsWith("AccentButtonForeground"))
                c=key.EndsWith("Pressed")?pressedInk:ink;
            else if(key.EndsWith("PointerOver"))
                c=hover;
            else if(key.EndsWith("Pressed"))
                c=pressed;
            else
                c=color;
            if(target.ContainsKey(key) && target[key] is SolidColorBrush b)b.Color=c;
            else target[key]=new SolidColorBrush(c);
        }
    }
    internal void ApplyAccent(){
        var color=app.Accent;
        bool isDark=RequestedTheme==ElementTheme.Dark;
        if(appliedColor!=color){
            ApplyAccentResources(Resources,color,isDark);
            appliedColor=color;
        }
        if(swatch!=null)swatch.Background=new SolidColorBrush(color);
    }
    void PaletteSettingsRow(){
        var look=app.Look;
        var choice=new PageComboBox{ItemsSource=new[]{L.T("跟随系统","System"),L.T("桌面壁纸","Wallpaper"),L.T("背景图取色","Background"),L.T("自选颜色","Custom")},SelectedIndex=look.Palette,Width=126};
        swatch=new Border{Width=22,Height=16,CornerRadius=new(3),Background=new SolidColorBrush(app.Accent)};
        var custom=new Button{Content=swatch,Height=32,Padding=new(6,0,6,0),CornerRadius=new(4)};
        ToolTipService.SetToolTip(custom,L.T("选择自定义主题色","Pick custom accent color"));
        var trailing=new StackPanel{Orientation=Orientation.Horizontal,Spacing=6,Children={choice,custom}};
        SettingsRow(Page,"\uE790",L.T("主题色","Accent color"),null,trailing,minHeight:42);
        choice.SelectionChanged+=async (_,_)=>{
            if(choice.SelectedIndex<0)return;
            look.Palette=choice.SelectedIndex;app.ApplyAppearance();await app.RefreshPalette();
        };
        custom.Click+=async (_,_)=>await Guard(async ()=>{
            var picker=new ColorPicker{Color=app.Accent,IsAlphaEnabled=false,IsAlphaSliderVisible=false,IsAlphaTextInputVisible=false};
            var dialog=new ContentDialog{Title=L.T("选择主题色","Pick Accent Color"),XamlRoot=XamlRoot,RequestedTheme=RequestedTheme,Content=picker,PrimaryButtonText=L.T("应用","Apply"),CloseButtonText=L.T("取消","Cancel")};
            if(await dialog.ShowAsync()!=ContentDialogResult.Primary)return;
            var c=picker.Color;look.Custom=(uint)(c.R<<16|c.G<<8|c.B);
            look.Palette=3;choice.SelectedIndex=3;app.ApplyAppearance();
        });
    }
}

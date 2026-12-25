using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;

namespace DualFusion;

// Let unhandled wheel input bubble to the surrounding ScrollViewer. The open
// popup owns its own ScrollViewer, so long lists can still scroll.
public sealed partial class PageComboBox : ComboBox
{
    public PageComboBox(){
        DefaultStyleKey=typeof(ComboBox);
        CornerRadius=new(8);
        MinHeight=32;
        VerticalContentAlignment=VerticalAlignment.Center;
        DropDownOpened+=(_,_)=>{
            if(GetTemplateChild("PopupBorder") is Border border){
                bool dark=ActualTheme==ElementTheme.Dark;
                border.CornerRadius=new(8);
                border.Background=new SolidColorBrush(dark
                    ? Windows.UI.Color.FromArgb(255,44,44,46)
                    : Windows.UI.Color.FromArgb(255,249,249,250));
                border.BorderBrush=GlassBackdrop.CardStroke(dark);
                border.BorderThickness=new(1);
            }
        };
    }
    protected override void OnPointerWheelChanged(PointerRoutedEventArgs e) { }
}
public sealed partial class PageSlider : Slider
{
    public PageSlider(){DefaultStyleKey=typeof(Slider);}
    protected override void OnPointerWheelChanged(PointerRoutedEventArgs e) { }
}

public sealed class KeyVisual
{
    // Crisp 16x16 Fluent-weight 4-sector radial wheel + center hub matching DualFusion's RadialOverlay.
    const string RadialWheelPath =
        "M 4.18,1.89 A 7.2,7.2 0 0 1 11.82,1.89 L 10.86,3.42 A 5.4,5.4 0 0 0 5.14,3.42 Z " +
        "M 14.11,4.18 A 7.2,7.2 0 0 1 14.11,11.82 L 12.58,10.86 A 5.4,5.4 0 0 0 12.58,5.14 Z " +
        "M 11.82,14.11 A 7.2,7.2 0 0 1 4.18,14.11 L 5.14,12.58 A 5.4,5.4 0 0 0 10.86,12.58 Z " +
        "M 1.89,11.82 A 7.2,7.2 0 0 1 1.89,4.18 L 3.42,5.14 A 5.4,5.4 0 0 0 3.42,10.86 Z " +
        "M 8,6.25 A 1.75,1.75 0 1 0 8,9.75 A 1.75,1.75 0 1 0 8,6.25 Z";

    internal static Viewbox RadialWheelIcon(double size = 14)
    {
        Geometry geom;
        try { geom = (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), RadialWheelPath); }
        catch
        {
            var fallback = (Microsoft.UI.Xaml.Shapes.Path)XamlReader.Load(
                $"<Path xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Data='{RadialWheelPath}'/>");
            geom = fallback.Data;
        }
        var icon = new PathIcon
        {
            Data = geom,
            Width = 16,
            Height = 16,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        return new Viewbox
        {
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Child = icon
        };
    }

    public string Name { get; }
    readonly string path;
    internal Microsoft.UI.Xaml.Shapes.Path CreatePath(){
        try{
            var geom=(Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry),path);
            return new Microsoft.UI.Xaml.Shapes.Path{
                Width=20,Height=20,
                StrokeThickness=1.8,
                StrokeLineJoin=PenLineJoin.Round,
                StrokeStartLineCap=PenLineCap.Round,
                StrokeEndLineCap=PenLineCap.Round,
                Data=geom
            };
        }catch{
            return (Microsoft.UI.Xaml.Shapes.Path)XamlReader.Load(
                $"<Path xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Width='20' Height='20' StrokeThickness='1.8' StrokeLineJoin='Round' StrokeStartLineCap='Round' StrokeEndLineCap='Round' Data='{path}'/>");
        }
    }
    public Brush? Color { get; }
    public KeyVisual(string name){
        Name=name;
        const string circle="M10,2 A8,8 0 1 1 10,18 A8,8 0 1 1 10,2 Z";
        path=(name.StartsWith("Fn ") || name.StartsWith("Pad ") || name is "No Hold" or "Layer Off" ? name : name.Split(' ')[0]) switch {
            "□"=>"M3,3 H17 V17 H3 Z",
            "×"=>"M3,3 L17,17 M17,3 L3,17",
            "○"=>circle,
            "△"=>"M10,2 L18,17 H2 Z",
            "↑"=>"M4,17 V8 L10,2 L16,8 V17 Z M7.5,11 L10,8.5 L12.5,11",
            "↓"=>"M4,3 V12 L10,18 L16,12 V3 Z M7.5,9 L10,11.5 L12.5,9",
            "←"=>"M17,4 H8 L2,10 L8,16 H17 Z M11,7.5 L8.5,10 L11,12.5",
            "→"=>"M3,4 H12 L18,10 L12,16 H3 Z M9,7.5 L11.5,10 L9,12.5",
            "静音键" or "Mute"=>"M4,9 Q4,16 10,16 H12 M10,16 V19 M7,6 V5 A3,3 0 0 1 13,5 V9 M2,2 L18,18",
            "触板左按" or "Pad Left"=>"M1,4 H19 L17,16 H3 Z M6,7 V13",
            "触板右按" or "Pad Right"=>"M1,4 H19 L17,16 H3 Z M14,7 V13",
            "触板按下" or "Touchpad"=>"M1,4 H19 L17,16 H3 Z M8,10 H12",
            "创建" or "Create"=>"M10,2 V11 M2,6 L6,12 M18,6 L14,12",
            "选项" or "Options"=>"M3,5 H17 M3,10 H17 M3,15 H17",
            "无长按" or "No Hold"=>"M5,5 A7,7 0 1 0 16,6 M10,1 V3 M10,7 V11 L13,13 M2,2 L18,18",
            "关闭组合层" or "Layer Off"=>"M2,7 L10,2 L18,7 L10,12 Z M2,12 L10,17 L18,12 M2,2 L18,18",
            "沿用普通" or "Inherit"=>"M3,9 H13 A4,4 0 0 1 13,17 H9 M8,4 L3,9 L8,14",
            _=>circle+" M5,15 L15,5"
        };

        uint rgb=name.Split(' ')[0] switch {
            "□"=>0xe163a9,"×" or "X"=>0x428cee,"○" or "B"=>0xf05c5c,
            "△" or "A"=>0x15ab87,"Y"=>0xd79b15,_=>0u
        };
        if(rgb!=0)Color=new SolidColorBrush(Windows.UI.Color.FromArgb(255,(byte)(rgb>>16),(byte)(rgb>>8),(byte)rgb));
    }
    // These codepoints are documented in Microsoft's Segoe Fluent Icons table.
    // Use the installed Windows font; no vendor font or logo is embedded here.
    internal string? SystemGlyph=>Name switch {
        "A"=>"\uF093","B"=>"\uF094","X"=>"\uF096","Y"=>"\uF095",
        "Back"=>"\uEECA","Start"=>"\uEDE3",
        "↑" or "↓" or "←" or "→"=>"\uF10E",
        "LS"=>"\uF108","RS"=>"\uF109","LT"=>"\uF10A","RT"=>"\uF10B",
        "LB"=>"\uF10C","RB"=>"\uF10D",_=>null
    };
    // Use the actual path bounds so asymmetric symbols also sit on the tile centre.
    internal Canvas Icon(bool xbox=false){
        var canvas=new Canvas{Width=22,Height=22,IsHitTestVisible=false};
        bool direction=SystemGlyph=="\uF10E";
        if((!direction || xbox) && SystemGlyph is string glyph){
            var icon=new FontIcon{Glyph=glyph,FontFamily=new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize=21,Width=22,Height=22,IsTextScaleFactorEnabled=false,MirroredWhenRightToLeft=false};
            if(Color!=null)icon.Foreground=Color;
            canvas.Children.Add(icon);
            if(direction){
                var cue=new Border{Width=5,Height=5,CornerRadius=new(1)};
                void PaintDirection()=>cue.Background=new SolidColorBrush(canvas.ActualTheme==ElementTheme.Dark?Microsoft.UI.Colors.White:Microsoft.UI.Colors.Black);
                canvas.ActualThemeChanged+=(_,_)=>PaintDirection();PaintDirection();
                Canvas.SetLeft(cue,Name=="←"?3:Name=="→"?14:8.5);
                Canvas.SetTop(cue,Name=="↑"?3:Name=="↓"?14:8.5);
                canvas.Children.Add(cue);
            }
            return canvas;
        }
        string? marking=Name switch{
            "L1" or "L2" or "R1" or "R2" or "L3" or "R3" or "PS"=>Name,
            "Share"=>"SHARE","Options"=>"OPTIONS","Guide"=>"XB","Fn 左" or "Fn 右" or "Fn L" or "Fn R"=>"Fn",
            "左背键"=>"L背","右背键"=>"R背","L Paddle"=>"LP","R Paddle"=>"RP",_=>null
        };
        if(marking!=null){
            bool paddle=Name is "左背键" or "右背键" or "L Paddle" or "R Paddle";
            bool leftPaddle=Name is "左背键" or "L Paddle";
            bool rightPaddle=Name is "右背键" or "R Paddle";
            var text=new TextBlock{Text=marking,FontFamily=new FontFamily(paddle?"Segoe UI, Microsoft YaHei UI":"Segoe UI"),
                FontWeight=Microsoft.UI.Text.FontWeights.SemiBold,
                FontSize=marking=="OPTIONS"?6.5:marking=="SHARE"?8:paddle?9:10,TextAlignment=TextAlignment.Center,
                VerticalAlignment=VerticalAlignment.Center,IsTextScaleFactorEnabled=false};
            var cap=new Border{Child=text,Width=marking is "SHARE" or "OPTIONS"?34:paddle?24:22,Height=Name.EndsWith("3") || Name=="Guide"?22:17,
                CornerRadius=Name.EndsWith("3") || Name=="Guide"?new(11):Name.EndsWith("2")?new(8,8,4,4):leftPaddle?new(7,4,4,9):rightPaddle?new(4,7,9,4):new(5),
                BorderThickness=new(1.35),Margin=new(0)};
            void Tint()=>cap.BorderBrush=new SolidColorBrush(canvas.ActualTheme==ElementTheme.Dark?Microsoft.UI.Colors.White:Microsoft.UI.Colors.Black);
            canvas.ActualThemeChanged+=(_,_)=>Tint();Tint();
            Canvas.SetLeft(cap,(22-cap.Width)/2);Canvas.SetTop(cap,(22-cap.Height)/2);
            canvas.Children.Add(cap);
            if(Name.StartsWith("Fn ")){
                var indicator=new Border{Width=8,Height=2,CornerRadius=new(1),Background=cap.BorderBrush};
                canvas.ActualThemeChanged+=(_,_)=>indicator.Background=cap.BorderBrush;
                Canvas.SetLeft(indicator,(Name.EndsWith("左") || Name.EndsWith(" L"))?1:13);Canvas.SetTop(indicator,21);
                canvas.Children.Add(indicator);
            }
            return canvas;
        }
        var shape=CreatePath();
        var bounds=shape.Data.Bounds;
        Canvas.SetLeft(shape,11-bounds.X-bounds.Width/2);
        Canvas.SetTop(shape,11-bounds.Y-bounds.Height/2);
        canvas.Children.Add(shape);
        void Paint()=>shape.Stroke=Color??new SolidColorBrush(canvas.ActualTheme==ElementTheme.Dark?Microsoft.UI.Colors.White:Microsoft.UI.Colors.Black);
        canvas.ActualThemeChanged+=(_,_)=>Paint();
        Paint();
        return canvas;
    }
    public override string ToString()=>Name;
}

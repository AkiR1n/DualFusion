using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace DualFusion;

public sealed partial class Dashboard
{
    internal AxisPreview? AxisView;
    void AddPreview(Profile p, OutputMode? modeOverride = null){
        AxisView=new AxisPreview(p,()=>app.Triggers,modeOverride);
        Page.Children.Add(new Border{Style=(Style)Resources["Card"],Child=AxisView});
    }
}

// Display the profile's transfer function, stick swap, right-Y flip, and trigger resistance.
// Only the live markers move when a report arrives. Rebuild curves on edits.
internal sealed partial class AxisPreview : StackPanel
{
    readonly Profile profile;
    readonly Func<TriggerPair?>? triggerSource;
    readonly Brush ink;
    readonly Brush[] colors;
    readonly SolidColorBrush purpleResist=new(),purpleEdge=new(),amberResist=new(),amberEdge=new();
    readonly Ellipse[] zones=new Ellipse[2],outers=new Ellipse[2],raw=new Ellipse[2],mapped=new Ellipse[2],markers=new Ellipse[2];
    readonly Polyline[] curves=new Polyline[2];
    readonly TextBlock[] values=new TextBlock[2],travel=new TextBlock[2];
    readonly Grid[] tracks=new Grid[2];
    readonly Border[] bars=new Border[2],limits=new Border[2],ticks=new Border[2],resistance=new Border[2];
    readonly TextBlock legend=new(){FontSize=12,Opacity=.82,TextWrapping=TextWrapping.Wrap};
    Frame? current;
    bool lastSwap,lastFlip;
    TriggerSetting? lastTrigger0,lastTrigger1;
    readonly bool keyboard;
    internal bool Live=>current!=null;
    internal string TriggerReadout(int side)=>travel[side].Text;
    static void At(UIElement element,double x,double y){Canvas.SetLeft(element,x);Canvas.SetTop(element,y);}
    static TextBlock Label(string text)=>new(){Text=text,FontSize=12,HorizontalAlignment=HorizontalAlignment.Center};
    static Line Rule(Canvas c,Brush ink,double x,double y,double a,double b,double opacity=.2){
        var rule=new Line{X1=x,Y1=y,X2=a,Y2=b,Stroke=ink,StrokeThickness=1,Opacity=opacity};
        c.Children.Add(rule);
        return rule;
    }
    static Ellipse Circle(Canvas c,Brush color,double diameter,bool solid,double opacity=1){
        var dot=new Ellipse{Width=diameter,Height=diameter,Opacity=opacity,Stroke=color,
            StrokeThickness=solid?1:1.6,Fill=solid?color:null};
        c.Children.Add(dot);
        return dot;
    }
    internal AxisPreview(Profile p,Func<TriggerPair?>? triggerSource=null,OutputMode? modeOverride=null){
        profile=p;this.triggerSource=triggerSource;keyboard=(modeOverride??p.Mode)==OutputMode.Keyboard;Spacing=6;
        ink=new SolidColorBrush();
        colors=[new SolidColorBrush(),new SolidColorBrush()];
        void Theme(){
            bool dark=ActualTheme==ElementTheme.Dark;
            ((SolidColorBrush)ink).Color=dark?Microsoft.UI.Colors.White:Microsoft.UI.Colors.Black;
            ((SolidColorBrush)colors[0]).Color=dark?Windows.UI.Color.FromArgb(255,99,207,255):Windows.UI.Color.FromArgb(255,0,102,175);
            ((SolidColorBrush)colors[1]).Color=dark?Windows.UI.Color.FromArgb(255,255,187,110):Windows.UI.Color.FromArgb(255,163,74,0);
            purpleResist.Color=dark?Windows.UI.Color.FromArgb(64,179,122,255):Windows.UI.Color.FromArgb(48,114,46,209);
            purpleEdge.Color=dark?Windows.UI.Color.FromArgb(196,209,153,255):Windows.UI.Color.FromArgb(180,114,46,209);
            amberResist.Color=dark?Windows.UI.Color.FromArgb(68,245,158,11):Windows.UI.Color.FromArgb(50,184,100,0);
            amberEdge.Color=dark?Windows.UI.Color.FromArgb(208,255,202,112):Windows.UI.Color.FromArgb(185,184,100,0);
        }
        ActualThemeChanged+=(_,_)=>Theme();Theme();
        if(!keyboard){
            var charts=new Grid{ColumnSpacing=6};
            charts.ColumnDefinitions.Add(new());charts.ColumnDefinitions.Add(new());
            charts.ColumnDefinitions.Add(new(){Width=new(1.35,GridUnitType.Star)});
            charts.RowDefinitions.Add(new(){Height=GridLength.Auto});
            charts.RowDefinitions.Add(new(){Height=GridLength.Auto});
            Children.Add(charts);
            var graph=new Canvas{Width=154,Height=106,HorizontalAlignment=HorizontalAlignment.Center};
            for(int j=0;j<=4;j++){
                Rule(graph,ink,7+j*35,5,7+j*35,101,j==0?.45:.13);
                Rule(graph,ink,7,101-j*24,147,101-j*24,j==0?.45:.13);
            }
            Rule(graph,ink,7,101,147,5,.4).StrokeDashArray=new(){3,3};
            var response=new StackPanel{Spacing=3,Children={Label(L.T("响应曲线","Response Curve")),graph,Label(L.T("横轴输入 · 纵轴输出","X: Input · Y: Output"))}};
            Grid.SetColumn(response,2);charts.Children.Add(response);
            charts.SizeChanged+=(_,e)=>{
                bool narrow=e.NewSize.Width<405;
                charts.ColumnDefinitions[2].Width=narrow?new(0):new(1.35,GridUnitType.Star);
                Grid.SetColumn(response,narrow?0:2);Grid.SetColumnSpan(response,narrow?2:1);
                Grid.SetRow(response,narrow?1:0);
                charts.RowSpacing=narrow?10:0;
            };
            for(int i=0;i<2;i++){
                var pad=new Canvas{Width=106,Height=106,HorizontalAlignment=HorizontalAlignment.Center};
                At(Circle(pad,ink,96,false,.35),5,5);
                Rule(pad,ink,5,53,101,53);Rule(pad,ink,53,5,53,101);
                zones[i]=Circle(pad,colors[i],0,true,.25);
                outers[i]=Circle(pad,colors[i],96,false,.45);
                outers[i].StrokeDashArray=new(){2,2};
                mapped[i]=Circle(pad,colors[i],7,true);
                raw[i]=Circle(pad,ink,12,false,.9);
                var name=Label(i==0?L.T("左摇杆","Left Stick"):L.T("右摇杆","Right Stick"));name.Foreground=colors[i];
                values[i]=Label("");
                var stack=new StackPanel{Spacing=3,Children={name,pad,values[i]}};
                Grid.SetColumn(stack,i);charts.Children.Add(stack);
                curves[i]=new Polyline{Stroke=colors[i],StrokeThickness=2.3,StrokeLineJoin=PenLineJoin.Round};
                if(i==1)curves[i].StrokeDashArray=new(){3,3};
                graph.Children.Add(curves[i]);
            }
            for(int i=0;i<2;i++)markers[i]=Circle(graph,colors[i],i==0?10:6,true);
        }
        for(int i=0;i<2;i++){
            var strip=new Grid{ColumnSpacing=10};
            strip.ColumnDefinitions.Add(new(){Width=new(24)});
            strip.ColumnDefinitions.Add(new());strip.ColumnDefinitions.Add(new(){Width=new(106)});
            var name=Label(i==0?"L2":"R2");name.Foreground=colors[i];
            var track=tracks[i]=new Grid{Height=14,VerticalAlignment=VerticalAlignment.Center};
            track.Children.Add(new Border{Height=6,CornerRadius=new(3),Background=ink,Opacity=.12});
            Border Bar(Brush color,double h,double opacity){
                var b=new Border{Height=h,Background=color,CornerRadius=new(2),Opacity=opacity,HorizontalAlignment=HorizontalAlignment.Left};
                track.Children.Add(b);return b;
            }
            var resist=new Border{
                Height=12,CornerRadius=new(2),BorderThickness=new(1.5,0,0,0),
                HorizontalAlignment=HorizontalAlignment.Left,Visibility=Visibility.Collapsed,
                IsHitTestVisible=false
            };
            track.Children.Add(resist);
            resistance[i]=resist;
            bars[i]=Bar(colors[i],6,.95);
            limits[i]=Bar(colors[i],12,.28);
            ticks[i]=Bar(ink,14,.9);ticks[i].Width=2;
            travel[i]=Label("");travel[i].HorizontalAlignment=HorizontalAlignment.Right;
            Grid.SetColumn(track,1);Grid.SetColumn(travel[i],2);
            strip.Children.Add(name);strip.Children.Add(track);strip.Children.Add(travel[i]);
            Children.Add(strip);
            int side=i;
            track.SizeChanged+=(_,_)=>DrawTrigger(side,track.ActualWidth);
        }
        Children.Add(legend);
        Refresh();
    }
    internal void Refresh(){
        if(!keyboard)for(int i=0;i<2;i++){
            int dead=i==0?profile.Left:profile.Right;
            int outer=i==0?profile.LeftOuter:profile.RightOuter;
            double r=48*dead*.01;
            zones[i].Width=zones[i].Height=r*2;At(zones[i],53-r,53-r);
            double ro=48*Math.Clamp(outer,dead+5,100)*.01;
            outers[i].Width=outers[i].Height=ro*2;At(outers[i],53-ro,53-ro);
            outers[i].Visibility=outer<100?Visibility.Visible:Visibility.Collapsed;
            var points=new PointCollection();
            for(int j=0;j<=100;j++)points.Add(new(7+j*1.4,101-96*Mapper.Response(j*.01,dead,profile.Curve,outer)));
            curves[i].Points=points;
        }
        Draw();
    }
    TriggerSetting? ActiveTrigger(int side){
        var global=triggerSource?.Invoke();
        var pair=global is {Enabled:true,Valid:true}?global
            :profile.TriggerEffects is {Enabled:true,Valid:true}?profile.TriggerEffects
            :profile.Adaptive is {Enabled:true,Valid:true}?profile.Adaptive
            :null;
        if(pair==null)return null;
        var setting=side==0?pair.Left:pair.Right;
        return setting.Style==TriggerStyle.Off?null:setting;
    }
    internal void Render(Frame? sample){
        var t0=ActiveTrigger(0);
        var t1=ActiveTrigger(1);
        bool stateChanged=lastSwap!=profile.Swap || lastFlip!=profile.Flip || lastTrigger0!=t0 || lastTrigger1!=t1;
        if(!stateChanged){
            if(current is Frame a && sample is Frame b && a.LX==b.LX && a.LY==b.LY && a.RX==b.RX && a.RY==b.RY &&
                a.LT==b.LT && a.RT==b.RT && (!keyboard || a.Bits==b.Bits))return;
            if(current==null && sample==null)return;
        }
        current=sample;
        Draw();
    }
    void DrawTrigger(int i,double width){
        var f=current.GetValueOrDefault();
        byte v=i==0?f.LT:f.RT;
        limits[i].Width=width*profile.Trigger/100;
        var activeTrigger=ActiveTrigger(i);
        if(activeTrigger is { } setting && width>0){
            double start,end;
            if(setting.Style==TriggerStyle.Weapon){
                int sz=Math.Clamp(setting.Start/10,2,7);
                int ez=Math.Clamp(sz+2,sz+1,8);
                start=sz/9.0;
                end=Math.Min(1.0,ez/9.0);
            }else if(setting.Style==TriggerStyle.Bow){
                int sz=Math.Clamp(setting.Start/10,0,7);
                int ez=Math.Clamp(sz+4,sz+1,8);
                start=sz/9.0;
                end=Math.Min(1.0,ez/9.0);
            }else{
                start=Math.Clamp(setting.Start,0,90)/100d;
                end=1.0;
            }
            double left=width*start;
            bool amber=setting.Style is TriggerStyle.Pulse or TriggerStyle.Weapon;
            resistance[i].Background=amber?amberResist:purpleResist;
            resistance[i].BorderBrush=amber?amberEdge:purpleEdge;
            resistance[i].Margin=new(left,0,0,0);
            resistance[i].Width=Math.Max(0,width*Math.Max(0,end-start));
            resistance[i].Visibility=Visibility.Visible;
        }else{
            resistance[i].Visibility=Visibility.Collapsed;
        }
        int result=keyboard?(f.Held(14+i) && KeyboardOutput.PastThreshold(v,profile.Trigger)?255:0):Mapper.TriggerValue(v,profile.Trigger);
        bars[i].Width=width*result/255;
        ticks[i].Margin=new(Math.Max(0,width-2)*v/255,0,0,0);
        ticks[i].Visibility=current==null?Visibility.Collapsed:Visibility.Visible;
        travel[i].Text=current==null
            ?(profile.RapidTrigger && !keyboard ? L.F("快触 {0}%","RT {0}%",Math.Max(profile.Trigger,4)) : L.F("死区 {0}%","Deadzone {0}%",profile.Trigger))
            :$"{v/255d:P0} → "+(keyboard?(result>0?L.T("触发","Active"):L.T("松开","Idle")):$"{result/255d:P0}");
    }
    void Draw(){
        var f=current.GetValueOrDefault();
        lastSwap=profile.Swap;
        lastFlip=profile.Flip;
        lastTrigger0=ActiveTrigger(0);
        lastTrigger1=ActiveTrigger(1);
        bool hasResist=lastTrigger0!=null || lastTrigger1!=null;
        legend.Text=current==null
            ?(hasResist?L.T("暂无输入，色块为死区，紫/琥珀段为自适应阻力区。","No input yet. Shaded zone = deadzone; purple/amber = trigger resistance."):L.T("暂无输入，色块表示死区。","No input yet. Shaded zone = deadzone."))
            :keyboard
                ?(hasResist?L.T("竖线表示扳机行程，越过色块后触发；紫/琥珀段为阻力区。","Tick = trigger pull (fires past shaded zone); purple/amber = resistance."):L.T("竖线表示扳机行程，越过色块后触发。","Tick = trigger pull (fires past shaded deadzone)."))
                :(hasResist?L.T("色块为死区，紫/琥珀段为阻力区。空心点为输入，实心点为映射输出。","Shaded = deadzone; purple/amber = resistance. Ring = raw, dot = mapped."):L.T("色块为死区。空心点和竖线为输入，实心点和彩条为处理后的值。","Shaded = deadzone. Ring/tick = raw input; dot/bar = mapped output."));
        for(int i=0;i<2;i++){
            DrawTrigger(i,tracks[i].ActualWidth);
            if(keyboard)continue;
            int dead=i==0?profile.Left:profile.Right;
            int outer=i==0?profile.LeftOuter:profile.RightOuter;
            mapped[i].Visibility=raw[i].Visibility=markers[i].Visibility=current==null?Visibility.Collapsed:Visibility.Visible;
            if(current==null){values[i].Text=outer<100?L.F("死区 {0}%/{1}%","DZ {0}%/{1}%",dead,outer):L.F("死区 {0}%","DZ {0}%",dead);continue;}
            byte rx=i==0?f.LX:f.RX,ry=i==0?f.LY:f.RY;
            int src=profile.Swap?1-i:i;
            int srcDead=src==0?profile.Left:profile.Right;
            int srcOuter=src==0?profile.LeftOuter:profile.RightOuter;
            byte ox=src==0?f.LX:f.RX,oy=src==0?f.LY:f.RY;
            var input=Mapper.Stick(rx,ry,0,100);
            var output=Mapper.Stick(ox,oy,srcDead,profile.Curve,srcOuter);
            if(profile.Flip && i==1)output=(output.x,-output.y);
            var curveOut=profile.Swap?Mapper.Stick(rx,ry,dead,profile.Curve,outer):output;
            double a=Math.Sqrt(input.x*input.x+input.y*input.y);
            double b=Math.Sqrt(output.x*output.x+output.y*output.y);
            double c=Math.Sqrt(curveOut.x*curveOut.x+curveOut.y*curveOut.y);
            At(raw[i],47+48*input.x,47-48*input.y);
            At(mapped[i],49.5+48*output.x,49.5-48*output.y);
            At(markers[i],7+140*a-markers[i].Width/2,101-96*c-markers[i].Width/2);
            values[i].Text=$"{a:P0} → {b:P0}";
        }
    }
}

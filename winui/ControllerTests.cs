using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DualFusion;

public partial class App
{
    static string TriggerFile=>Path.Combine(Settings.Folder,"adaptive-triggers.json");
    internal TriggerPair Triggers {get;private set;}=TriggerPair.Default;
    void LoadTriggers(){
        try{if(File.Exists(TriggerFile))Triggers=TriggerPair.Parse(File.ReadAllText(TriggerFile));}
        catch(Exception e){Log.Write("扳机设置："+e.Message);}
    }
    internal void SetTriggers(TriggerPair pair){
        if(!pair.Valid)throw new InvalidDataException(L.T("扳机设置无效","Invalid trigger settings"));
        if(!Testing){
            Directory.CreateDirectory(Settings.Folder);
            File.WriteAllText(TriggerFile+".tmp",JsonSerializer.Serialize(pair));
            File.Move(TriggerFile+".tmp",TriggerFile,true);
        }
        Triggers=pair;Apply(true);
    }
}

static class SpeakerCheck
{
    internal static byte[] Chime()=>AudioGuard.BuildSpeakerChimePcm();
    internal static string Play()=>AudioGuard.PlaySpeakerChime();
}

public sealed partial class Dashboard
{
    bool testingSound;
    internal ToggleSwitch? AdaptiveSwitch,GlobalOverride;
    internal PageComboBox? TriggerScope;
    internal PageComboBox[] EffectMode=new PageComboBox[2];
    DispatcherQueueTimer? triggerDebounce;
    Action? pendingTriggerCommit;
    internal void FlushPendingTriggerCommit()
    {
        if (pendingTriggerCommit == null) return;
        triggerDebounce?.Stop();
        var commit = pendingTriggerCommit;
        pendingTriggerCommit = null;
        commit();
    }

    // Inline controller rumble & speaker test bar embedded inside Lighting & Diagnostics.
    void AddInlineTestBar(Panel host){
        var controls=new Grid{ColumnSpacing=6,RowSpacing=6};
        controls.ColumnDefinitions.Add(new());controls.ColumnDefinitions.Add(new());
        controls.RowDefinitions.Add(new(){Height=GridLength.Auto});controls.RowDefinitions.Add(new(){Height=GridLength.Auto});
        var message=new TextBlock{TextWrapping=TextWrapping.Wrap,Opacity=.66,FontSize=11.5,
            Text=L.T("点按触发 0.35s 震动（按当前强度）或播放 USB 手柄提示音","Trigger a 0.35s rumble pulse or USB speaker chime")};
        var tests=new[]{(L.T("左侧震动","Left Rumble"),0x7500),(L.T("右侧震动","Right Rumble"),0x0075),(L.T("双侧震动","Both Motors"),0x6565)};
        for(int i=0;i<tests.Length;i++){
            var (name,mask)=tests[i];
            var test=new Button{
                Content=name,
                MinHeight=34,
                Padding=new Thickness(8,5,8,5),
                CornerRadius=new CornerRadius(4),
                FontSize=12.5,
                HorizontalAlignment=HorizontalAlignment.Stretch,
                VerticalContentAlignment=VerticalAlignment.Center
            };
            test.Click+=(_,_)=>{
                if(app.engine is not {Current:{Virtual:true,Raw:not null}} engine || app.Paused || !engine.Desired.Virtual){
                    message.Text=L.T("请先连接手柄并切到虚拟输出后再测试震动。","Connect a controller in a virtual mode to test rumble.");return;
                }
                if(engine.Desired.Rumble==0){message.Text=L.T("当前震动强度为 0%，请先在主面板调高震动。","Rumble strength is 0%; raise it on the main panel first.");return;}
                engine.TestRumble(mask);
                app.quickView.Orb.TriggerRumbleShake(320);
                message.Text=name+" · "+engine.Desired.Rumble+"%";
            };
            Grid.SetRow(test,i/2);Grid.SetColumn(test,i%2);
            controls.Children.Add(test);
        }
        var tone=new Button{
            Content=L.T("试听双音","Speaker Chime"),
            MinHeight=34,
            Padding=new Thickness(8,5,8,5),
            CornerRadius=new CornerRadius(4),
            FontSize=12.5,
            HorizontalAlignment=HorizontalAlignment.Stretch,
            VerticalContentAlignment=VerticalAlignment.Center
        };
        tone.Click+=async (_,_)=>{
            if(testingSound || App.Testing)return;
            testingSound=true;tone.IsEnabled=false;message.Text=L.T("正在播放…","Playing…");
            try{message.Text=await Task.Run(AudioGuard.PlaySpeakerChime);}
            catch(Exception ex){message.Text=L.T("试听失败 · ","Chime failed · ")+ex.Message;}
            finally{testingSound=false;tone.IsEnabled=true;}
        };
        Grid.SetRow(tone,1);Grid.SetColumn(tone,1);
        controls.Children.Add(tone);
        host.Children.Add(controls);
        host.Children.Add(message);
    }

    // Instant 220ms debounced adaptive triggers rendered inside a single flat Win11 card.
    void AdaptiveControls(Panel container,Profile profile){
        var scope=TriggerScope=new PageComboBox{ItemsSource=new[]{L.T("当前方案","Current Profile"),L.T("全局覆盖","Global Override")},
            SelectedIndex=app.Triggers.Enabled?1:0,Width=140,HorizontalAlignment=HorizontalAlignment.Right};
        container.Children.Add(MakeInlineRow("\uE7FC",L.T("生效范围","Scope"),L.T("起点每档 10%，阻力 8 级","10% start steps · 8 force levels"),scope,compact:true));
        var host=new StackPanel{Spacing=8};
        container.Children.Add(host);
        void Show(){
            host.Children.Clear();
            bool global=scope.SelectedIndex==1;
            var pair=global?app.Triggers:profile.TriggerEffects??TriggerPair.Default;
            if(!global && app.Triggers.Enabled)Hint(host,L.T("全局覆盖已开启，关闭后当前方案的扳机设置才会生效。","Global Override is on; turn it off for per-profile triggers."));
            GlobalOverride=null;
            if(global){
                GlobalOverride=new ToggleSwitch{IsOn=pair.Enabled,OnContent="",OffContent="",MinWidth=0,Width=40,HorizontalAlignment=HorizontalAlignment.Right};
                Describe(GlobalOverride,L.T("覆盖所有方案","Override all profiles"));
                host.Children.Add(MakeInlineRow(null,L.T("覆盖所有方案","Override all profiles"),L.T("独立即时保存","Saves immediately"),GlobalOverride,compact:true));
            }
            Effects(host,profile,global,pair,GlobalOverride);
        }
        scope.SelectionChanged+=(_,_)=>Show();
        Show();
        if(!profile.Virtual)
            Hint(container,L.T("切到虚拟手柄后，自适应扳机设置才会生效。","Switch to a virtual controller mode for adaptive triggers."));
    }

    void Effects(StackPanel host,Profile profile,bool global,TriggerPair initial,ToggleSwitch? enabled){
        var options=new StackPanel{Spacing=8};
        host.Children.Add(options);
        string syncLabel=L.T("两侧同步自适应扳机","Sync L2 & R2 triggers");
        var sync=AdaptiveSwitch=new ToggleSwitch{IsOn=initial.Synchronized || (!global && !initial.Enabled),OnContent="",OffContent="",MinWidth=0,Width=40,HorizontalAlignment=HorizontalAlignment.Right};
        Describe(sync,syncLabel);
        Row(options,syncLabel,180,sync);
        var sides=new Grid{ColumnSpacing=16};
        sides.ColumnDefinitions.Add(new());sides.ColumnDefinitions.Add(new());
        var sideHost=new ContentControl{Content=sides,HorizontalContentAlignment=HorizontalAlignment.Stretch};
        options.Children.Add(sideHost);
        var state=new TextBlock{FontSize=12,Opacity=.76,Text=initial.Enabled?L.T("即时同步已就绪","Ready"):L.T("已关闭","Off")};
        options.Children.Add(state);

        bool legacy=!global && !initial.Enabled && profile.Resistance>0;
        var values=new[]{initial.Left,initial.Right};
        if(legacy)values[0]=values[1]=new(TriggerStyle.Constant,20,profile.Resistance*25);
        bool restoring=false;

        void Commit(bool enableFlag){
            var right=sync.IsOn?values[0]:values[1];
            bool anyStyle=values[0].Style!=TriggerStyle.Off || right.Style!=TriggerStyle.Off;
            var pair=new TriggerPair(global?enableFlag:anyStyle,values[0],right){Synchronized=sync.IsOn};
            try{
                if(global){
                    app.SetTriggers(pair);
                    state.Text=pair.Enabled?L.T("全局覆盖已保存","Global override saved"):L.T("已关闭","Off");
                }else{
                    profile.Resistance=0;
                    profile.TriggerEffects=pair;
                    MarkDraftDirty();
                    state.Text=pair.Enabled?(app.Triggers.Enabled?L.T("待保存（当前被全局覆盖）","Unsaved (global override active)"):L.T("已修改，点击「保存」生效","Modified — click Save")):L.T("已关闭（待保存）","Off (unsaved)");
                }
                initial=pair;
                AxisView?.Refresh();
            }catch(Exception e){
                if(enabled!=null){restoring=true;enabled.IsOn=initial.Enabled;restoring=false;}
                state.Text=L.T("保存失败","Save failed");Log.Write(e.Message);
            }
        }

        void ScheduleCommit(){
            if(!global){
                Commit(true);
                return;
            }
            state.Text=L.T("正在保存全局覆盖…","Saving global override…");
            pendingTriggerCommit=()=>Commit(enabled?.IsOn??true);
            triggerDebounce?.Stop();
            triggerDebounce=DispatcherQueue.CreateTimer();
            triggerDebounce.Interval=TimeSpan.FromMilliseconds(220);
            triggerDebounce.IsRepeating=false;
            triggerDebounce.Tick+=(_,_)=>FlushPendingTriggerCommit();
            triggerDebounce.Start();
        }

        void Visible()=>options.Visibility=enabled?.IsOn==false?Visibility.Collapsed:Visibility.Visible;
        if(enabled!=null)enabled.Toggled+=(_,_)=>{
            Visible();
            if(restoring)return;
            pendingTriggerCommit=null;
            triggerDebounce?.Stop();
            Commit(enabled.IsOn);
        };
        Visible();

        void Side(int i,string label){
            var panel=new StackPanel{Spacing=4};
            Grid.SetColumn(panel,i);sides.Children.Add(panel);
            Header(panel,label);
            var choice=EffectMode[i]=new PageComboBox{ItemsSource=new[]{L.T("关闭","Off"),L.T("固定阻力","Constant"),L.T("渐进阻力","Progressive"),L.T("脉冲振动","Pulse")},
                SelectedIndex=(int)values[i].Style,HorizontalAlignment=HorizontalAlignment.Stretch};
            Describe(choice,label+L.T("效果"," effect"));panel.Children.Add(choice);
            var parameters=new StackPanel{Spacing=2};
            var parameterHost=new ContentControl{Content=parameters,HorizontalContentAlignment=HorizontalAlignment.Stretch};
            panel.Children.Add(parameterHost);
            Grid Range(string name,int min,int max,int step,int value,string unit,Action<int> change){
                var slider=new PageSlider{Minimum=min,Maximum=max,StepFrequency=step,Value=value};
                Describe(slider,label+" "+name);
                var row=Row(parameters,name,L.IsEnglish?52:38,slider);
                var number=new TextBlock{Text=value+unit,HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Center};
                row.ColumnDefinitions.Add(new(){Width=new(44)});Grid.SetColumn(number,2);row.Children.Add(number);
                slider.ValueChanged+=(_,e)=>{int n=(int)e.NewValue;number.Text=n+unit;change(n);ScheduleCommit();};
                return row;
            }
            Range(L.T("起点","Start"),0,90,10,values[i].Start,"%",n=>values[i]=values[i] with{Start=n});
            Range(L.T("强度","Force"),1,100,1,values[i].Strength,"%",n=>values[i]=values[i] with{Strength=n});
            var rate=Range(L.T("频率","Freq"),1,40,1,values[i].Frequency," Hz",n=>values[i]=values[i] with{Frequency=n});
            void SyncSide(){
                parameterHost.IsEnabled=choice.SelectedIndex>0;
                rate.Visibility=choice.SelectedIndex==3?Visibility.Visible:Visibility.Collapsed;
            }
            choice.SelectionChanged+=(_,_)=>{
                if(choice.SelectedIndex<0)return;
                values[i]=values[i] with{Style=(TriggerStyle)choice.SelectedIndex};
                SyncSide();ScheduleCommit();
            };
            SyncSide();
        }
        Side(0,L.T("L2  左扳机","L2 Trigger"));Side(1,L.T("R2  右扳机","R2 Trigger"));
        void Layout(){
            var first=(StackPanel)sides.Children[0];
            ((TextBlock)first.Children[0]).Text=sync.IsOn?"L2 + R2":L.T("L2  左扳机","L2 Trigger");
            Describe(EffectMode[0],sync.IsOn?L.T("L2 和 R2 效果","L2 & R2 effect"):L.T("L2 左扳机效果","L2 trigger effect"));
            Grid.SetColumnSpan(first,sync.IsOn?2:1);
            sides.Children[1].Visibility=sync.IsOn?Visibility.Collapsed:Visibility.Visible;
        }
        sync.Toggled+=(_,_)=>{Layout();ScheduleCommit();};
        Layout();
    }
}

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
            File.WriteAllText(TriggerFile+".tmp",JsonSerializer.Serialize(pair,CoreJsonContext.Default.TriggerPair));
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

    // Instant 220ms debounced adaptive triggers rendered inside a single flat Win11 card.
    void AdaptiveControls(Panel container,Profile profile,bool includeScopeIcon=true){
        var scope=TriggerScope=new PageComboBox{ItemsSource=new[]{L.T("当前方案","Current Profile"),L.T("全局覆盖","Global Override")},
            SelectedIndex=app.Triggers.Enabled?1:0,Width=140,HorizontalAlignment=HorizontalAlignment.Right};
        container.Children.Add(MakeInlineRow(includeScopeIcon?"\uE7FC":null,L.T("生效范围","Scope"),L.T("起点每档 10%，阻力 8 级","10% start steps · 8 force levels"),scope,compact:true));
        var host=new StackPanel{Spacing=8,Margin=includeScopeIcon?new Thickness(RowIconIndent,0,0,0):new Thickness(0)};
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
        if(!profile.VirtualFor(app.CurrentTransportIsBt))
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
                    // Only after global persistence succeeds, sync an unsaved DS5 override toggle so it takes effect immediately.
                    if(pair.Enabled && profile.OverrideNativeTriggers && !Edited.OverrideNativeTriggers){
                        Edited.OverrideNativeTriggers=true;
                        app.Draft.Baseline.OverrideNativeTriggers=true;
                        app.Change();
                    }
                    state.Text=pair.Enabled?L.T("全局覆盖已保存并生效","Global override active"):L.T("已关闭","Off");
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

        var sideUpdaters=new Action<TriggerSetting>[2];
        var presetRow=new StackPanel{Orientation=Orientation.Horizontal,Spacing=6,Margin=new Thickness(0,0,0,2)};
        void AddPreset(string text,TriggerSetting preset){
            var b=new Button{Content=text,Height=24,Padding=new Thickness(8,0,8,0),CornerRadius=new CornerRadius(4),FontSize=11.5};
            b.Click+=(_,_)=>{
                values[0]=preset;
                values[1]=preset;
                sideUpdaters[0]?.Invoke(preset);
                sideUpdaters[1]?.Invoke(preset);
                if(global && enabled!=null){
                    bool wantOn=preset.Style!=TriggerStyle.Off;
                    if(enabled.IsOn!=wantOn)enabled.IsOn=wantOn;
                    else Commit(wantOn);
                }else{
                    Commit(true);
                }
            };
            presetRow.Children.Add(b);
        }
        AddPreset(L.T("关闭","Off"),new(TriggerStyle.Off,20,35,15));
        AddPreset(L.T("轻阻尼","Light"),new(TriggerStyle.Constant,10,35,15));
        AddPreset(L.T("重阻尼","Heavy"),new(TriggerStyle.Constant,10,80,15));
        AddPreset(L.T("枪械击发","Weapon"),new(TriggerStyle.Weapon,20,75,15));
        AddPreset(L.T("弓弦","Bow"),new(TriggerStyle.Bow,10,75,15));
        AddPreset(L.T("脉冲","Pulse"),new(TriggerStyle.Pulse,20,65,20));
        options.Children.Insert(0,presetRow);

        void Side(int i,string label){
            var panel=new StackPanel{Spacing=4};
            Grid.SetColumn(panel,i);sides.Children.Add(panel);
            Header(panel,label);
            var choice=EffectMode[i]=new PageComboBox{ItemsSource=new[]{L.T("关闭","Off"),L.T("固定阻力","Constant"),L.T("渐进阻力","Progressive"),L.T("脉冲振动","Pulse"),L.T("枪械击发","Weapon"),L.T("弓弦回弹","Bow")},
                SelectedIndex=(int)values[i].Style,HorizontalAlignment=HorizontalAlignment.Stretch};
            Describe(choice,label+L.T("效果"," effect"));panel.Children.Add(choice);
            var parameters=new StackPanel{Spacing=2};
            var parameterHost=new ContentControl{Content=parameters,HorizontalContentAlignment=HorizontalAlignment.Stretch};
            panel.Children.Add(parameterHost);
            bool applyingPreset=false;
            (Grid Row,PageSlider Slider,TextBlock Num,string Unit) Range(string name,int min,int max,int step,int value,string unit,Action<int> change){
                var slider=new PageSlider{Minimum=min,Maximum=max,StepFrequency=step,Value=value};
                Describe(slider,label+" "+name);
                var row=Row(parameters,name,L.IsEnglish?52:38,slider);
                var number=new TextBlock{Text=value+unit,HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Center};
                row.ColumnDefinitions.Add(new(){Width=new(44)});Grid.SetColumn(number,2);row.Children.Add(number);
                slider.ValueChanged+=(_,e)=>{int n=(int)e.NewValue;number.Text=n+unit;if(applyingPreset)return;change(n);ScheduleCommit();};
                return (row,slider,number,unit);
            }
            var startCtrl=Range(L.T("起点","Start"),0,90,10,values[i].Start,"%",n=>values[i]=values[i] with{Start=n});
            var forceCtrl=Range(L.T("强度","Force"),1,100,1,values[i].Strength,"%",n=>values[i]=values[i] with{Strength=n});
            var rateCtrl=Range(L.T("频率","Freq"),1,40,1,values[i].Frequency," Hz",n=>values[i]=values[i] with{Frequency=n});
            void SyncSide(){
                parameterHost.IsEnabled=choice.SelectedIndex>0;
                rateCtrl.Row.Visibility=choice.SelectedIndex==(int)TriggerStyle.Pulse?Visibility.Visible:Visibility.Collapsed;
            }
            sideUpdaters[i]=s=>{
                applyingPreset=true;
                choice.SelectedIndex=(int)s.Style;
                startCtrl.Slider.Value=s.Start;startCtrl.Num.Text=s.Start+startCtrl.Unit;
                forceCtrl.Slider.Value=s.Strength;forceCtrl.Num.Text=s.Strength+forceCtrl.Unit;
                rateCtrl.Slider.Value=s.Frequency;rateCtrl.Num.Text=s.Frequency+rateCtrl.Unit;
                applyingPreset=false;
                SyncSide();
            };
            choice.SelectionChanged+=(_,_)=>{
                if(applyingPreset || choice.SelectedIndex<0)return;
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

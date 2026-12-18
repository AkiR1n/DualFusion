using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DualFusion;

public sealed partial class OperationLog : UserControl
{
    long revision=-1;
    internal bool Aligned=>LeftRows.ActualWidth>0 && Math.Abs(LeftRows.ActualWidth-RightRows.ActualWidth)<1 &&
        LeftRows.ActualHeight==RightRows.ActualHeight && Arrows.ActualHeight==LeftRows.ActualHeight && Times.ActualHeight==LeftRows.ActualHeight && LatestArrow=="→";
    internal string LatestTime=>((TextBlock)Times.Children[newest]).Text;
    int newest;
    internal string LatestArrow=>((TextBlock)Arrows.Children[newest]).Text;
    internal string Latest(bool output)=>((TextBlock)(output?RightRows:LeftRows).Children[newest]).Text;
    public OperationLog(){InitializeComponent();ApplyLanguage();}
    internal void ApplyLanguage(){
        ColRaw.Text=L.T("原始输入","Raw Input");
        ColOut.Text=L.T("实际输出","Output");
        ColTime.Text=L.T("输出时间","Time");
    }
    internal void Setup(){
        foreach(var panel in new[]{LeftRows,Arrows,RightRows,Times})
            for(int i=0;i<6;i++)
                panel.Children.Add(new TextBlock{FontSize=panel==Times?12:13,Height=RowHeight,TextTrimming=TextTrimming.CharacterEllipsis});
    }
    internal const int RowHeight=21;
    internal double RowsHeight=>LeftRows.ActualHeight;
    internal int RowLimit {get;private set;}=6;
    internal void Fit(int limit,InputEvents events){
        if(limit==RowLimit)return;
        RowLimit=limit;
        foreach(var panel in new[]{LeftRows,Arrows,RightRows,Times})
            for(int i=0;i<panel.Children.Count;i++)
                panel.Children[i].Visibility=i<limit?Visibility.Visible:Visibility.Collapsed;
        revision=-1;
        Refresh(events);
    }
    internal void Render(InputEvents events,Status status){
        if(events.Entries.Count==0)Empty.Text=!status.Connected?L.T("等待连接手柄","Waiting for controller"):status.Released?L.T("原生直连（未记录按键）","Direct (not capturing)"):status.Raw==null?L.T("等待手柄连接","Connecting…"):L.T("等待手柄输入","Waiting for input");
        Refresh(events);
    }
    void Refresh(InputEvents events){
        var entries=events.Entries;
        if(revision==events.Revision)return;
        revision=events.Revision;
        bool empty=entries.Count==0;
        Empty.Visibility=empty?Visibility.Visible:Visibility.Collapsed;
        int n=RowLimit;
        int start=Math.Max(0,entries.Count-n);
        newest=Math.Max(0,entries.Count-start-1);
        for(int i=0;i<n;i++){
            int index=start+i;
            var entry=index<entries.Count?entries[index]:null;
            void Set(StackPanel panel,string? value){
                var cell=(TextBlock)panel.Children[i];
                // Keep the full key labels in the detailed log and exported data.
                cell.Text=value?.Contains(" 松开 ")==true || value?.Contains(" up ")==true
                    ? value.Replace("× 叉","×").Replace("○ 圆圈","○").Replace("□ 方块","□").Replace("△ 三角","△")
                           .Replace("× Cross","×").Replace("○ Circle","○").Replace("□ Square","□").Replace("△ Triangle","△")
                           .Replace("触控板","触板").Replace("Touchpad","Pad").Replace(" ms","ms")
                    : value??"";
                cell.Opacity=value=="—"?.46:index==entries.Count-1?1:.81;
            }
            Set(LeftRows,entry?.Raw);Set(Arrows,entry==null?"":"→");Set(RightRows,entry?.Mapped);Set(Times,entry?.Time);
        }
    }
}

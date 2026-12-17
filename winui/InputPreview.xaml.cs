using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DualFusion;

public sealed partial class InputPreview : UserControl
{
    internal readonly InputEvents Events;
    internal List<InputEntry> Entries=>Events.Entries;
    long revision=-1;
    InputEntry? tail;
    internal bool HasVisibleRows=>Rows.Children.Count>0 && Rows.Children[0] is Grid g &&
        g.Children[1] is TextBlock {ActualWidth:>0,ActualHeight:>0} &&
        g.Children[2] is TextBlock {Text:"→",ActualWidth:>0} && g.Children[3] is TextBlock {ActualWidth:>0,ActualHeight:>0};
    internal string LastVisible=>((TextBlock)((Grid)Rows.Children.Last()).Children[1]).Text;
    internal int CreatedRows {get;private set;}
    static readonly FontFamily ClockFont=new("Consolas");
    Grid Line(){
        CreatedRows++;
        var row=new Grid{MinHeight=26};
        row.ColumnDefinitions.Add(new());
        row.ColumnDefinitions.Add(new(){Width=new(24)});
        row.ColumnDefinitions.Add(new());
        row.ColumnDefinitions.Add(new(){Width=new(68)});
        var time=new TextBlock{FontFamily=ClockFont,FontSize=11.5,Opacity=.72,VerticalAlignment=VerticalAlignment.Center};
        Grid.SetColumn(time,3);row.Children.Add(time);
        void Cell(int column,string value){
            var block=new TextBlock{Text=value,FontSize=12,TextWrapping=TextWrapping.Wrap,Margin=new(0,2,8,2),
                Opacity=value=="—"?.5:1,VerticalAlignment=VerticalAlignment.Center};
            Grid.SetColumn(block,column-1);row.Children.Add(block);
        }
        Cell(1,"");Cell(2,"→");Cell(3,"");
        return row;
    }
    static void Fill(Grid row,InputEntry item){
        ((TextBlock)row.Children[0]).Text=item.Time;
        void Set(int column,string value){
            var cell=(TextBlock)row.Children[column];
            cell.Text=value;cell.Opacity=value=="—"?.5:1;
        }
        Set(1,item.Raw);Set(3,item.Mapped);
    }
    internal InputPreview(InputEvents events){
        Events=events;
        InitializeComponent();
        Rows.SizeChanged+=(_,_)=>{if(Freeze.IsChecked!=true)History.ChangeView(null,History.ScrollableHeight,null,true);};
        Freeze.Click+=(_,_)=>{Freeze.Content=Freeze.IsChecked==true?"继续":"暂停";Drain();};
        Clear.Click+=(_,_)=>ClearLog();
    }
    internal void ClearLog(){
        Events.Clear();tail=null;Rows.Children.Clear();Empty.Visibility=Visibility.Visible;
        Summary.Text="最多显示 500 条，关闭所有面板后清空。";
    }
    internal void ApplyLook(Appearance a,bool dark,ImageSource? image,FontFamily family,Brush brush){
        FontFamily=family;Card.Background=GlassBackdrop.CardFill(dark,a.Glass);Card.BorderBrush=GlassBackdrop.CardStroke(dark);
    }
    internal void Drain(){
        Events.Drain();
        if(Freeze.IsChecked==true || revision==Events.Revision)return;
        revision=Events.Revision;
        int start=tail==null?0:Entries.FindLastIndex(e=>ReferenceEquals(e,tail))+1;
        // Recycle expired rows, including whole batches after resuming a paused view.
        int expired=Rows.Children.Count-start;
        for(int i=start;i<Entries.Count;i++){
            Grid row;
            if(expired>0){
                row=(Grid)Rows.Children[0];
                Rows.Children.RemoveAt(0);expired--;
            }else row=Line();
            Fill(row,Entries[i]);
            Rows.Children.Add(row);
        }
        while(expired-- > 0)Rows.Children.RemoveAt(0);
        tail=Entries.Count==0?null:Entries[^1];
        Empty.Visibility=tail==null?Visibility.Visible:Visibility.Collapsed;
        Summary.Text=$"{Entries.Count} / 500 条    — 表示无变化。输出时间以软件提交为准。";
        DispatcherQueue.TryEnqueue(()=>{if(Freeze.IsChecked!=true)History.ChangeView(null,History.ScrollableHeight,null,true);});
    }
}

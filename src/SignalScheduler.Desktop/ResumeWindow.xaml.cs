using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using SignalScheduler.Shared;

namespace SignalScheduler.Desktop;

public partial class ResumeWindow : Window
{
    readonly ResumePreview _original;
    ResumePreview _page;
    string? _decision;
    bool _loading;
    internal ResumeChoice? Choice {get;private set;}

    internal ResumeWindow(ResumePreview snapshot)
    {
        InitializeComponent();
        _original=_page=snapshot;
        var work=SystemParameters.WorkArea;
        Width=Math.Min(Width,work.Width-22);
        Height=Math.Min(Height,work.Height-25);
        TitleLine.Text=$"核对第 {snapshot.Focus+1} 条   ·   {snapshot.Group}";
        TitleLine.ToolTip=TitleLine.Text;
        MetaLine.Text=$"{snapshot.Script}   /   共 {snapshot.Total} 条    ·    按任务启动时的消息和账号核对";
        MetaLine.ToolTip=MetaLine.Text;
        Reason.Text=snapshot.Reason;
        Question.Text=snapshot.Confirmed?"此条已有发送回执，请核对后完成。":$"第 {snapshot.Focus+1} 条在 Signal 中发出了吗？";
        Unsent.IsEnabled=!snapshot.Confirmed;
        SizeChanged+=(_,_)=>{
            var compact=ActualHeight<590;
            ReviewBody.Margin=compact?new Thickness(14,8,14,8):new Thickness(20,16,20,16);
            FullText.MaxHeight=compact?42:62;
            ReasonScroll.MaxHeight=compact?34:47;
            ContextRows.RowHeight=compact?30:34;
            ContextRows.ColumnHeaderHeight=compact?29:33;
        };
        ContextRows.SizeChanged+=(_,_)=>RevealSelection();
        Display(snapshot,snapshot.Focus);
    }

    void Display(ResumePreview snapshot,int index)
    {
        _page=snapshot;
        Prev.IsEnabled=snapshot.Lines[0].Index>0;
        Next.IsEnabled=snapshot.Lines[^1].Index<snapshot.Total-1;
        ContextRows.ItemsSource=snapshot.Lines;
        ContextRows.SelectedItem=snapshot.Lines.Single(x=>x.Index==index);
        RevealSelection();
        Update();
    }

    // The grid contains at most seven equal-height rows. Center the selected
    // sentence after layout, including after resizing or wrapping long text.
    // Do not move the viewport on ordinary mouse/keyboard selection.
    bool _revealQueued;
    void RevealSelection()
    {
        if(_revealQueued)return;
        _revealQueued=true;
        Dispatcher.InvokeAsync(()=>
        {
            _revealQueued=false;
            var index=ContextRows.SelectedIndex;
            if(!IsVisible || index<0)return;
            DependencyObject? parent=ContextRows.ItemContainerGenerator.ContainerFromIndex(index);
            while(parent!=null && parent!=ContextRows && parent is not ScrollViewer)
                parent=VisualTreeHelper.GetParent(parent);
            if(parent is ScrollViewer viewer && viewer.ViewportHeight>0)
            {
                var center=(index+0.5)*viewer.ExtentHeight/ContextRows.Items.Count;
                viewer.ScrollToVerticalOffset(Math.Max(0,center-viewer.ViewportHeight/2));
            }
            else ContextRows.ScrollIntoView(ContextRows.SelectedItem);
        },DispatcherPriority.Loaded);
    }

    async Task MoveTo(int index)
    {
        if(_loading)return;
        _loading=true;
        Update();
        try
        {
            var view=await RunningTasksWindow.GetPreviewAsync(_original.JobId,index);
            if(!IsVisible)return;
            if(view.Revision!=_original.Revision)
            {
                NoticeWindow.ShowMessage(this,"任务进度发生变化，原核对窗口已过期。请刷新后重试。",
                    "请重新核对",MessageBoxButton.OK,MessageBoxImage.Warning);
                DialogResult=false;
                return;
            }
            Display(view,index);
        }
        catch(Exception ex)
        {
            if(IsVisible)NoticeWindow.ShowMessage(this,ex.Message,"无法读取其他消息",MessageBoxButton.OK,MessageBoxImage.Warning);
        }
        finally{_loading=false;Update();}
    }

    async void Prev_Click(object sender,RoutedEventArgs e)=>await MoveTo(Math.Max(0,_page.Lines[0].Index-4));
    async void Next_Click(object sender,RoutedEventArgs e)=>await MoveTo(Math.Min(_page.Total-1,_page.Lines[^1].Index+4));
    void Focus_Click(object sender,RoutedEventArgs e){if(!_loading)Display(_original,_original.Focus);}
    void SelectLine(object sender,SelectionChangedEventArgs e)=>Update();

    void Update()
    {
        if(Continue is null || _original is null)return;
        var row=ContextRows.SelectedItem as ResumeLine;
        Continue.IsEnabled=!_loading && _decision is not null && row is not null;
        if(row is null)return;
        Identity.Text=$"第 {row.Index+1} 条   ·   {row.Identity}   ·   {row.Status}";
        Identity.ToolTip=Identity.Text;
        FullText.Text=row.Content;
        FullText.ScrollToHome();
        var target=_decision=="seen"?_original.Focus+1:row.Index;
        Continue.Content=_decision is null?"继续":target>=_original.Total?"确认并完成任务":$"从第 {target+1} 条继续";
        Hint.Text=_loading?"正在读取原始剧本…":_decision switch
        {
            "seen"=>target>=_original.Total?"这是最后一句。确认后任务结束，不会重发。":
                $"保留第 {_original.Focus+1} 条的已发记录，按原间隔继续。",
            "retry" when target<_original.Focus=>"所选位置早于中断处，之前发出的内容可能重复。",
            "retry" when target>_original.Focus=>$"将跳过第 {_original.Focus+1} 至 {target} 条。可在上方改选。",
            "retry"=>"已选中断位置。也可以在上表选择其他起点。",
            _=>"请先查看 Signal 群聊。无法确认时请取消，任务会保持暂停。"
        };
        foreach(var b in new[]{Seen,Unsent})
        {
            var selected=(b==Seen?_decision=="seen":_decision=="retry");
            b.Style=(Style)FindResource(selected?"Confirm":"ReadableButtonBase");
            b.Content=(selected?"✓  ":"")+(b==Seen?"已发出":"未发出");
        }
    }

    void Seen_Click(object sender,RoutedEventArgs e)
    {
        if(_loading)return;
        _decision="seen";
        Display(_original,_original.Focus);
    }
    void Unsent_Click(object sender,RoutedEventArgs e)
    {
        if(_loading)return;
        _decision="retry";
        Update();
    }
    void Continue_Click(object sender,RoutedEventArgs e)
    {
        if(_loading || _decision is null || ContextRows.SelectedItem is not ResumeLine row)return;
        var target=_decision=="seen"?_original.Focus+1:row.Index;
        bool changed=_decision=="retry"&&target!=_original.Focus;
        if(changed)
        {
            var warning=target<_original.Focus
                ?$"将从第 {target+1} 条重新开始，第 {target+1} 至 {_original.Focus} 条可能再次发出。原任务将保留在历史记录中，系统使用原剧本和原账号创建接续任务。"
                :$"将跳过第 {_original.Focus+1} 至 {target} 条，直接从第 {target+1} 条开始。跳过的消息会在记录中单独标明。";
            if(NoticeWindow.ShowMessage(this,warning+"\n\n确认对群「"+_original.Group+"」执行此操作吗？",
                "确认更改继续位置",MessageBoxButton.YesNo,MessageBoxImage.Warning)!=MessageBoxResult.Yes)return;
        }
        Choice=new(_original.JobId,_original.Revision,_decision,target,changed);
        DialogResult=true;
    }
}

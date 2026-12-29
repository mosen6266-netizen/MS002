using System.Collections.ObjectModel;
 using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using SignalScheduler.Shared;

namespace SignalScheduler.Desktop;

/// <summary>
/// A dedicated read-mostly monitor. All mutations still go through the
/// existing durable, state-checked batch-control IPC endpoint.
/// </summary>
public partial class RunningTasksWindow : UserControl
{
    // Only the current page is observable by WPF; all historical task rows
    // stay in a plain list, avoiding a full-grid rebuild every two seconds.
    readonly List<BatchJobRow> _jobs=new();
    readonly ObservableCollection<BatchJobRow> _pageRows=new();
    readonly DispatcherTimer _poll=new(){Interval=TimeSpan.FromSeconds(2)};
    readonly DispatcherTimer _clock=new(){Interval=TimeSpan.FromSeconds(1)};
    bool _refreshing;
    bool _readingHealth;
    bool _busy;
    bool _snapshotFresh;
    int _page;
    const int PageSize=10;

    public RunningTasksWindow()
    {
        InitializeComponent();
        MonitorGrid.ItemsSource=_pageRows;
        Loaded+=async (_,_)=>{
            _poll.Start();
            _clock.Start();
            await RefreshAsync();
        };
        Unloaded+=(_,_)=>{_poll.Stop();_clock.Stop();};
        _poll.Tick+=async (_,_)=>{
            if(AutoRefreshCheck.IsChecked==true)await RefreshAsync();
        };
        _clock.Tick+=(_,_)=>{
            // Only visible cells need per-second WPF notifications.
            foreach(var row in _pageRows)row.RefreshCountdown();
            if(_snapshotFresh && _lastSuccessfulRefreshMs>0 &&
               DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()-_lastSuccessfulRefreshMs>15000)
            {
                _snapshotFresh=false;
                StatusText.Text="后台状态超过 15 秒未更新，请刷新确认后再操作任务。";
                UpdateSelection();
            }
        };
    }

    long _lastSuccessfulRefreshMs;

    static T Unwrap<T>(string? raw)
    {
        if(string.IsNullOrWhiteSpace(raw))
            throw new IOException("任务后台未响应，请先核对最新任务状态。");
        using var doc=JsonDocument.Parse(raw);
        if(doc.RootElement.ValueKind!=JsonValueKind.Object ||
           !doc.RootElement.TryGetProperty("Ok",out var ok) ||
           ok.ValueKind!=JsonValueKind.True)
        {
            var error=doc.RootElement.ValueKind==JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("Error",out var message) && message.ValueKind==JsonValueKind.String
                ?message.GetString():null;
            throw new InvalidOperationException(error??"后台拒绝或无法完成任务状态查询。");
        }
        if(!doc.RootElement.TryGetProperty("Data",out var data))
            throw new IOException("后台任务数据不完整。");
        return data.Deserialize<T>()
            ??throw new IOException("后台任务数据为空。");
    }

    string SelectedFilter()=>
        (TaskFilter.SelectedItem as ComboBoxItem)?.Tag as string ?? "active";

    void RebuildPage(string? selectedId=null)
    {
        if(MonitorGrid is null)return;
        var matching=_jobs.Where(x=>LiveTaskMonitor.IsVisible(
            x.Snapshot,SelectedFilter())).ToArray();
        var pages=Math.Max(1,(matching.Length+PageSize-1)/PageSize);
        _page=Math.Clamp(_page,0,pages-1);
        var pageRows=matching.Skip(_page*PageSize).Take(PageSize).ToArray();
        foreach(var row in pageRows)row.RefreshCountdown();
        // Minimal changes: leave existing visual rows in place whenever
        // they still belong to the current page (preserves scroll/focus).
        for(var i=0;i<pageRows.Length;i++)
        {
            if(i<_pageRows.Count && ReferenceEquals(_pageRows[i],pageRows[i]))
                continue;
            var position=_pageRows.IndexOf(pageRows[i]);
            if(position>=0)_pageRows.Move(position,i);
            else _pageRows.Insert(i,pageRows[i]);
        }
        while(_pageRows.Count>pageRows.Length)
            _pageRows.RemoveAt(_pageRows.Count-1);
        JobsPageLabel.Text=$"第 {_page+1} / {pages} 页 · 匹配 {matching.Length} 条 · 每页 10 条";
        PreviousPageButton.IsEnabled=_page>0;
        NextPageButton.IsEnabled=_page<pages-1;
        if(selectedId is not null)
        {
            var selected=pageRows.FirstOrDefault(x=>x.JobId==selectedId);
            if(selected is not null && !ReferenceEquals(MonitorGrid.SelectedItem,selected))
                MonitorGrid.SelectedItem=selected;
        }
        UpdateSelection();
    }

    async Task RefreshAsync()
    {
        if(_refreshing || _busy)return;
        _refreshing=true;
        UpdateSelection();

        try
        {
            var raw=await MainWindow.SendAsync(ControlCommands.BatchMonitor,10000);
            var incoming=Unwrap<List<LiveBatchItem>>(raw);
            var selectedId=(MonitorGrid.SelectedItem as BatchJobRow)?.JobId;
            var previous=_jobs.ToDictionary(x=>x.JobId,StringComparer.Ordinal);
            var ordered=new List<BatchJobRow>(incoming.Count);
            foreach(var item in incoming)
            {
                if(previous.TryGetValue(item.JobId,out var row))row.Update(item);
                else row=new BatchJobRow(item);
                ordered.Add(row);
            }
            _jobs.Clear();
            _jobs.AddRange(ordered);

            _lastSuccessfulRefreshMs=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _snapshotFresh=true;
            var currentCount=_jobs.Count(x=>LiveTaskMonitor.IsCurrent(x.Snapshot));
            AllCountText.Text=$"当前任务：{currentCount}";
            RunningCountText.Text=$"正在运行：{_jobs.Count(x=>x.State=="Running")}";
            PausedCountText.Text=$"暂停：{_jobs.Count(x=>x.State=="Paused")}";
            AttentionCountText.Text=$"需处理：{_jobs.Count(x=>
                LiveTaskMonitor.IsCurrent(x.Snapshot) &&
                LiveTaskMonitor.NeedsAttention(x.Snapshot))}";
            RebuildPage(selectedId);
            _=RefreshReadHealthAsync();
            StatusText.Text=currentCount==0
                ?"没有正在运行或等待处理的任务。已结束任务请进入「历史记录」查看。"
                :"状态读取成功 · 最后更新："+DateTime.Now.ToString("HH:mm:ss")+
                    "。任务中断后可选中该群，点击「手动继续」。";
        }
        catch(Exception)
        {
            _snapshotFresh=false;
            StatusText.Text="刷新任务失败，当前列表可能已过期；操作已禁用，避免根据旧状态误操作。";
        }
        finally
        {
            _refreshing=false;
            UpdateSelection();
        }
    }

    // Read diagnostics can time out independently of a fresh task snapshot.
    async Task RefreshReadHealthAsync()
    {
        if(_readingHealth)return;
        _readingHealth=true;
        try
        {
            var readRaw=await MainWindow.SendAsync(ControlCommands.ReadHealth,5000);
            var health=Unwrap<ReadHealthSnapshot>(readRaw);
            string code=health.LastReceiptRpcCode switch
            {
                "RPC_ACCEPTED"=>"Signal 已接受回执",
                "NO_PENDING_FOR_SPEAKER"=>"本轮账号群组无待处理消息",
                "READ_DISABLED"=>"已读功能已关闭",
                "RPC_INTERNAL_ERROR"=>"Signal RPC 内部错误",
                "RPC_TIMEOUT"=>"Signal RPC 超时",
                "RPC_MISMATCH"=>"RPC 请求回执不匹配",
                "READ_STREAM_UNAVAILABLE"=>"消息接收监听已断开，本轮未能核实已读",
                "READ_QUEUE_INCOMPLETE"=>"待读消息未处理完，本群应暂停",
                "READ_PHASE_TIMEOUT"=>"发言前已读处理超时",
                ""=>"暂无处理记录",
                _=>health.LastReceiptRpcCode
            };
            ReceiptStatusText.Text=$"已读回执诊断（全局最近一次）：{code} · "+
                $"本轮 {health.LastReceiptAccepted}/{health.LastReceiptSelected} 条 RPC 已接受 · "+
                $"待处理 {health.Pending} · 结果不明 {health.Unknown} · "+
                $"最终失败 {health.Failed} · 上次失败原因 {health.LastReceiptFailureCode}";
        }
        catch
        {
            ReceiptStatusText.Text="已读回执诊断暂时无法读取，请导出脱敏诊断报告。";
        }
        finally{_readingHealth=false;}
    }

    void FilterChanged(object sender,SelectionChangedEventArgs e)
    {
        _page=0;
        RebuildPage();
    }

    void PreviousPage_Click(object sender,RoutedEventArgs e)
    {
        if(_page>0){_page--;RebuildPage();}
    }

    void NextPage_Click(object sender,RoutedEventArgs e)
    {
        _page++;
        RebuildPage();
    }

    async void Refresh_Click(object sender,RoutedEventArgs e)=>
        await RefreshAsync();

    void OpenRecovery_Click(object sender,RoutedEventArgs e)=>
        (Window.GetWindow(this) as MainWindow)?.NavigateTo("recovery");

    void OpenHistory_Click(object sender,RoutedEventArgs e)=>
        (Window.GetWindow(this) as MainWindow)?.NavigateTo("history");

    void MonitorGrid_SelectionChanged(object sender,SelectionChangedEventArgs e)=>
        UpdateSelection();

    void UpdateSelection()
    {
        if(SelectedTaskText is null || PauseTaskButton is null)return;
        var row=MonitorGrid?.SelectedItem as BatchJobRow;
        var operable=_snapshotFresh && !_refreshing && !_busy;
        PauseTaskButton.IsEnabled=operable && row?.CanPause==true;
        ResumeTaskButton.IsEnabled=operable && row?.CanResume==true;
        StopTaskButton.IsEnabled=operable && row?.CanStop==true;
        if(row is null)
        {
            SelectedTaskText.Text="选择上表中的群组任务查看详情。";
            return;
        }
        SelectedTaskText.Text=$"群：{row.GroupName} · 剧本：{row.ScriptName}\n"+
            $"进度：{row.Progress} · 状态：{row.StateDisplay} · 阶段：{row.Phase}\n"+
            $"说明：{row.Detail}"+
            (LiveTaskMonitor.NeedsAttention(row.Snapshot)
                ?"\n请排除故障后点击「手动继续」，按原始剧本核对发送位置。":"");
    }

    internal static async Task<ResumePreview> GetPreviewAsync(string id,int? around=null)
    {
        var raw=await MainWindow.SendAsync(ControlCommands.ResumePreview,15000,new ResumePreviewRequest(id,around));
        return await Task.Run(()=>Unwrap<ResumePreview>(raw));
    }

    async Task ControlAsync(string action)
    {
        if(_busy || !_snapshotFresh || _refreshing ||
           MonitorGrid.SelectedItem is not BatchJobRow row)return;
        if(action=="pause" && !row.CanPause)return;
        if(action=="resume" && !row.CanResume)return;
        if(action=="stop" && !row.CanStop)return;
        var owner=Window.GetWindow(this);
        var jobId=row.JobId;
        string? notice=null;
        _busy=true;
        UpdateSelection();
        try
        {
            if(action=="resume")
            {
                StatusText.Text="正在核对任务进度和发送记录…";
                var preview=await GetPreviewAsync(jobId);
                if(!IsLoaded || !IsVisible || owner?.IsVisible!=true ||
                   (MonitorGrid.SelectedItem as BatchJobRow)?.JobId!=jobId)return;
                ResumeChoice choice;
                if(preview.Direct)
                    choice=new(jobId,preview.Revision,"direct",preview.Focus);
                else
                {
                    var dialog=new ResumeWindow(preview){Owner=owner};
                    if(dialog.ShowDialog()!=true || dialog.Choice is null)return;
                    choice=dialog.Choice;
                }
                var applied=Unwrap<ResumeResult>(await MainWindow.SendAsync(
                    ControlCommands.ResumeApply,15000,choice));
                notice=applied.Detail;
            }
            else
            {
                if(action=="stop" && NoticeWindow.ShowMessage(owner,
                    $"确定停止群「{row.GroupName}」吗？停止后不能从原位置直接继续。",
                    "确认停止任务",MessageBoxButton.YesNo,MessageBoxImage.Warning)!=MessageBoxResult.Yes)return;
                var result=Unwrap<LiveBatchItem>(await MainWindow.SendAsync(
                    ControlCommands.LiveBatchControl,15000,new LiveBatchControlRequest(jobId,action)));
                notice=$"任务已更新：{StatusLabels.Task(result.State)}。{result.Detail}";
            }
        }
        catch(Exception ex)
        {
            _snapshotFresh=false;
            notice=ex is InvalidOperationException?ex.Message:
                "未能确认后台操作结果。请刷新并核对实际进度，不要连续点击。";
            if(IsVisible)NoticeWindow.ShowMessage(owner,notice,"请核对任务状态",
                MessageBoxButton.OK,MessageBoxImage.Warning);
        }
        finally
        {
            _busy=false;
            await RefreshAsync();
            if(notice is not null && _snapshotFresh)StatusText.Text=notice;
        }
    }

    async void PauseTask_Click(object sender,RoutedEventArgs e)=>
        await ControlAsync("pause");
    async void ResumeTask_Click(object sender,RoutedEventArgs e)=>
        await ControlAsync("resume");
    async void StopTask_Click(object sender,RoutedEventArgs e)=>
        await ControlAsync("stop");
}

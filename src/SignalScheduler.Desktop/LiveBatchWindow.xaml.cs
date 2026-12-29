using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Data;
using SignalScheduler.Shared;

namespace SignalScheduler.Desktop;

public partial class LiveBatchWindow : UserControl
{
    sealed record ReadOptionPreferences(bool ReadReceipts=true,bool LinkedDeviceSync=true);
    static readonly string ReadOptionsPath=Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SignalSchedulerData","read-options.json");
    // WPF CheckBox Checked/Unchecked can fire inside InitializeComponent,
    // before both controls and persisted preferences have been restored.
    // Never persist these intermediate/default checkbox states.
    bool _loadingReadOptions=true;

    void RestoreReadOptions()
    {
        _loadingReadOptions=true;
        try
        {
            ReadOptionPreferences? options=null;
            if(File.Exists(ReadOptionsPath))
                options=JsonSerializer.Deserialize<ReadOptionPreferences>(
                    File.ReadAllText(ReadOptionsPath));
            ReadReceiptToggle.IsChecked=options?.ReadReceipts??true;
            LinkedReadSyncToggle.IsChecked=options?.LinkedDeviceSync??true;
        }
        catch
        {
            ReadReceiptToggle.IsChecked=true;
            LinkedReadSyncToggle.IsChecked=true;
        }
        finally{_loadingReadOptions=false;}
    }

    async void CheckReadHealth_Click(object sender,RoutedEventArgs e)
    {
        try
        {
            ReadHealthLabel.Text="正在检查…";
            var raw=await MainWindow.SendAsync(ControlCommands.ReadHealth,10000);
            var health=Unwrap<ReadHealthSnapshot>(raw);
            var last=health.LastEventMs>0
                ?DateTimeOffset.FromUnixTimeMilliseconds(health.LastEventMs)
                    .ToLocalTime().ToString("MM-dd HH:mm:ss")
                :"没有捕获到群消息";
            var lastFailure=health.LastFailureMs>0
                ?DateTimeOffset.FromUnixTimeMilliseconds(health.LastFailureMs)
                    .ToLocalTime().ToString("MM-dd HH:mm:ss")
                :"没有记录";
            ReadHealthLabel.Text=$"监听：{health.StreamState} · 最近消息：{last} · "+
                $"待处理：{health.Pending}（等待重试 {health.WaitingRetry}） · "+
                $"回执被接口接受：{health.Attempted} · 尝试失败：{health.Failed} · "+
                $"结果未知：{health.Unknown} · 上次监听故障：{lastFailure}"+
                (string.IsNullOrWhiteSpace(health.LastFailureType)?""
                    :$"（{health.LastFailureType}）")+
                "。只在轮到相应账号发言时发送回执，不会提前将所有账号已读。";
        }
        catch(Exception ex){ReadHealthLabel.Text="已读状态检查失败："+ex.Message;}
    }

    void ReadOptionsChanged(object sender,RoutedEventArgs e)
    {
        if(_loadingReadOptions || ReadReceiptToggle is null ||
           LinkedReadSyncToggle is null)return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ReadOptionsPath)!);
            File.WriteAllText(ReadOptionsPath,JsonSerializer.Serialize(
                new ReadOptionPreferences(
                    ReadReceiptToggle.IsChecked==true,
                    LinkedReadSyncToggle.IsChecked==true)));
        }
        catch(Exception ex)
        {
            if(StatusText is not null)
                StatusText.Text="无法保存已读选项："+ex.Message;
        }
    }

    public bool IsScriptDropDownOpen=>ScriptBox?.IsDropDownOpen==true;
    const int GroupsPerPage=10;
    int _groupPage;
    ICollectionView? _groupsView;
    readonly HashSet<string> _visibleGroupIds=new(StringComparer.Ordinal);
    void GroupSearchBox_TextChanged(object sender,TextChangedEventArgs e)
    {
        _groupPage=0;
        RefreshGroupPage();
    }
    bool _showArchive;
    bool _savingArchive;
    int _catalogGeneration;
    bool _loadingCatalog;
    readonly GroupSelectionLedger _restoreGroups=new();
    GroupSelectionLedger VisibleSelection=>_showArchive?_restoreGroups:SessionGroups;

    IEnumerable<BatchGroupRow> MatchingGroups()
    {
        var term=GroupSearchBox?.Text.Trim()??"";
        return _groups.Where(g=>g.Archived==_showArchive && (term.Length==0 ||
            g.Name.Contains(term,StringComparison.CurrentCultureIgnoreCase)));
    }

    void RefreshGroupPage()
    {
        if(GroupsGrid is null || ArchiveViewText is null || NoMatches is null)return;
        var matches=MatchingGroups().ToArray();
        var archived=_groups.Count(g=>g.Archived);
        var total=_showArchive?archived:_groups.Count-archived;
        var pages=Math.Max(1,(matches.Length+GroupsPerPage-1)/GroupsPerPage);
        _groupPage=Math.Clamp(_groupPage,0,pages-1);
        _visibleGroupIds.Clear();
        foreach(var row in matches.Skip(_groupPage*GroupsPerPage).Take(GroupsPerPage))
            _visibleGroupIds.Add(row.GroupId);
        _groupsView?.Refresh();
        ArchiveViewText.Text=_showArchive?"返回群组":$"已归档  {archived}";
        GroupHeading.Text=_showArchive?$"已归档  {archived}":"选择群组";
        GroupHeading.ToolTip=_showArchive?"仅在本机保存，移出后可重新选择":"每个任务可选择 1 至 20 个群组";
        SelectGroups.ToolTip=_showArchive?"选中所有匹配的归档群组":"保留已勾选的群，从搜索结果中按顺序选至 20 个";
        NoMatches.Text=_showArchive&&archived==0?"暂无归档群组":"暂无匹配的群组";
        if(GroupsPageLabel is not null)
            GroupsPageLabel.Text=$"第 {_groupPage+1} / {pages} 页 · 找到 {matches.Length} / {total} 个群";
        if(PreviousGroupsPage is not null)PreviousGroupsPage.IsEnabled=_groupPage>0;
        if(NextGroupsPage is not null)NextGroupsPage.IsEnabled=_groupPage<pages-1;
        UpdateButtons();
    }

    void ToggleArchive_Click(object sender,RoutedEventArgs e)
    {
        if(_busy||_savingArchive)return;
        _showArchive=!_showArchive;
        _groupPage=0;
        GroupSearchBox.Clear();
        RefreshGroupPage();
        StatusText.Text=_showArchive
            ?"归档仅保存在本机。移出后可重新选择，已运行的任务不受影响。"
            :"勾选要运行的群组，也可以归档暂时不用的群。";
    }

    async void ArchiveRow_Click(object sender,RoutedEventArgs e)
    {
        if(sender is Button {Tag:string id} && _visibleGroupIds.Contains(id))
            await SaveArchiveAsync(new[]{id});
    }

    async void ArchiveSelected_Click(object sender,RoutedEventArgs e)
    {
        var ids=_groups.Where(g=>g.Archived==_showArchive && g.Selected)
            .Select(g=>g.GroupId).ToArray();
        await SaveArchiveAsync(ids);
    }

    async Task SaveArchiveAsync(string[] ids)
    {
        if(_busy||_savingArchive||_loadingCatalog||ids.Length==0)return;
        var archive=!_showArchive;
        var action=archive?"归档":"移出归档";
        var changed=ids.ToHashSet(StringComparer.Ordinal);
        _savingArchive=true;
        UpdateButtons();
        try
        {
            if(ids.Length>1)
            {
                var names=_groups.Where(g=>changed.Contains(g.GroupId)).Select(g=>g.Name);
                var prompt=$"确认将以下 {ids.Length} 个群组{action}？\n\n"+
                    string.Join("、",names)+"\n\n仅在本机生效，不影响 Signal 或正在运行的任务。";
                if(NoticeWindow.ShowMessage(Window.GetWindow(this),prompt,"确认"+action,
                    MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)return;
            }
            var reply=await MainWindow.SendAsync(ControlCommands.SetGroupArchive,15000,
                new GroupArchiveRequest(ids,archive));
            if(Unwrap<int>(reply)!=ids.Length)throw new IOException("保存结果不完整，请刷新群组。");
            DisplayGroups(_groups.Select(g=>changed.Contains(g.GroupId)
                ?g.Group with {Archived=archive}:g.Group).ToArray());
            StatusText.Text=archive
                ?$"已在本机归档 {ids.Length} 个群组。可从「已归档」移出。"
                :$"已移出 {ids.Length} 个群组。返回群组后可重新勾选。";
        }
        catch(Exception ex)
        {
            StatusText.Text=$"未能确认{action}结果。{ex.Message}";
            // The write might have committed just before a pipe timeout.
            // Reconcile the visible rows with durable membership.
            _savingArchive=false;
            await LoadCatalogAsync();
            StatusText.Text=$"未能确认{action}结果。请核对列表。{ex.Message}";
        }
        finally{_savingArchive=false;UpdateButtons();}
    }

    void PreviousGroupsPage_Click(object sender,RoutedEventArgs e)
    {
        _groupPage--;
        RefreshGroupPage();
    }
    void NextGroupsPage_Click(object sender,RoutedEventArgs e)
    {
        _groupPage++;
        RefreshGroupPage();
    }

    // The shell caches this page, but WPF reloads catalog rows on Loaded.
    // Persist group choices independently of rows even if the page is recreated.
    static readonly GroupSelectionLedger SessionGroups=new();
    bool _rebuildingGroups;
    readonly ObservableCollection<BatchGroupRow> _groups=new();
    readonly ObservableCollection<BatchGroupTag> _selectedTags=new();
    bool _busy;

    public LiveBatchWindow()
    {
        InitializeComponent();
        RestoreReadOptions();
        _groupsView=CollectionViewSource.GetDefaultView(_groups);
        _groupsView.Filter=o=>o is BatchGroupRow row &&
            _visibleGroupIds.Contains(row.GroupId);
        GroupsGrid.ItemsSource=_groupsView;
        SelectedGroupTags.ItemsSource=_selectedTags;
        Loaded+=async(_,_)=>await LoadCatalogAsync();
        // Derive the row size from the actual table, including the alert
        // strip and DPI rounding, instead of assuming a particular window height.
        GroupsGrid.SizeChanged+=(_,_)=>{
            var available=GroupsGrid.ActualHeight-GroupsGrid.ColumnHeaderHeight-4;
            GroupsGrid.RowHeight=Math.Clamp(Math.Floor(available/GroupsPerPage),22,56);
        };
        UpdateButtons();
    }

    static T Unwrap<T>(string? raw)
    {
        if(string.IsNullOrWhiteSpace(raw))
            throw new IOException("后台未响应，请确认任务状态后再操作。");
        using var doc=JsonDocument.Parse(raw);
        var result=doc.RootElement;
        if(!result.TryGetProperty("Ok",out var success) || !success.GetBoolean())
            throw new IOException(result.TryGetProperty("Error",out var error)
                ?error.GetString():"后台拒绝了请求。");
        return result.GetProperty("Data").Deserialize<T>()
            ??throw new IOException("后台返回的任务数据不完整。");
    }

    async Task LoadCatalogAsync()
    {
        if(_savingArchive||_busy)return;
        var generation=++_catalogGeneration;
        _loadingCatalog=true;
        UpdateButtons();
        try
        {
            var results=await Task.WhenAll(
                MainWindow.SendAsync(ControlCommands.ScriptList,8000),
                MainWindow.SendAsync(ControlCommands.AccountGroupCatalog,8000));
            if(generation!=_catalogGeneration)return;
            var scripts=Unwrap<List<ScriptEditorSummary>>(results[0]);
            var overview=Unwrap<AccountGroupOverview>(results[1]);
            var count=overview.Accounts.Count;
            var healthy=overview.Accounts.Count(x=>x.Enabled&&x.Online);
            var offline=count-healthy;
            AccountsSummary.Text=$"共 {count} 个账号 · 正常 {healthy} 个"+
                (offline>0?$" · 需处理 {offline} 个":" · 全部正常");
            AccountsSummary.Foreground=offline==0
                ?(System.Windows.Media.Brush)FindResource("Positive")
                :(System.Windows.Media.Brush)FindResource("Warning");
            // Preserve a selection made while the catalog was loading.
            var old=(ScriptBox.SelectedItem as ScriptEditorSummary)?.ScriptId;
            ScriptBox.ItemsSource=scripts;
            ScriptBox.SelectedItem=scripts.FirstOrDefault(x=>x.ScriptId==old)
                ??scripts.FirstOrDefault();
            DisplayGroups(overview.Groups);
            StatusText.Text=$"已读取 {scripts.Count} 个剧本、{_groups.Count} 个 Signal 群，其中 {_groups.Count(g=>g.Archived)} 个已归档。";
        }
        catch(Exception ex)
        {
            if(generation==_catalogGeneration)StatusText.Text=$"刷新目录失败：{ex.Message}";
        }
        finally
        {
            if(generation==_catalogGeneration){_loadingCatalog=false;UpdateButtons();}
        }
    }

    internal void DisplayGroups(IEnumerable<ManagedGroup> catalog)
    {
        // Keep the scheduling selection and the restore selection independent.
        var available=catalog.Where(g=>g.MemberAccounts>0).ToArray();
        _rebuildingGroups=true;
        try
        {
            if(available.Length>0)
            {
                SessionGroups.RetainAvailable(available.Where(g=>!g.Archived).Select(g=>g.GroupId));
                _restoreGroups.RetainAvailable(available.Where(g=>g.Archived).Select(g=>g.GroupId));
            }
            _groups.Clear();
            foreach(var group in available)
            {
                var ledger=group.Archived?_restoreGroups:SessionGroups;
                var row=new BatchGroupRow(group){Selected=ledger.Contains(group.GroupId)};
                row.PropertyChanged+=(_,e)=>
                {
                    if(_rebuildingGroups || e.PropertyName!=nameof(BatchGroupRow.Selected))return;
                    if(!ledger.Set(row.GroupId,row.Selected,row.Archived?int.MaxValue:20))
                    {
                        row.Selected=false;
                        StatusText.Text="最多只能选择 20 个群组，请先取消其他群组。";
                        return;
                    }
                    RefreshSelectedTags();
                };
                _groups.Add(row);
            }
        }
        finally{_rebuildingGroups=false;}
        RefreshGroupPage();
        RefreshSelectedTags();
    }

    async void Refresh_Click(object sender,RoutedEventArgs e)
    {
        await LoadCatalogAsync();
        if(Window.GetWindow(this) is MainWindow shell)
            await shell.RefreshTaskBadgeAsync();
    }

    void SelectAll_Click(object sender,RoutedEventArgs e)
    {
        if(_savingArchive)return;
        _rebuildingGroups=true;
        try
        {
            foreach(var row in MatchingGroups())
            {
                if(!VisibleSelection.Set(row.GroupId,true,_showArchive?int.MaxValue:20))break;
                row.Selected=true;
            }
        }
        finally{_rebuildingGroups=false;}
        RefreshSelectedTags();
    }

    void ClearAll_Click(object sender,RoutedEventArgs e)
    {
        VisibleSelection.Clear();
        _rebuildingGroups=true;
        try{foreach(var group in _groups.Where(g=>g.Archived==_showArchive))group.Selected=false;}
        finally{_rebuildingGroups=false;}
        RefreshSelectedTags();
    }

    void ToggleGroupName_Click(object sender,RoutedEventArgs e)
    {
        if(sender is not Button {Tag:string groupId})return;
        var row=_groups.FirstOrDefault(x=>x.GroupId==groupId);
        if(row is null || row.Archived!=_showArchive)return;
        if(!row.Archived && !row.Selected && SessionGroups.Count>=20)
        {
            StatusText.Text="最多只能选择 20 个群组，请先取消其他群组。";
            return;
        }
        row.Selected=!row.Selected;
    }

    void RefreshSelectedTags()
    {
        if(SelectedGroupTags is null)return;
        _selectedTags.Clear();
        foreach(var item in _groups.Where(x=>!x.Archived && SessionGroups.Contains(x.GroupId)))
            _selectedTags.Add(new BatchGroupTag(item.GroupId,item.Name));
        SelectedGroupCount.Text=$"已选 {_selectedTags.Count} / 20 个";
        UpdateButtons();
    }

    void RemoveGroupTag_Click(object sender,RoutedEventArgs e)
    {
        if(sender is Button {Tag:string id})
        {
            var row=_groups.FirstOrDefault(x=>x.GroupId==id);
            if(row is not null)row.Selected=false;
            RefreshSelectedTags();
        }
    }

    void AccountsOpen_Click(object sender,RoutedEventArgs e)=>
        (Window.GetWindow(this) as MainWindow)?.NavigateTo("accounts");

    void ScriptBox_SelectionChanged(object sender,SelectionChangedEventArgs e)=>UpdateButtons();
    void GroupsGrid_SelectionChanged(object sender,SelectionChangedEventArgs e)=>UpdateButtons();

    void UpdateButtons()
    {
        if(StartButton is null)return;
        var ready=!_busy && !_savingArchive && !_loadingCatalog;
        CatalogButton.IsEnabled=ready;
        ArchiveViewButton.IsEnabled=!_busy && !_savingArchive;
        ArchiveSelected.IsEnabled=ready && VisibleSelection.Count>0 && _groups.Count>0;
        ArchiveSelected.Content=_showArchive?(_restoreGroups.Count==0?"移出所选":$"移出所选 ({_restoreGroups.Count})"):"归档所选";
        GroupsGrid.IsEnabled=!_savingArchive;
        StartButton.IsEnabled=ready && !_showArchive && _selectedTags.Count>0 &&
            ScriptBox.SelectedItem is ScriptEditorSummary &&
            SessionGroups.Count is >=1 and <=20;
        if(PreflightButton is not null)
            PreflightButton.IsEnabled=StartButton.IsEnabled;

    }

    async Task<LiveBatchPreflightResult> ReadPreflightAsync(
        string scriptId,string[] groupIds)
    {
        var raw=await MainWindow.SendAsync(ControlCommands.LiveBatchPreflight,
            30000,new LiveBatchPreflightRequest(scriptId,groupIds));
        return Unwrap<LiveBatchPreflightResult>(raw);
    }

    internal static string FormatPreflight(LiveBatchPreflightResult result)
    {
        // Never let early media warnings hide a missing identity in a later group.
        var details=result.Issues.Where(i=>i.Level=="错误")
            .Concat(result.Issues.Where(i=>i.Level!="错误").Take(20))
            .Select(i=>$"【{i.Level}】{i.Message}").ToArray();
        return $"剧本：{result.ScriptName}\n群组：{result.SelectedGroups} 个"+
               $"\n可用消息：约 {result.SendableRows} 条"+
               $"\n运行条件：{(result.CanStart?"可启动":"存在阻止启动的问题")}"+
               (details.Length==0?"\n所有已检查条件通过。":
                   "\n\n"+string.Join("\n",details))+
               (result.Issues.Count>details.Length
                   ?$"\n另有 {result.Issues.Count-details.Length} 条提醒，请逐项处理。":"")+
               "\n\n此检查不会发送消息；实际启动前仍会重新验证。";
    }

    async void Preflight_Click(object sender,RoutedEventArgs e)
    {
        if(_busy || _showArchive || _savingArchive || _loadingCatalog || ScriptBox.SelectedItem is not ScriptEditorSummary script)return;
        // CheckBox uses UpdateSourceTrigger=PropertyChanged. Committing a
        // separate DataGrid edit here can reapply an old checkbox value.
        // SessionGroups already contains the live, user-confirmed choices.
        var ids=_groups.Where(x=>!x.Archived && SessionGroups.Contains(x.GroupId))
            .Select(x=>x.GroupId).ToArray();
        if(ids.Length is <1 or >20)
        {
            StatusText.Text="请先选择 1～20 个群组。";
            return;
        }
        _busy=true;
        UpdateButtons();
        try
        {
            StatusText.Text="正在检查运行条件，此过程不会发送消息…";
            var result=await ReadPreflightAsync(script.ScriptId,ids);
            StatusText.Text=result.CanStart
                ?$"运行条件检查通过，含 {result.Issues.Count} 条提醒。"
                :$"运行条件检查发现 {result.Issues.Count(x=>x.Level=="错误")} 个阻止启动的问题。";
            NoticeWindow.ShowMessage(Window.GetWindow(this),FormatPreflight(result),
                "运行前健康检查",MessageBoxButton.OK,
                result.CanStart?MessageBoxImage.Information:MessageBoxImage.Warning);
        }
        catch(Exception ex)
        {
            StatusText.Text="运行前检查失败："+ex.Message;
        }
        finally
        {
            _busy=false;
            UpdateButtons();
        }
    }

    async void Start_Click(object sender,RoutedEventArgs e)
    {
        if(_busy || _showArchive || _savingArchive || _loadingCatalog || ScriptBox.SelectedItem is not ScriptEditorSummary script)return;
        // CheckBox uses UpdateSourceTrigger=PropertyChanged. Committing a
        // separate DataGrid edit here can reapply an old checkbox value.
        // SessionGroups already contains the live, user-confirmed choices.
        var ids=_groups.Where(x=>!x.Archived && SessionGroups.Contains(x.GroupId))
            .Select(x=>x.GroupId).ToArray();
        if(ids.Length is <1 or >20)
        {
            StatusText.Text="一次请勾选 1～20 个群组。";
            return;
        }
        // Lock before the first await to prevent overlapping real-send starts.
        _busy=true;
        UpdateButtons();
        try
        {
            var readiness=await ReadPreflightAsync(script.ScriptId,ids);
            if(!readiness.CanStart)
            {
                StatusText.Text="启动已阻止，请先解决运行条件检查中的错误。";
                NoticeWindow.ShowMessage(Window.GetWindow(this),FormatPreflight(readiness),
                    "无法启动任务",MessageBoxButton.OK,MessageBoxImage.Warning);
                return;
            }
            var inspection=await MainWindow.SendAsync(ControlCommands.LiveBatchInspect,
                30000,new LiveBatchMediaInspectionRequest(script.ScriptId));
            var media=Unwrap<LiveBatchMediaInspection>(inspection);
            var mediaProblems=media.Issues.Count>0;
            var warning=mediaProblems
                ?"\n\n检测到旧图片无法使用：\n"+
                 string.Join("\n",media.Issues.Take(8)
                    .Select(x=>$"第 {x.Position} 条：{x.Action}"))+
                 (media.Issues.Count>8?$"\n另有 {media.Issues.Count-8} 条":"")+
                 "\n\n继续运行将按上述方式忽略失效图片，但不修改原剧本。"
                :"";
            var preview=$"剧本：{script.Name}\n"+
                $"实际可发送：{media.SendableRows} 条 / 原有 {media.TotalRows} 条\n"+
                $"选中群组：{ids.Length} 个\n"+
                "这些内容将真实发送到选定群组，确定开始？"+warning;
            if(NoticeWindow.ShowMessage(Window.GetWindow(this),preview,
                mediaProblems?"确认旧图片缺失处理与真实发送":"确认真实发送",
                MessageBoxButton.YesNo,MessageBoxImage.Warning)!=MessageBoxResult.Yes)
                return;
            var selectedNow=_groups.Where(x=>!x.Archived && SessionGroups.Contains(x.GroupId))
                .Select(x=>x.GroupId).ToArray();
            if((ScriptBox.SelectedItem as ScriptEditorSummary)?.ScriptId!=script.ScriptId ||
               !ids.SequenceEqual(selectedNow))
            {
                StatusText.Text="确认期间剧本或群组已变化，本次启动取消；请重新检查。";
                return;
            }
            // Final authorization, dispatch and duplicate checks are in the engine.
            var raw=await MainWindow.SendAsync(ControlCommands.LiveBatchStart,
                60000,new LiveBatchStartRequest(script.ScriptId,ids,true,mediaProblems));
            var started=Unwrap<LiveBatchStartResult>(raw);
            // Intentionally retain SessionGroups: clicking Start does not clear
            // the user's checked target groups.
            StatusText.Text=$"已启动 {started.GroupCount} 个群组任务，每群 "+
                $"{started.MessageCount} 条。请在左侧「当前运行任务」页面查看和管理。";
            if(Window.GetWindow(this) is MainWindow shell)
                await shell.RefreshTaskBadgeAsync();
        }
        catch(Exception ex)
        {
            StatusText.Text=$"启动失败或结果尚未确认：{ex.Message}。"+
                "请先检查运行任务和恢复中心，勿重复点击启动。";
        }
        finally{_busy=false;UpdateButtons();}
    }


}

public sealed class BatchJobRow : INotifyPropertyChanged
{
    public BatchJobRow(LiveBatchItem item)
    {
        JobId=item.JobId;
        _snapshot=item;
        Update(item);
    }

    public string JobId {get;}
    public string ScriptName {get;private set;}="";
    public string GroupName {get;private set;}="";
    public string State {get;private set;}="";
    public long Cursor {get;private set;}
    public int TotalSteps {get;private set;}
    public string Detail {get;private set;}="";
    public string Phase {get;private set;}="—";
    public string NextSend {get;private set;}="—";
    public string NextCountdown {get;private set;}="—";
    public string RemainingEstimate {get;private set;}="—";
    public string EarliestFinish {get;private set;}="—";
    LiveBatchItem _snapshot;
    public LiveBatchItem Snapshot=>_snapshot;
    long _estimateSampleMs;

    public void RefreshCountdown()
    {
        var now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var timing=LiveBatchTiming.Format(_snapshot,_estimateSampleMs,now);
        if(Phase!=timing.Phase)
        {
            Phase=timing.Phase;
            PropertyChanged?.Invoke(this,new PropertyChangedEventArgs(nameof(Phase)));
        }
        if(NextCountdown!=timing.NextCountdown)
        {
            NextCountdown=timing.NextCountdown;
            PropertyChanged?.Invoke(this,new PropertyChangedEventArgs(nameof(NextCountdown)));
        }
        if(RemainingEstimate!=timing.RemainingEstimate)
        {
            RemainingEstimate=timing.RemainingEstimate;
            PropertyChanged?.Invoke(this,new PropertyChangedEventArgs(nameof(RemainingEstimate)));
        }
        if(EarliestFinish!=timing.EarliestFinish)
        {
            EarliestFinish=timing.EarliestFinish;
            PropertyChanged?.Invoke(this,new PropertyChangedEventArgs(nameof(EarliestFinish)));
        }
        if(NextSend!=timing.NextSend)
        {
            NextSend=timing.NextSend;
            PropertyChanged?.Invoke(this,new PropertyChangedEventArgs(nameof(NextSend)));
        }
    }

    public string Progress=>$"{Cursor}/{TotalSteps}";
    public string StateDisplay=>StatusLabels.Task(State);
    public bool CanPause=>State=="Running";
    public bool CanResume=>State is "Paused" or "WaitingSignal" or "RecoveryRequired" || _snapshot.Recoverable;
    public bool CanStop=>State is "Running" or "Paused" or "RecoveryRequired" or "WaitingSignal";
    public event PropertyChangedEventHandler? PropertyChanged;

    public void Update(LiveBatchItem item)
    {
        // Store the new state BEFORE calculating timing. Otherwise a newly
        // resumed or paused job can show the previous timer for one UI tick.
        var changed=ScriptName!=item.ScriptName ||
            GroupName!=item.GroupName || State!=item.State ||
            Cursor!=item.Cursor || TotalSteps!=item.TotalSteps ||
            Detail!=item.Detail;
        _snapshot=item;
        _estimateSampleMs=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        ScriptName=item.ScriptName;
        GroupName=item.GroupName;
        State=item.State;
        Cursor=item.Cursor;
        TotalSteps=item.TotalSteps;
        Detail=item.Detail;
        RefreshCountdown();
        if(!changed)return;
        foreach(var name in new[]{
            nameof(ScriptName),nameof(GroupName),nameof(State),
            nameof(StateDisplay),nameof(Cursor),nameof(TotalSteps),
            nameof(Progress),nameof(Detail),
            nameof(CanPause),nameof(CanResume),nameof(CanStop)})
            PropertyChanged?.Invoke(this,new PropertyChangedEventArgs(name));
    }
}

public sealed record BatchGroupTag(string GroupId,string Name);

public sealed class BatchGroupRow : INotifyPropertyChanged
{
    // Require the operator to explicitly pick target groups for each real run.
    bool _selected=false;
    public BatchGroupRow(ManagedGroup group)
    {
        Group=group;
        GroupId=group.GroupId;
        Name=group.Name;
        MemberAccounts=group.MemberAccounts;
    }
    public string GroupId {get;}
    public string Name {get;}
    public ManagedGroup Group {get;}
    public bool Archived=>Group.Archived;
    public string ArchiveAction=>Archived?"移出":"归档";
    public string ArchiveTip=>Archived?$"将「{Name}」移出归档":$"在本机归档「{Name}」";
    public string SelectionTip=>Archived?"勾选以移出归档":"勾选该群组";
    public int MemberAccounts {get;}
    public bool Selected
    {
        get=>_selected;
        set
        {
            if(_selected==value)return;
            _selected=value;
            PropertyChanged?.Invoke(this,new PropertyChangedEventArgs(nameof(Selected)));
        }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

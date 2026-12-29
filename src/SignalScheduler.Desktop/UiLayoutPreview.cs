using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SignalScheduler.Shared;

namespace SignalScheduler.Desktop;

// Exercise the real templates with synthetic rows only. The window is never
// shown, so it has no HWND, Loaded handlers, engine launch, polling or QR login.
internal static class UiLayoutPreview
{
    internal static void Run(string reportPath,StringBuilder report)
    {
        var export=Environment.GetEnvironmentVariable("MS002_UI_PREVIEWS")=="1";
        var folder=Path.Combine(Path.GetDirectoryName(reportPath)!,"ms002-ui-previews");
        if(export)Directory.CreateDirectory(folder);
        var shell=new MainWindow();
        var root=(FrameworkElement)shell.Content;
        // ClearType subpixels cannot be captured on an off-screen bitmap.
        TextOptions.SetTextRenderingMode(root,TextRenderingMode.Grayscale);
        shell.EngineBadge.Text="● 后台引擎已连接";
        shell.SignalStatusText.Text="Signal 正常";
        shell.EngineBadge.Foreground=shell.SignalStatusText.Foreground=(Brush)shell.FindResource("Positive");
        shell.AccountsCountText.Text="账号 6 在线 · 群 28 · 剧本 8";
        shell.MigrationBadge.Text="本地数据已读取";
        shell.BottomStatusText.Text="界面预览 · 示例数据";
        shell.RuntimeVersionText.Text="signal-cli 0.14.9";
        shell.ScanButton.IsEnabled=true;
        shell.TaskNavBadgeCount.Text="3";
        shell.TaskNavBadge.Background=(Brush)shell.FindResource("PositiveFill");

        var groupNames=new[]{"活动筹备组","周末读书会","志愿者协调组","摄影交流","设计协作组",
            "场地与物资","周五分享会","图书交换","徒步俱乐部","城市漫步活动筹备与路线确认小组"};
        var examples=new[]{"周末活动通知","集合地点确认","活动后回访","每周读书计划","报名提醒","场地安排","摄影分享","志愿者排班"}
            .Select((name,i)=>new ScriptEditorSummary($"sample-{i}",name,i+1,6+i,false)).ToArray();
        var home=new LiveBatchWindow();
        var groups=Enumerable.Range(0,28).Select(i=>new ManagedGroup("demo-"+i,
            i<10?groupNames[i]:i<24?$"周末活动组 {i+1}":new[]{"春季活动存档","上月读书会","场地考察组","夏日摄影小组"}[i-24],
            2+i%4,false,i>=24)).ToArray();
        home.ScriptBox.ItemsSource=examples;
        home.ScriptBox.SelectedIndex=0;
        home.DisplayGroups(groups);
        foreach(var row in home.GroupsGrid.Items.Cast<BatchGroupRow>())
            row.Selected=row.GroupId is "demo-0" or "demo-2" or "demo-5";
        home.AccountsSummary.Text="共 6 个账号 · 正常 6 个 · 全部正常";
        home.AccountsSummary.Foreground=shell.EngineBadge.Foreground;
        home.StatusText.Text="已读取 8 个剧本、28 个 Signal 群，其中 4 个已归档。";
        Render("home",home,home.StartButton,home.GroupsGrid);
        if(!home.StartButton.IsEnabled || home.SelectedGroupTags.Items.Count!=3)
            throw new InvalidOperationException("Initial group selection changed.");
        home.GroupSearchBox.Text="夏日摄影";
        home.SelectGroups.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if(home.GroupsGrid.Items.Count!=0 || home.SelectedGroupTags.Items.Count!=3)
            throw new InvalidOperationException("Search or select all included an archive.");
        home.ArchiveViewButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if(home.GroupsGrid.Items.Count!=4 || home.StartButton.IsEnabled)
            throw new InvalidOperationException("Archive view is not isolated.");
        ((BatchGroupRow)home.GroupsGrid.Items[0]).Selected=true;
        Render("archive",home,home.ArchiveSelected,home.GroupsGrid);
        home.SelectGroups.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        home.ArchiveViewButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if(!home.StartButton.IsEnabled || home.SelectedGroupTags.Items.Count!=3)
            throw new InvalidOperationException("Restore checkboxes leaked into the scheduling selection.");
        var changed=groups.Select(g=>g.GroupId=="demo-0"?g with{Archived=true}:g).ToArray();
        home.DisplayGroups(changed);
        if(home.SelectedGroupTags.Items.Count!=2)throw new InvalidOperationException("Archived target remained selected.");
        home.DisplayGroups(groups);
        if(home.SelectedGroupTags.Items.Count!=2)throw new InvalidOperationException("Restoring auto-selected an old target.");
        home.SelectGroups.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if(home.SelectedGroupTags.Items.Count!=20)throw new InvalidOperationException("Scheduling limit changed.");
        report.AppendLine("Archive filtering and selection PASS");

        var editor=new ScriptEditorWindow();
        editor.ScriptsList.ItemsSource=examples;
        editor.DisplayAccountOptions(new(Array.Empty<ManagedAccount>(),Array.Empty<ManagedGroup>()));
        editor.NameBox.Text=examples[0].Name;
        editor.ScriptSearchSummary.Text="找到 8 个剧本";
        var messages=new[]{"本周六的读书会将在城市图书馆举行。","上午十点在一楼大厅集合，请带上借阅证。",
            "这是本次活动的路线图。","本周的主题是旅行文学，欢迎带一本喜欢的书。","活动结束后可以自由交流。","周六见！"};
        for(var i=0;i<messages.Length;i++)
            editor.AppendRow(new ScriptStepRow(new ScriptEditorStep(i,i%2==0?"role:主持人":"role:志愿者",
                messages[i],i==2?"img:sample":"",false,"",30,5)){PositionLabel=i+1},-1);
        editor.StepsGrid.SelectedIndex=1;
        editor.StatusText.Text="原备注已保留。启动前将逐群检查发言账号。";
        Render("scripts",editor,editor.ImportZipButton,editor.StepsGrid);
        editor.DisplayAccountOptions(new(new[]{new ManagedAccount("sample","志愿者",true,true,1)},Array.Empty<ManagedGroup>()));
        root.Dispatcher.Invoke(()=>{},DispatcherPriority.ContextIdle);
        if(editor.StepsGrid.SelectedItem is not ScriptStepRow {Account:"role:志愿者"} speaker ||
           !speaker.AccountLabel.Contains("启动时按群匹配") || editor.SenderPicker.SelectedValue as string!="role:志愿者")
            throw new InvalidOperationException("Reloading the account list changed an imported speaker.");
        report.AppendLine("Unmatched sender retained on editor refresh PASS");

        var monitor=new RunningTasksWindow();
        monitor.MonitorGrid.ItemsSource=new[]{"Running","Paused","Running","RecoveryRequired","Running"}
            .Select((state,i)=>new BatchJobRow(new LiveBatchItem("sample-"+i,examples[i].Name,
                "g-"+i,groupNames[i],state,i+1,6+i,0,"示例任务",120000))).ToArray();
        monitor.AllCountText.Text="当前任务：5";
        monitor.RunningCountText.Text="正在运行：3";
        monitor.PausedCountText.Text="暂停：1";
        monitor.AttentionCountText.Text="需处理：1";
        monitor.JobsPageLabel.Text="第 1 / 1 页 · 匹配 5 条 · 每页 10 条";
        monitor.StatusText.Text="示例任务 · 每个群组的进度独立保存。";
        monitor.ReceiptStatusText.Text="已读回执诊断（全局最近一次）：暂无处理记录";
        monitor.MonitorGrid.SelectedIndex=0;
        Render("tasks",monitor,monitor.StopTaskButton,monitor.MonitorGrid);

        var accounts=new AccountGroupWindow();
        accounts.AccountGrid.ItemsSource=Enumerable.Range(1,7).Select(i=>
            new ManagedAccount("示例账号 "+i,"活动组 "+i,i!=7,i!=7,1)).ToArray();
        accounts.AccountGrid.SelectedIndex=0;
        accounts.StatusText.Text="已读取 7 个示例账号。";
        Render("accounts",accounts,accounts.SaveAccountButton,accounts.AccountGrid);

        var history=new HistoryWindow();
        history.HistoryGrid.ItemsSource=new[]{"Completed","Stopped","Completed","Failed"}.Select((state,i)=>
            new BatchJobRow(new LiveBatchItem("sample-"+i,examples[i].Name,
                "g-"+i,groupNames[i],state,state=="Completed"?6+i:2,6+i,0,"示例记录"))).ToArray();
        history.MessagesGrid.ItemsSource=new[]{"本周六的读书会将在城市图书馆举行。","上午十点在一楼大厅集合，请带上借阅证。"}
            .Select((line,i)=>new LiveBatchHistoryMessage(i+1,"活动组 1",line,"已确认","示例记录",$"10:0{i}:00")).ToArray();
        history.StatusText.Text="示例历史记录";
        Render("history",history,history.HistoryNextButton,history.HistoryGrid);
        var recovery=new RecoveryCenterWindow();
        recovery.JobsGrid.ItemsSource=new[]{new RecoveryJobItem("demo","周末活动通知","RecoveryRequired",2,false,true,"等待人工核对发送结果")};
        recovery.DispatchGrid.ItemsSource=new[]{new RecoveryDispatchItem("demo","demo",2,"g-1","test","RecoveryRequired",null,
            "示例记录",0,"活动筹备组","活动组 1")};
        recovery.StatusText.Text="示例记录 · 请在 Signal 核实实际发送情况。";
        Render("recovery",recovery,recovery.EvidenceBox,recovery.DispatchGrid);
        var license=new LicenseWindow();
        Render("license",license,license.KeyBox);
        var updates=new UpdateCenterWindow();
        Render("update",updates,updates.CheckButton);

        var problem=new LiveBatchPreflightIssue("错误",
            "群「周末读书会」缺少可用的发送身份\n  •  备注「志愿者」    首次在第 2 条，共 3 条\n请确认对应账号或同备注账号已登录、已启用并加入该群。");
        var missing=new LiveBatchPreflightResult("周末活动通知",1,6,new[]{problem},false);
        var reasons=Enumerable.Repeat(new LiveBatchPreflightIssue("提醒","图片需要核对"),30).Append(problem).ToArray();
        if(!LiveBatchWindow.FormatPreflight(missing with {Issues=reasons}).Contains("志愿者"))
            throw new InvalidOperationException("A missing sender was hidden behind media warnings.");
        var warning=new NoticeWindow(LiveBatchWindow.FormatPreflight(missing),"无法启动任务",
            MessageBoxButton.OK,MessageBoxImage.Warning);
        try{warning.Show();CheckDialog("missing-roles",warning,warning.Accept);}
        finally{warning.Close();}

        // Exercise the actual modal templates with no engine or account attached.
        var lines=new[]{"周末活动安排已经确认。","地点在市图书馆一楼大厅。","现场集合时间是上午十点。","请大家带好借阅证，签到后入场。",
            "活动路线图见附件。","午餐后会有新书分享。","结束后请在门口集合。"}
            .Select((text,i)=>new ResumeLine(i,i%2==0?"活动组 · 示例 A":"志愿者 · 示例 B",text,i==4,
                i<3?"Signal 已确认提交":i==3?"发送结果待核对":"未执行")).ToArray();
        var dialog=new ResumeWindow(new ResumePreview("demo","test","周末读书会","周末活动通知",
            "连接中断，未收到第 4 条的发送回执。请先在 Signal 群聊中核对。",3,7,false,false,lines));
        try
        {
            dialog.Show();
            CheckDialog("resume",dialog,dialog.Continue);
            if(dialog.ContextRows.SelectedIndex!=3 || dialog.Continue.IsEnabled)
                throw new InvalidOperationException("The review must focus the interruption and require a decision.");
            dialog.Unsent.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            dialog.ContextRows.SelectedIndex=5;
            if(!dialog.Continue.IsEnabled || !dialog.Continue.Content.ToString()!.Contains("第 6 条"))
                throw new InvalidOperationException("Did not select requested starting position.");
            CheckDialog("resume-retry",dialog,dialog.Continue);
            dialog.Seen.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if(dialog.ContextRows.SelectedIndex!=3 || !dialog.Continue.Content.ToString()!.Contains("第 5 条"))
                throw new InvalidOperationException("Confirmed delivery must advance exactly one step.");
            dialog.Width=674;dialog.Height=505;
            CheckDialog("resume-compact",dialog,dialog.Continue);
            dialog.Width=650;dialog.Height=495;
            dialog.FullText.Text=string.Concat(Enumerable.Repeat("示例长句，检查换行和滚动。",30));
            dialog.Reason.Text=string.Concat(Enumerable.Repeat("中断原因较长，请对照原会话核对。",16));
            CheckDialog("resume-min",dialog,dialog.Continue);
        }
        finally{dialog.Close();}
        var notice=new NoticeWindow("该群的连接已中断，任务已暂停。请在「运行任务」中点击「手动继续」，核对第 4 条消息的发送结果。",
            "任务已暂停",MessageBoxButton.OK,MessageBoxImage.Warning);
        try{notice.Show();CheckDialog("notice",notice,notice.Accept);}
        finally{notice.Close();}
        var confirm=new NoticeWindow("选择从第 6 条继续后，第 4 至 5 条将标记为已跳过。确认对群「周末读书会」执行此操作吗？",
            "确认更改继续位置",MessageBoxButton.YesNo,MessageBoxImage.Warning);
        try{confirm.Show();CheckDialog("confirm",confirm,confirm.Reject);}
        finally{confirm.Close();}

        void CheckDialog(string key,Window window,FrameworkElement action)
        {
            window.Dispatcher.Invoke(()=>{},DispatcherPriority.ContextIdle);
            window.UpdateLayout();
            var root=(FrameworkElement)VisualTreeHelper.GetChild(window,0);
            var rect=action.TransformToAncestor(root).TransformBounds(new Rect(action.RenderSize));
            var w=(int)Math.Ceiling(root.ActualWidth);
            var h=(int)Math.Ceiling(root.ActualHeight);
            if(!action.IsVisible || rect.Left<0 || rect.Top<0 || rect.Width<40 || rect.Height<20 ||
                rect.Right>w+1 || rect.Bottom>h+1)
                throw new InvalidOperationException($"Clipped {key} action at {rect} within {w}x{h}.");
            if(window is ResumeWindow review)
            {
                var grid=review.ContextRows;
                if(grid.ItemContainerGenerator.ContainerFromIndex(grid.SelectedIndex) is not DataGridRow row)
                    throw new InvalidOperationException($"No selected message rendered in {key}.");
                var bounds=row.TransformToAncestor(grid).TransformBounds(new Rect(row.RenderSize));
                if(bounds.Top<grid.ColumnHeaderHeight-1 || bounds.Bottom>grid.ActualHeight+1)
                    throw new InvalidOperationException($"Clipped {key} message at {bounds} in {grid.ActualHeight}.");
            }
            report.AppendLine($"Modal {key} {w}x{h} PASS");
            if(!export)return;
            var bitmap=new RenderTargetBitmap(w,h,96,96,PixelFormats.Pbgra32);
            bitmap.Render(root);
            var png=new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using var output=File.Create(Path.Combine(folder,$"{key}.png"));
            png.Save(output);
        }

        void Render(string key,UserControl page,FrameworkElement action,DataGrid? table=null)
        {
            shell.UpdatePageHeading(key=="archive"?"home":key);
            shell.PageHost.Content=page;
            foreach(var (w,h) in new[]{(1050,700),(1366,768),(1500,950)})
            {
                shell.NavigationColumn.Width=new GridLength(w<1120?176:208);
                var size=new Size(w,h);
                root.Measure(size);
                root.Arrange(new Rect(size));
                root.UpdateLayout();
                // Star-sized columns and the ScrollViewer viewport settle on
                // a later dispatcher operation after resizing a DataGrid.
                root.Dispatcher.Invoke(()=>{},DispatcherPriority.ContextIdle);
                root.UpdateLayout();
                if(table is not null)
                    report.AppendLine($"Rendered widths at {w}: {table.ActualWidth:F0} / {table.Columns.Sum(c=>c.ActualWidth):F0}");
                var rect=action.TransformToAncestor(root).TransformBounds(new Rect(action.RenderSize));
                report.AppendLine($"UI {key} {w}x{h} / action {rect} / grid {table?.ActualHeight:F0}");
                if(rect.Width<12 || rect.Height<12 || rect.Right>w+1 || rect.Bottom>h+1 ||
                    rect.Left<0 || rect.Top<0 || (table is not null && table.ActualHeight<78))
                    throw new InvalidOperationException($"{key}: primary content clipped at {w}x{h}.");
                if(page is LiveBatchWindow && table is not null &&
                   (table.ActualHeight+1<table.RowHeight*10+table.ColumnHeaderHeight ||
                    table.Columns.Sum(x=>x.ActualWidth)>table.ActualWidth+1 || home.GroupSearchBox.ActualWidth<100))
                    throw new InvalidOperationException($"Group page does not fit at {w}x{h}.");
                if(page is RecoveryCenterWindow center && center.JobsGrid.Columns[1].ActualWidth<125)
                    throw new InvalidOperationException("Recovery state label would be clipped.");
                if(!export)continue;
                var bitmap=new RenderTargetBitmap(w,h,96,96,PixelFormats.Pbgra32);
                bitmap.Render(root);
                var png=new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(bitmap));
                using var output=File.Create(Path.Combine(folder,$"{key}-{w}.png"));
                png.Save(output);
            }
        }
    }
}

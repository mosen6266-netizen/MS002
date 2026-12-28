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
        var groups=groupNames.Select((name,i)=>new BatchGroupRow(
            new ManagedGroup("demo-"+i,name,2+i%4,false)){Selected=i is 0 or 2 or 5}).ToArray();
        home.GroupsGrid.ItemsSource=groups;
        home.GroupsPageLabel.Text="第 1 / 3 页 · 找到 28 / 28 个群";
        home.PreviousGroupsPage.IsEnabled=false;
        home.ScriptBox.ItemsSource=examples;
        home.ScriptBox.SelectedIndex=0;
        home.SelectedGroupTags.ItemsSource=groups.Where(x=>x.Selected)
            .Select(x=>new BatchGroupTag(x.GroupId,x.Name)).ToArray();
        home.SelectedGroupCount.Text="已选 3 / 20 个";
        home.AccountsSummary.Text="共 6 个账号 · 正常 6 个 · 全部正常";
        home.AccountsSummary.Foreground=shell.EngineBadge.Foreground;
        home.StartButton.IsEnabled=home.PreflightButton.IsEnabled=true;
        home.StatusText.Text="已读取 8 个剧本与 28 个 Signal 群。";
        Render("home",home,home.StartButton,home.GroupsGrid);

        var editor=new ScriptEditorWindow();
        editor.ScriptsList.ItemsSource=examples;
        editor.AccountOptions.Add(new AccountChoice("","默认账号（本群在线成员）"));
        editor.NameBox.Text=examples[0].Name;
        editor.ScriptSearchSummary.Text="找到 8 个剧本";
        editor.StepsGrid.ItemsSource=new[]{"本周六的读书会将在城市图书馆举行。","上午十点在一楼大厅集合，请带上借阅证。",
            "这是本次活动的路线图。","本周的主题是旅行文学，欢迎带一本喜欢的书。","活动结束后可以自由交流。","周六见！"}
            .Select((s,i)=>new ScriptStepRow(new ScriptEditorStep(i,"",s,i==2?"img:sample":"",false,"",30,5)){PositionLabel=i+1}).ToArray();
        editor.StepsGrid.SelectedIndex=1;
        Render("scripts",editor,editor.ImportZipButton,editor.StepsGrid);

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

        void Render(string key,UserControl page,FrameworkElement action,DataGrid? table=null)
        {
            shell.UpdatePageHeading(key);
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
                if(key=="home" && table is not null && table.ActualHeight+1<table.RowHeight*10+table.ColumnHeaderHeight)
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

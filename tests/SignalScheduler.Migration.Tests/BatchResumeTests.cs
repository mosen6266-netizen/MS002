using Microsoft.Data.Sqlite;
using SignalScheduler.Engine.Persistence;
using SignalScheduler.Shared;
using Xunit;

namespace SignalScheduler.Migration.Tests;

public sealed partial class LiveBatchTests
{
    static async Task<(StateStore Store,string Db,string Job)> ResumeFixture(int total=12,bool reminder=false)
    {
        var (store,db)=await NewStoreAsync();
        await SeedAsync(store);
        var script=await MakeScriptAsync(store,Enumerable.Range(0,total)
            .Select(i=>Step(i,"通知 "+(i+1),i==0&&reminder)).ToArray());
        var start=await store.StartLiveBatchAsync(new(script.ScriptId,new[]{"g1"},true),Ct);
        return (store,db,Assert.Single(start.JobIds));
    }

    static async Task Mutate(string db,string sql)
    {
        using var c=new SqliteConnection("Data Source="+db);
        await c.OpenAsync();
        using var q=c.CreateCommand();q.CommandText=sql;await q.ExecuteNonQueryAsync();
    }

    static async Task<DispatchIdentity> BeginSend(StateStore store)
    {
        var due=Assert.Single(await store.FindDueLiveBatchAsync(long.MaxValue,20,Ct));
        await store.ReserveAsync(due.Dispatch,Ct);
        await store.MarkSendingAsync(due.Dispatch,Ct);
        return due.Dispatch;
    }

    static async Task Advance(StateStore store,bool checkpoint=true)
    {
        var d=await BeginSend(store);
        await store.CommitConfirmedAsync(d,new(SignalDeliveryOutcome.Confirmed,"demo-id","ok"),Ct);
        if(checkpoint)await store.ConfirmLiveBatchStepAsync(d,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),Ct);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManualAndScriptPauseDoNotNeedReview(bool reminder)
    {
        var (s,_,j)=await ResumeFixture(3,reminder);
        if(reminder)await Advance(s);
        else await s.ControlLiveBatchAsync(new(j,"pause"),Ct);
        var p=s.PreviewResume(new(j),Ct);
        Assert.True(p.Direct);
        Assert.Equal(reminder?1:0,p.Focus);
        Assert.Empty(p.Lines);
        var r=s.ApplyResume(new(j,p.Revision,"direct",p.Focus),Ct);
        Assert.Equal("Running",r.State);
        Assert.Equal(p.Focus,r.Cursor);
    }

    [Fact]
    public async Task UnknownOutcomeShowsFrozenContextAndKeepsCorrectIdentity()
    {
        var (s,db,j)=await ResumeFixture();
        for(int i=0;i<5;i++)await Advance(s);
        var d=await BeginSend(s);
        await s.MarkRecoveryAsync(d,"timeout",Ct);
        await Mutate(db,"INSERT OR REPLACE INTO v8_account_settings VALUES('+49123','值班组',1,1,1)");
        var p=s.PreviewResume(new(j),Ct);
        Assert.False(p.Direct);Assert.Equal(5,p.Focus);Assert.Equal(7,p.Lines.Count);
        Assert.Equal(2,p.Lines[0].Index);Assert.Equal(8,p.Lines[^1].Index);
        Assert.Equal("通知 6",p.Lines[3].Text);
        Assert.Equal("值班组 · +49123",p.Lines[3].Identity);
        Assert.Equal("发送结果待核对",p.Lines[3].Status);
        Assert.Equal("timeout",p.Reason);
        var last=s.PreviewResume(new(j,11),Ct);
        Assert.Equal(p.Revision,last.Revision);
        Assert.Equal(11,last.Lines[^1].Index);
        Assert.Throws<InvalidOperationException>(()=>s.ApplyResume(new(j,p.Revision,"direct",5),Ct));
        Assert.Throws<InvalidOperationException>(()=>s.ApplyResume(new(j,p.Revision,"seen",7),Ct));
        var done=s.ApplyResume(new(j,p.Revision,"seen",6),Ct);
        Assert.Equal(6,done.Cursor);
        Assert.Equal("ManuallyConfirmed",await ScalarAsync(db,"SELECT state FROM v8_dispatch_journal WHERE cursor=5"));
        Assert.Empty(await s.FindDueLiveBatchAsync(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),12,Ct));
        Assert.Equal(6,Assert.Single(await s.FindDueLiveBatchAsync(long.MaxValue,12,Ct)).Dispatch.Cursor);
        Assert.Throws<InvalidOperationException>(()=>s.ApplyResume(new(j,p.Revision,"seen",6),Ct));
    }

    [Theory]
    [InlineData("disconnect")]
    [InlineData("restart")]
    [InlineData("ambiguous")]
    [InlineData("notSent")]
    [InlineData("waiting")]
    [InlineData("failed")]
    public async Task InterruptedBatchCannotSilentlyContinue(string cause)
    {
        var (s,db,j)=await ResumeFixture();
        switch(cause)
        {
            case "restart":await s.QuarantineInterruptedDispatchesAsync(Ct);break;
            case "ambiguous":await s.MarkRecoveryAsync(await BeginSend(s),"timeout",Ct);break;
            case "notSent":await s.MarkDefinitelyNotSentAsync(await BeginSend(s),"refused",Ct);break;
            case "waiting":await Mutate(db,"UPDATE v8_jobs SET state='WaitingSignal'");break;
            case "failed":await Mutate(db,"UPDATE v8_jobs SET state='Failed'");break;
            default:await s.PauseLiveBatchForSafetyAsync(j,"用户手动暂停（模拟相似文本）",Ct);break;
        }
        var p=s.PreviewResume(new(j),Ct);
        Assert.False(p.Direct);
        Assert.True(LiveTaskMonitor.IsCurrent(Assert.Single(await s.MonitorBatchesAsync(false,Ct))));
        Assert.Throws<InvalidOperationException>(()=>s.ApplyResume(new(j,p.Revision,"direct",0),Ct));
        Assert.Throws<InvalidOperationException>(()=>s.ApplyResume(new(j,p.Revision,"retry",15,true),Ct));
        Assert.Empty(await s.FindDueLiveBatchAsync(long.MaxValue,12,Ct));
        var r=s.ApplyResume(new(j,p.Revision,"retry",0),Ct);
        Assert.Equal("Running",r.State);
        Assert.Equal(0,(await BeginSend(s)).Cursor);
    }

    [Fact]
    public async Task UnacknowledgedJumpRejectedThenAuditedAsSkipped()
    {
        var (s,db,j)=await ResumeFixture();
        await s.MarkRecoveryAsync(await BeginSend(s),"timeout",Ct);
        var p=s.PreviewResume(new(j),Ct);
        Assert.Throws<InvalidOperationException>(()=>s.ApplyResume(new(j,p.Revision,"retry",3),Ct));
        var r=s.ApplyResume(new(j,p.Revision,"retry",3,true),Ct);
        Assert.Equal(3,r.Cursor);
        Assert.Equal("3",await ScalarAsync(db,"SELECT COUNT(*) FROM v8_dispatch_journal WHERE state='Skipped'"));
        Assert.Equal("3",await ScalarAsync(db,"SELECT COUNT(*) FROM v8_event_log WHERE event_type='batch_step_skipped'"));
        Assert.Equal(3,(await BeginSend(s)).Cursor);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ReplayingEarlierStepRequiresConsentAndPreservesPriorReceipts(int target)
    {
        var (s,db,j)=await ResumeFixture(6);
        await Advance(s);await Advance(s);await Advance(s);
        await s.MarkRecoveryAsync(await BeginSend(s),"timeout",Ct);
        var p=s.PreviewResume(new(j),Ct);
        Assert.Throws<InvalidOperationException>(()=>s.ApplyResume(new(j,p.Revision,"retry",target),Ct));
        var result=s.ApplyResume(new(j,p.Revision,"retry",target,true),Ct);
        Assert.NotEqual(j,result.JobId);
        Assert.Equal("Stopped",(await s.GetLiveBatchHistoryDetailAsync(j,Ct)).State);
        Assert.Equal("3",await ScalarAsync(db,"SELECT COUNT(*) FROM v8_dispatch_journal WHERE state='Confirmed' AND provider_message_id='demo-id'"));
        Assert.Equal(result.JobId,Assert.Single(await s.MonitorBatchesAsync(false,Ct)).JobId);
        var next=await BeginSend(s);
        Assert.Equal(target,next.Cursor);Assert.Equal("+49123",next.AccountId);
    }

    [Fact]
    public async Task RecoveryOnLastStepCannotSendAnotherMessage()
    {
        var (s,_,j)=await ResumeFixture(1);
        await s.MarkRecoveryAsync(await BeginSend(s),"timeout",Ct);
        var p=s.PreviewResume(new(j),Ct);
        var r=s.ApplyResume(new(j,p.Revision,"seen",1),Ct);
        Assert.Equal("Completed",r.State);
        Assert.Empty(await s.FindDueLiveBatchAsync(long.MaxValue,12,Ct));
        Assert.Throws<InvalidOperationException>(()=>s.PreviewResume(new(j),Ct));
    }

    [Fact]
    public async Task NoResumeWhenInFlightStoppedOrStale()
    {
        var (s,_,j)=await ResumeFixture();
        var d=await BeginSend(s);
        await s.ControlLiveBatchAsync(new(j,"pause"),Ct);
        Assert.Throws<InvalidOperationException>(()=>s.PreviewResume(new(j),Ct));
        await s.MarkRecoveryAsync(d,"timeout",Ct);
        var p=s.PreviewResume(new(j),Ct);
        await s.ControlLiveBatchAsync(new(j,"stop"),Ct);
        Assert.Throws<InvalidOperationException>(()=>s.ApplyResume(new(j,p.Revision,"retry",0),Ct));
        Assert.Equal("Stopped",Assert.Single(await s.ListLiveBatchAsync(Ct)).State);
    }

    [Fact]
    public async Task ResumingTwiceAtSameCursorInvalidatesOldReview()
    {
        var (s,_,j)=await ResumeFixture();
        await s.PauseLiveBatchForSafetyAsync(j,"disconnect",Ct);
        var p=s.PreviewResume(new(j),Ct);
        s.ApplyResume(new(j,p.Revision,"retry",0),Ct);
        await s.PauseLiveBatchForSafetyAsync(j,"disconnect",Ct);
        Assert.Throws<InvalidOperationException>(()=>s.ApplyResume(new(j,p.Revision,"retry",0),Ct));
        Assert.NotEqual(p.Revision,s.PreviewResume(new(j),Ct).Revision);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task HandleMissingPostsendCheckpointWithoutReplayingAcceptedStep(int total)
    {
        var (s,_,j)=await ResumeFixture(total);
        await Advance(s,false);
        await s.QuarantineInterruptedDispatchesAsync(Ct);
        var p=s.PreviewResume(new(j),Ct);
        Assert.False(p.Direct);
        if(total==1)
        {
            Assert.True(p.Confirmed);
            Assert.Throws<InvalidOperationException>(()=>s.ApplyResume(new(j,p.Revision,"retry",0),Ct));
            Assert.Equal("Completed",s.ApplyResume(new(j,p.Revision,"seen",1),Ct).State);
        }
        else
        {
            Assert.Equal(1,p.Focus);
            s.ApplyResume(new(j,p.Revision,"retry",1),Ct);
            Assert.Equal(1,(await BeginSend(s)).Cursor);
        }
    }

    [Fact]
    public async Task AFailedAuditWriteRollsBackTheEntireReview()
    {
        var (s,db,j)=await ResumeFixture();
        await s.MarkRecoveryAsync(await BeginSend(s),"timeout",Ct);
        var p=s.PreviewResume(new(j),Ct);
        await Mutate(db,"CREATE TRIGGER fail_audit BEFORE INSERT ON v8_event_log WHEN NEW.event_type='batch_resume' BEGIN SELECT RAISE(ABORT,'mock'); END;");
        Assert.Throws<SqliteException>(()=>s.ApplyResume(new(j,p.Revision,"seen",1),Ct));
        Assert.Equal("RecoveryRequired",await ScalarAsync(db,"SELECT state FROM v8_dispatch_journal"));
        Assert.Equal("RecoveryRequired",await ScalarAsync(db,"SELECT state FROM v8_jobs"));
        Assert.Equal("0",await ScalarAsync(db,"SELECT cursor FROM v8_jobs"));
    }

    [Fact]
    public async Task OldActiveJobStillAppearsBehindMoreThanOneThousandFinishedJobs()
    {
        var (s,db,j)=await ResumeFixture();
        await Mutate(db,"""
          WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM n WHERE x<1010)
          INSERT INTO v8_jobs SELECT 'done'||x,'Completed',1,x FROM n;
          INSERT INTO v8_live_batch_jobs SELECT job_id,'s','s','g','g',job_id,'[]',0,0,'',9999999999
              FROM v8_jobs WHERE state='Completed';
          """);
        var monitor=Assert.Single(await s.MonitorBatchesAsync(false,Ct));
        Assert.Equal(j,monitor.JobId);
        Assert.True(monitor.EstimatedRemainingMs>0);
        Assert.Equal("Paused",(await s.ControlLiveBatchAsync(new(j,"pause"),Ct)).State);
    }

    [Fact]
    public async Task OldTypingTimerCannotDispatchOrPauseTheNextRunAtSamePosition()
    {
        var (s,_,j)=await ResumeFixture();
        var stale=Assert.Single(await s.FindDueLiveBatchAsync(long.MaxValue,12,Ct)).Dispatch;
        Assert.True(s.IsCurrentBatch(stale));
        await s.ControlLiveBatchAsync(new(j,"pause"),Ct);
        Assert.False(s.IsCurrentBatch(stale));
        var view=s.PreviewResume(new(j),Ct);
        s.ApplyResume(new(j,view.Revision,"direct",0),Ct);
        Assert.False(s.IsCurrentBatch(stale));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>s.ReserveAsync(stale,Ct));
        await s.PauseLiveBatchForSafetyAsync(j,"late result",Ct,stale.ResumeEpoch);
        var fresh=await BeginSend(s);
        Assert.NotEqual(stale.ResumeEpoch,fresh.ResumeEpoch);
        Assert.Equal(stale.DispatchKey,fresh.DispatchKey);
    }

    [Fact]
    public async Task OneDamagedSnapshotDoesNotBlockAnotherGroup()
    {
        var (s,db)=await NewStoreAsync();
        await SeedAsync(s);
        var doc=await MakeScriptAsync(s,new[]{Step(0,"测试")});
        await s.StartLiveBatchAsync(new(doc.ScriptId,new[]{"g1","g2"},true),Ct);
        await Mutate(db,"UPDATE v8_live_batch_jobs SET steps_json='broken' WHERE group_id='g1'");
        var ok=Assert.Single(await s.FindDueLiveBatchAsync(long.MaxValue,12,Ct));
        Assert.Equal("g2",ok.Dispatch.GroupId);
        Assert.Equal("Paused",(await s.MonitorBatchesAsync(false,Ct)).Single(x=>x.GroupId=="g1").State);
    }

    [Fact]
    public async Task AbandonedReviewAndReadOnlyPreviewNeverChangeProgress()
    {
        var (s,db,j)=await ResumeFixture();
        await s.PauseLiveBatchForSafetyAsync(j,"connection",Ct);
        var p=s.PreviewResume(new(j),Ct);
        var before=await ScalarAsync(db,"SELECT COUNT(*) FROM v8_event_log");
        var second=s.PreviewResume(new(j,9),Ct);
        Assert.Equal(p.Revision,second.Revision);
        Assert.Equal(before,await ScalarAsync(db,"SELECT COUNT(*) FROM v8_event_log"));
        Assert.Empty(await s.FindDueLiveBatchAsync(long.MaxValue,12,Ct));
        Assert.Equal("0",await ScalarAsync(db,"SELECT cursor FROM v8_jobs"));
    }

    [Fact]
    public async Task PauseDuringAnInflightAcknowledgmentIsStillManual()
    {
        var (s,_,j)=await ResumeFixture();
        var d=await BeginSend(s);
        await s.ControlLiveBatchAsync(new(j,"pause"),Ct);
        await s.CommitConfirmedAsync(d,new(SignalDeliveryOutcome.Confirmed,"test","ok"),Ct);
        await s.ConfirmLiveBatchStepAsync(d,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),Ct);
        var preview=s.PreviewResume(new(j),Ct);
        Assert.True(preview.Direct);
        Assert.Equal(1,preview.Focus);
    }

    [Fact]
    public async Task ShellSummaryMatchesTheFullDashboardWithoutDuplicatingAlerts()
    {
        var (s,db,_)=await ResumeFixture();
        await s.MarkRecoveryAsync(await BeginSend(s),"timeout",Ct);
        await Mutate(db,"INSERT INTO v8_jobs VALUES('nonbatch','RecoveryRequired',0,1)");
        var signal=new SignalGuardianSnapshot("healthy","ok","test",true,0,DateTimeOffset.UtcNow,new[]{"+49123"});
        var full=await s.GetDashboardAsync(signal,Ct);
        var pulse=s.GetDashboardPulse(signal,Ct);
        Assert.Equal(full.LiveSignalAccounts,pulse.LiveSignalAccounts);
        Assert.Equal(full.Scripts,pulse.Scripts);
        Assert.Equal(full.Groups,pulse.Groups);
        Assert.Equal(full.MetadataMigrated,pulse.MetadataMigrated);
        Assert.Equal("nonbatch",Assert.Single(pulse.Pending));
        Assert.Equal("timeout",Assert.Single(await s.MonitorBatchesAsync(true,Ct)).Detail);
    }
}

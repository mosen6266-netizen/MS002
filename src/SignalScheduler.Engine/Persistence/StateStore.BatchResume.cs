using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SignalScheduler.Shared;

namespace SignalScheduler.Engine.Persistence;

public sealed partial class StateStore
{
    sealed record ResumeEntry(string Key,int Index,string State,string Detail,string Account,string Group,long Updated);
    sealed record ResumeSource(ResumePreview Preview,string State,int Cursor,string Token,string GroupId,
        ScriptEditorStep[] Steps,Dictionary<int,ResumeEntry> Entries,long Due,bool Checkpoint);

    static SqliteCommand ResumeCommand(SqliteTransaction tx,string sql,params (string Name,object Value)[] args)
    {
        var cmd=tx.Connection!.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText=sql;
        foreach(var (name,value) in args)cmd.Parameters.AddWithValue(name,value);
        return cmd;
    }

    static ResumeSource ReadResume(SqliteTransaction tx,ResumePreviewRequest request,CancellationToken ct)
    {
        if(request is null || string.IsNullOrWhiteSpace(request.JobId) || request.JobId.Length>128)
            throw new ArgumentException("无效的任务编号。");
        ct.ThrowIfCancellationRequested();
        var id=request.JobId;
        string state,name,group,gid,token,json,detail,latest;
        int cursor,total;
        long due,eventId,updated;
        using(var cmd=ResumeCommand(tx,"""
            SELECT j.state,j.cursor,b.script_name,b.group_name,b.group_id,b.run_token,
                   b.steps_json,b.total_steps,b.detail,b.next_due_ms,j.updated_at,
                   COALESCE((SELECT max(id) FROM v8_event_log WHERE job_id=j.job_id),0),
                   COALESCE((SELECT event_type FROM v8_event_log WHERE job_id=j.job_id ORDER BY id DESC LIMIT 1),'')
            FROM v8_jobs j JOIN v8_live_batch_jobs b USING(job_id) WHERE j.job_id=$id
            """,("$id",id)))
        using(var r=cmd.ExecuteReader())
        {
            if(!r.Read())throw new InvalidOperationException("没有找到该群的任务，请刷新列表。");
            state=r.GetString(0);cursor=r.GetInt32(1);name=r.GetString(2);group=r.GetString(3);
            gid=r.GetString(4);token=r.GetString(5);json=r.GetString(6);total=r.GetInt32(7);
            detail=r.GetString(8);due=r.GetInt64(9);updated=r.GetInt64(10);
            eventId=r.GetInt64(11);latest=r.GetString(12);
        }
        if(state is not ("Paused" or "RecoveryRequired" or "WaitingSignal" or "Failed"))
            throw new InvalidOperationException("任务已运行、停止或完成，无法用旧的核对结果继续。");
        var steps=JsonSerializer.Deserialize<ScriptEditorStep[]>(json);
        if(steps is null || steps.Length!=total || total is <1 or >1500 || cursor<0 || cursor>total ||
           steps.Any(s=>s is null || string.IsNullOrWhiteSpace(s.Account)))
            throw new InvalidDataException("任务的原始剧本或进度损坏，无法确定下一句。请先导出诊断记录。");
        var entries=new Dictionary<int,ResumeEntry>();
        var ambiguous=false;
        using(var cmd=ResumeCommand(tx,"""
            SELECT dispatch_key,cursor,state,COALESCE(detail,''),account_id,group_id,updated_at
            FROM v8_dispatch_journal WHERE job_id=$id ORDER BY updated_at,rowid
            """,("$id",id)))
        using(var r=cmd.ExecuteReader())
        {
            while(r.Read())
            {
                var d=new ResumeEntry(r.GetString(0),r.GetInt32(1),r.GetString(2),r.GetString(3),
                    r.GetString(4),r.GetString(5),r.GetInt64(6));
                if(d.State is "Prepared" or "Sending")
                    throw new InvalidOperationException("后台还在处理这一句，请等发送结果写入后再核对。不会同时启动第二次发送。");
                if(d.Index<0 || d.Index>=total || d.Account!=steps[d.Index].Account || d.Group!=gid)
                    throw new InvalidOperationException("发送身份或目标群与原任务不一致，请先在异常恢复中核对。");
                if(d.State is "Unknown" or "RecoveryRequired")
                {
                    if(ambiguous || d.Index!=cursor)
                        throw new InvalidOperationException("另有未核对的发送记录。请先在异常恢复中逐条处理。");
                    ambiguous=true;
                }
                if(entries.TryGetValue(d.Index,out var existing) &&
                   existing.State is not ("DefinitelyNotSent" or "Cancelled" or "Failed"))
                    throw new InvalidOperationException("同一句存在多份冲突回执，已保留记录并阻止重发。");
                entries[d.Index]=d;
            }
        }
        var focus=Math.Min(cursor,total-1);
        entries.TryGetValue(focus,out var current);
        var confirmed=current?.State is "Confirmed" or "ManuallyConfirmed" or "Committed";
        if(cursor==total&&!confirmed)throw new InvalidOperationException("最后一条回执缺失，无法判断任务是否完成。");
        if(current is not null && !string.IsNullOrWhiteSpace(current.Detail) && !confirmed &&
           latest is not ("batch_safety_pause" or "batch_checkpoint_incomplete" or "startup_paused" or "daemon_restart_paused"))
            detail=current.Detail;
        var checkpoint=cursor==0;
        if(cursor>0&&entries.TryGetValue(cursor-1,out var prior))
        {
            using var check=ResumeCommand(tx,"""
                SELECT 1 FROM v8_event_log WHERE dispatch_key=$key AND job_id=$id AND
                event_type IN ('batch_step_confirmed','batch_reminder_pause','batch_completed',
                               'manual_confirmed_sent','batch_step_skipped') LIMIT 1
                """,("$key",prior.Key),("$id",id));
            checkpoint=(prior.State is "Confirmed" or "ManuallyConfirmed" or "Skipped") &&
                check.ExecuteScalar() is not null;
        }
        var direct=state=="Paused" && cursor<total && !ambiguous && !confirmed && checkpoint &&
            latest is "batch_pause" or "batch_reminder_pause" or "manual_pause";
        // Include the event high-water mark. Even a pause/resume/pause cycle within
        // the same second must invalidate an open confirmation window.
        var revision=Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new {id,token,gid,state,cursor,total,due,eventId,updated,entries,plan=Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(json)))})));
        var lines=new List<ResumeLine>();
        if(!direct)
        {
            var around=request.Around??focus;
            if(around<0 || around>=total)throw new ArgumentException("所选消息超出剧本范围。");
            var first=Math.Clamp(around-3,0,Math.Max(0,total-7));
            using var label=ResumeCommand(tx,"""
                SELECT COALESCE((SELECT label FROM v8_account_settings WHERE account=$a),
                                (SELECT label FROM v8_signal_accounts WHERE account=$a),'')
                """,("$a",""));
            for(int i=first;i<Math.Min(first+7,total);i++)
            {
                var step=steps[i];
                label.Parameters["$a"].Value=step.Account;
                var alias=label.ExecuteScalar() as string;
                var identity=string.IsNullOrWhiteSpace(alias)||alias==step.Account?step.Account:alias+" · "+step.Account;
                lines.Add(new(i,identity,step.Message,!string.IsNullOrWhiteSpace(step.Attachment),
                    StatusLabels.Delivery(entries.GetValueOrDefault(i)?.State)));
            }
        }
        return new(new(id,revision,group,name,detail,focus,total,direct,confirmed,lines),
            state,cursor,token,gid,steps,entries,due,checkpoint);
    }

    public ResumePreview PreviewResume(ResumePreviewRequest request,CancellationToken ct)
    {
        using var c=Open();
        using var tx=c.BeginTransaction(deferred:true);
        var view=ReadResume(tx,request,ct).Preview;
        tx.Commit();
        return view;
    }

    // No Signal call is made by this transaction. Only the normal runner may send,
    // following all existing timing, account, attachment and license checks.
    public ResumeResult ApplyResume(ResumeChoice choice,CancellationToken ct)
    {
        if(choice is null || choice.Decision is not ("direct" or "seen" or "retry"))
            throw new ArgumentException("请选择核对结果。");
        using var c=Open();
        using var tx=c.BeginTransaction();
        var source=ReadResume(tx,new(choice.JobId),ct);
        var view=source.Preview;
        if(choice.Revision!=view.Revision || view.Direct!=(choice.Decision=="direct"))
            throw new InvalidOperationException("核对期间任务已有变化，请刷新并重新检查。");
        var seen=choice.Decision=="seen";
        int target=choice.StartIndex;
        if(target<0 || target>view.Total || (seen?target!=view.Focus+1:target>=view.Total) ||
           (view.Direct && target!=source.Cursor) || (!seen&&view.Confirmed) ||
           (!seen&&target!=view.Focus&&!choice.ConfirmRange))
            throw new InvalidOperationException("继续位置无效，或尚未确认跳过、重复发送的范围。");
        var old=view.JobId;
        var rewind=target<view.Focus;
        var now=DateTimeOffset.UtcNow;
        var sec=now.ToUnixTimeSeconds();
        var ms=now.ToUnixTimeMilliseconds();
        var next=target==view.Total?"Completed":"Running";
        using(var other=ResumeCommand(tx,"""
            SELECT 1 FROM v8_live_batch_jobs b JOIN v8_jobs j USING(job_id)
            WHERE b.group_id=$g AND j.job_id<>$id AND j.state IN
            ('Running','Paused','RecoveryRequired','WaitingSignal','Sending','Stopping') LIMIT 1
            """,("$g",source.GroupId),("$id",old)))
            if(other.ExecuteScalar() is not null)
                throw new InvalidOperationException("该群已经存在另一项活动任务，请先核对，避免并行重发。");

        void Write(string sql,params (string,object)[] args)
        {
            using var cmd=ResumeCommand(tx,sql,args);
            if(cmd.ExecuteNonQuery()!=1)throw new InvalidOperationException("任务记录已变化，未应用本次操作。");
        }
        void Log(string job,string type,string detail,string? key=null)=>
            Write("INSERT INTO v8_event_log(job_id,dispatch_key,event_type,detail,created_at) VALUES($j,$k,$t,$d,$n)",
                ("$j",job),("$k",(object?)key??DBNull.Value),("$t",type),("$d",detail),("$n",sec));
        void Journal(string job,string token,int i,string state,string type,string note)
        {
            ct.ThrowIfCancellationRequested();
            string key;
            if(job==old && source.Entries.TryGetValue(i,out var prior))
            {
                if(prior.State is not ("RecoveryRequired" or "Unknown" or "DefinitelyNotSent" or "Cancelled" or "Failed"))
                    throw new InvalidOperationException("该条已有有效回执，未改写已确认的发送。");
                key=prior.Key;
                source.Entries[i]=prior with {State=state};
                Write("UPDATE v8_dispatch_journal SET state=$s,detail=$d,updated_at=$n WHERE dispatch_key=$k AND state=$old",
                    ("$s",state),("$d",note),("$n",sec),("$k",key),("$old",prior.State));
            }
            else
            {
                var step=source.Steps[i];
                var hash=BatchPayloadHash(step,source.GroupId);
                key=new DispatchIdentity(job,token,0,i,source.GroupId,step.Account,hash).DispatchKey;
                Write("""
                    INSERT INTO v8_dispatch_journal(dispatch_key,job_id,run_token,run_cycle,cursor,
                        group_id,account_id,payload_hash,state,detail,created_at,updated_at)
                    VALUES($k,$j,$t,0,$i,$g,$a,$h,$s,$d,$n,$n)
                    """,("$k",key),("$j",job),("$t",token),("$i",i),("$g",source.GroupId),
                    ("$a",step.Account),("$h",hash),("$s",state),("$d",note),("$n",sec));
            }
            Log(job,type,note,key);
        }
        var id=old;
        var token=source.Token;
        var due=Math.Max(ms,source.Due);
        if(source.Cursor>0 && !source.Checkpoint && source.Cursor<view.Total && !rewind)
        {
            var last=source.Entries.GetValueOrDefault(source.Cursor-1);
            if(last?.State!="Confirmed")
                throw new InvalidOperationException("上条确认记录不完整，无法安全推进。请先核对发送历史。");
            Log(id,"batch_step_confirmed","手动核对后补全此前已确认的进度，保留原始回执。",last.Key);
            due=Math.Max(due,ms+Math.Max(5,source.Steps[source.Cursor-1].DelayAfter)*1000L);
        }
        if(seen)
        {
            if(!view.Confirmed)
                Journal(id,token,view.Focus,"ManuallyConfirmed","manual_confirmed_sent",
                    $"操作者在运行任务中核对第 {view.Focus+1} 条已发出，不再重发。");
            else if(source.Entries[view.Focus].State=="Confirmed")
                Log(id,"batch_step_confirmed","人工核对已保存的发送回执，补全任务进度。",source.Entries[view.Focus].Key);
            due=Math.Max(due,ms+Math.Max(5,source.Steps[view.Focus].DelayAfter)*1000L);
        }
        else if(!view.Direct)
        {
            if(source.Entries.TryGetValue(view.Focus,out var entry) &&
               entry.State is "RecoveryRequired" or "Unknown" or "Failed" or "Cancelled")
                Journal(id,token,view.Focus,"DefinitelyNotSent","manual_confirmed_not_sent",
                    $"操作者在运行任务中核对第 {view.Focus+1} 条未发出，选择从第 {target+1} 条继续。");
            else Log(id,"manual_confirmed_not_sent",$"操作者核对第 {view.Focus+1} 条未发出，选择从第 {target+1} 条继续。");
        }
        if(rewind)
        {
            // Preserve every receipt and dispatch key of the original run. An
            // explicit replay has a new job identity and the SAME frozen script.
            id=Guid.NewGuid().ToString("N");
            token=Guid.NewGuid().ToString("N");
            var note=$"已手动选择从第 {target+1} 条重新接续，原始回执保存在历史记录。";
            Write("UPDATE v8_jobs SET state='Stopped',updated_at=$n WHERE job_id=$j",("$n",sec),("$j",old));
            Write("UPDATE v8_live_batch_jobs SET detail=$d WHERE job_id=$j",("$d",note),("$j",old));
            Log(old,"batch_stop",note+" 接续任务 "+id);
            Write("INSERT INTO v8_jobs(job_id,state,cursor,updated_at) VALUES($j,'Running',$i,$n)",
                ("$j",id),("$i",target),("$n",sec));
            Write("""
                INSERT INTO v8_live_batch_jobs(job_id,script_id,script_name,group_id,group_name,run_token,
                    steps_json,total_steps,next_due_ms,detail,created_at)
                SELECT $j,script_id,script_name,group_id,group_name,$t,steps_json,total_steps,$due,$d,$n
                    FROM v8_live_batch_jobs WHERE job_id=$old
                """,("$j",id),("$t",token),("$due",due),("$d",note),("$n",sec),("$old",old));
            Log(id,"batch_replay",note+" 原任务 "+old);
        }
        if(!seen)
            for(int i=rewind?0:view.Focus;i<target;i++)
                Journal(id,token,i,"Skipped","batch_step_skipped",$"人工选择从第 {target+1} 条开始，本次不发送第 {i+1} 条。");

        using(var receipt=ResumeCommand(tx,"SELECT MAX(updated_at) FROM v8_dispatch_journal WHERE job_id=$j AND state IN ('Confirmed','ManuallyConfirmed')",("$j",old)))
            if(receipt.ExecuteScalar() is long last)due=Math.Max(due,last*1000+5000);
        var detail=next=="Completed"?"最后一条已核实，任务已完成。":
            $"已{(view.Direct?"手动继续":"核对进度")}，从第 {target+1} 条继续。";
        Write("UPDATE v8_jobs SET cursor=$i,state=$s,updated_at=$n WHERE job_id=$j",
            ("$i",target),("$s",next),("$n",sec),("$j",id));
        Write("UPDATE v8_live_batch_jobs SET next_due_ms=$due,detail=$d WHERE job_id=$j",
            ("$due",next=="Completed"?0:due),("$d",detail),("$j",id));
        Log(id,next=="Completed"?"batch_completed":"batch_resume",detail);
        ct.ThrowIfCancellationRequested();
        tx.Commit();
        return new(id,next,target,detail);
    }
}

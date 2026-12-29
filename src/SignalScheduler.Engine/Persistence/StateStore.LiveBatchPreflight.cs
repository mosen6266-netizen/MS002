using Microsoft.Data.Sqlite;
using SignalScheduler.Shared;

namespace SignalScheduler.Engine.Persistence;

public sealed partial class StateStore
{
    /// <summary>
    /// A non-dispatching inspection of the exact selected script and groups.
    /// Never creates jobs, changes script contents, imports legacy media, or
    /// sends messages. StartLiveBatchAsync remains the final authority.
    /// </summary>
    public async Task<LiveBatchPreflightResult> PreflightLiveBatchAsync(
        LiveBatchPreflightRequest request,CancellationToken ct)
    {
        if(request is null || string.IsNullOrWhiteSpace(request.ScriptId) ||
           request.GroupIds is null || request.GroupIds.Count is <1 or >20 ||
           request.GroupIds.Any(g=>string.IsNullOrWhiteSpace(g) || g.Length>512))
            throw new ArgumentException("请选择剧本及 1～20 个群组。");

        var issues=new List<LiveBatchPreflightIssue>();
        void Error(string message)=>issues.Add(new("错误",message));
        void Warn(string message)=>issues.Add(new("提醒",message));

        var groups=request.GroupIds.Distinct(StringComparer.Ordinal).ToArray();
        if(groups.Length!=request.GroupIds.Count)
            Warn("选中的群组有重复，启动时只会为每个群建立一个任务。");

        var script=await ReadEditorScriptAsync(request.ScriptId,ct);
        if(script.Steps.Count>1500)
            Error("剧本超过 1500 条的编辑上限。");

        var sendable=new List<ScriptEditorStep>();
        foreach(var step in script.Steps)
        {
            var position=step.Position+1;
            var hasText=!string.IsNullOrWhiteSpace(step.Message);
            var hasImage=!string.IsNullOrWhiteSpace(step.Attachment);
            if((step.Message?.Length??0)>16000)
                Error($"第 {position} 条消息超过文字长度限制。");
            if(!hasText && !hasImage)continue;
            if(!hasImage)
            {
                sendable.Add(step);
                continue;
            }
            if(!step.Attachment.StartsWith("img:",StringComparison.Ordinal))
            {
                Warn($"第 {position} 条仍引用旧版图片路径，启动前需要检查能否迁移。");
                // Old media may still exist and be safely migrated by the
                // existing final media inspection. Count it as potential content,
                // not proof of a valid image or a completed import.
                sendable.Add(step);
                continue;
            }
            try
            {
                await LookupImageAsync(new ImageLookupRequest(step.Attachment),ct);
                sendable.Add(step);
            }
            catch(Exception ex) when(ex is IOException or ArgumentException or
                UnauthorizedAccessException)
            {
                Warn($"第 {position} 条图片丢失或损坏，需要重新导入；"+
                    (hasText?"启动时可保留文字。":"该条只有图片，可能被跳过。"));
                if(hasText)sendable.Add(step);
            }
        }
        if(sendable.Count==0)Error("剧本没有确定可以发送的文字或有效图片。");

        // Read-only queries mirror the account membership and job conflict
        // conditions that the transactional start command checks again.
        await using var c=Open();
        var senderLabels=await ReadSenderLabelsAsync(c,null,ct);
        var archived=ReadArchivedGroupIds(c,null);
        for(var i=0;i<groups.Length;i++)
        {
            var groupId=groups[i];
            string groupName=$"所选群组 {i+1}";
            try
            {
                var senders=await CheckGroupSendersAsync(c,null,groupId,groupName,sendable,senderLabels,ct);
                groupName=senders.Name;
                if(archived.Contains(groupId))
                {
                    Error($"群「{groupName}」已在本机归档，请先移出归档。");
                    continue;
                }
                if(senders.Problem is not null)Error(senders.Problem);
                // A fresh database has no batch jobs table yet; absence
                // means no conflict, not a failing health check.
                await using(var q=c.CreateCommand())
                {
                    q.CommandText="""
                        SELECT 1 FROM sqlite_master
                        WHERE type='table' AND name='v8_live_batch_jobs' LIMIT 1;
                        """;
                    if(await q.ExecuteScalarAsync(ct) is not null)
                    {
                        q.CommandText="""
                            SELECT 1 FROM v8_jobs j
                            JOIN v8_live_batch_jobs b ON b.job_id=j.job_id
                            WHERE b.group_id=$g AND j.state IN
                                ('Running','Paused','Sending','RecoveryRequired','WaitingSignal','Stopping')
                            LIMIT 1;
                            """;
                        q.Parameters.AddWithValue("$g",groupId);
                        if(await q.ExecuteScalarAsync(ct) is not null)
                            Error($"群「{groupName}」已有未结束的任务，请先处理。");
                    }
                }
            }
            catch(SqliteException)
            {
                Error($"群「{groupName}」的账号或任务目录尚未就绪，请刷新后重试。");
            }
        }

        return new LiveBatchPreflightResult(script.Name,groups.Length,sendable.Count,
            issues,!issues.Any(x=>x.Level=="错误"));
    }
}

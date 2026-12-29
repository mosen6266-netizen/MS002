using SignalScheduler.Shared;
using Microsoft.Data.Sqlite;

namespace SignalScheduler.Engine.Persistence;

public sealed partial class StateStore
{
    /// <summary>
    /// Read all locally known account labels, including inactive accounts.
    /// Keeping inactive identities in the label catalog lets an older script
    /// referencing one of them resolve its duplicate-label replacement when
    /// the replacement is a current member of the selected group.
    /// </summary>
    private static async Task<IReadOnlyDictionary<string,string>> ReadSenderLabelsAsync(
        SqliteConnection connection,SqliteTransaction? transaction,CancellationToken ct)
    {
        var labels=new Dictionary<string,string>(StringComparer.Ordinal);
        await using var query=connection.CreateCommand();
        query.Transaction=transaction;
        query.CommandText="""
            SELECT a.account, COALESCE(NULLIF(pref.label,''),NULLIF(a.label,''),a.account)
            FROM v8_signal_accounts a
            LEFT JOIN v8_account_settings pref ON pref.account=a.account;
            """;
        await using var reader=await query.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct))
            labels[reader.GetString(0)]=reader.GetString(1).Trim();
        return labels;
    }

    sealed record GroupSenders(string Name,bool Available,Dictionary<string,string> Resolved,string? Problem);

    // Use one rule for preview and transactional start. Keep the display name
    // even when all members are offline. Resolve once per distinct role.
    static async Task<GroupSenders> CheckGroupSendersAsync(SqliteConnection c,SqliteTransaction? tx,
        string groupId,string fallback,IEnumerable<ScriptEditorStep> steps,
        IReadOnlyDictionary<string,string> labels,CancellationToken ct)
    {
        string? name=null;
        var eligible=new List<string>();
        await using var q=c.CreateCommand();
        q.Transaction=tx;
        q.CommandText="""
            SELECT g.name, CASE WHEN g.is_member=1 AND a.enabled=1 AND a.online=1
                     AND COALESCE(pref.enabled,1)=1 THEN a.account END
            FROM v8_signal_groups g
            LEFT JOIN v8_signal_accounts a ON a.account=g.account
            LEFT JOIN v8_account_settings pref ON pref.account=a.account
            WHERE g.group_id=$g ORDER BY g.account
            """;
        q.Parameters.AddWithValue("$g",groupId);
        await using(var reader=await q.ExecuteReaderAsync(ct))
        {
            while(await reader.ReadAsync(ct))
            {
                if(name is null && !string.IsNullOrWhiteSpace(reader.GetString(0)))
                    name=reader.GetString(0);
                if(!reader.IsDBNull(1))eligible.Add(reader.GetString(1));
            }
        }
        name??=fallback;
        var resolved=new Dictionary<string,string>(StringComparer.Ordinal);
        var missing=new List<string>();
        foreach(var role in steps.GroupBy(s=>s.Account,StringComparer.Ordinal))
        {
            var account=SenderRoleSelector.Resolve(role.Key,eligible,labels);
            if(account is not null)
            {
                resolved[role.Key]=account;
                continue;
            }
            var sender=role.Key;
            string identity;
            if(SenderRoleSelector.TryGetLabel(sender,out var label))identity=$"备注「{label}」";
            else if(SenderRoleSelector.IsUnassigned(sender))
                identity=$"待指定身份 {sender[SenderRoleSelector.UnassignedPrefix.Length..]}（请在剧本中选择账号）";
            else if(string.IsNullOrWhiteSpace(sender))identity="默认账号";
            else if(labels.TryGetValue(sender,out var known) && known!=sender)identity=$"备注「{known}」";
            else identity="指定账号（尾号 "+sender[^Math.Min(4,sender.Length)..]+"）";
            var count=role.Count();
            var position=count>1?$"首次在第 {role.First().Position+1} 条，共 {count} 条":$"第 {role.First().Position+1} 条";
            missing.Add($"  •  {identity}    {position}");
        }
        var problem=missing.Count>0
            ?$"群「{name}」缺少可用的发送身份\n"+string.Join("\n",missing)+
             "\n请确认对应账号或同备注账号已登录、已启用并加入该群。"
            :eligible.Count==0?$"群「{name}」没有已加入且在线、已启用的账号。":null;
        return new(name,eligible.Count>0,resolved,problem);
    }
}

namespace SignalScheduler.Shared;

/// <summary>
/// Keep portable sender remarks independent of the local account catalog.
/// A group-specific sender is selected only at preflight and start.
/// </summary>
public static class PortableAccountMapping
{
    public static ScriptSaveRequest[] ToRemarks(
        IReadOnlyList<ScriptSaveRequest> scripts,
        IReadOnlyList<ManagedAccount> accounts)
    {
        var byId=accounts.ToDictionary(x=>x.Account,StringComparer.Ordinal);
        var used=scripts.SelectMany(x=>x.Steps).Select(x=>x.Account)
            .Where(x=>!string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.Ordinal).ToArray();
        var names=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var id in used)
        {
            // A role imported on this machine can be backed up again even
            // before any Signal account has been linked.
            if(SenderRoleSelector.TryGetLabel(id,out var role))
            {
                names[id]=role;
                continue;
            }
            if(SenderRoleSelector.IsUnassigned(id))
                throw new InvalidDataException("旧版剧本有待指定的发送身份，请选好对应账号再导出。");
            if(!byId.TryGetValue(id,out var entry) ||
               string.IsNullOrWhiteSpace(entry.Label) ||
               entry.Label.Trim()==id)
                throw new InvalidDataException("存在没有设置独立备注的发言账号，请先在账号管理中设置备注。");
            var label=entry.Label.Trim();
            if(accounts.Count(x=>string.Equals(x.Label.Trim(),label,StringComparison.Ordinal))!=1)
                throw new InvalidDataException("账号备注重复："+label+"。请先使用唯一备注。");
            names[id]=label;
        }
        return scripts.Select(x=>x with{
            ScriptId=null,Revision=0,TargetGroupId="",
            Steps=x.Steps.Select(step=>step with{
                Account=string.IsNullOrWhiteSpace(step.Account)?"":names[step.Account]
            }).ToArray()
        }).ToArray();
    }

    public static ScriptSaveRequest[] ImportCopies(
        IReadOnlyList<ScriptSaveRequest> scripts,int version)
    {
        if(version is not (1 or 2))throw new InvalidDataException("不支持此备份格式版本。");
        var senders=new Dictionary<string,string>(StringComparer.Ordinal);
        string ImportSender(string? value)
        {
            if(value is null)throw new InvalidDataException("剧本缺少发送身份字段。");
            if(string.IsNullOrWhiteSpace(value))return "";
            if(senders.TryGetValue(value,out var cached))return cached;
            // V1 carries foreign phone ids, never portable labels. Retain
            // distinct slots without using the number or the default sender.
            var sender=version==2?SenderRoleSelector.ForLabel(value):
                SenderRoleSelector.UnassignedPrefix+(senders.Count+1);
            senders[value]=sender;
            return sender;
        }
        return scripts.Select(x=>x with{
            ScriptId=null,Revision=0,TargetGroupId="",
            Steps=x.Steps.Select((step,i)=>step with{
                Position=i,Account=ImportSender(step.Account)
            }).ToArray()
        }).ToArray();
    }
}

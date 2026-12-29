using Microsoft.Data.Sqlite;
using SignalScheduler.Shared;

namespace SignalScheduler.Engine.Persistence;

public sealed partial class StateStore
{
    // A local display preference keyed by group id, independent of memberships,
    // account sync, saved groups and already running tasks.
    static HashSet<string> ReadArchivedGroupIds(SqliteConnection c,SqliteTransaction? tx)
    {
        using var query=c.CreateCommand();
        query.Transaction=tx;
        query.CommandText="SELECT group_id FROM v8_group_archive";
        var ids=new HashSet<string>(StringComparer.Ordinal);
        using var reader=query.ExecuteReader();
        while(reader.Read())ids.Add(reader.GetString(0));
        return ids;
    }

    public async Task<int> SetGroupArchiveAsync(GroupArchiveRequest request,CancellationToken ct)
    {
        if(request?.GroupIds is not {Count:>0} ||
           request.GroupIds.Any(x=>string.IsNullOrWhiteSpace(x)||x.Length>512))
            throw new ArgumentException("请选择要整理的群组。");
        var ids=request.GroupIds.Distinct(StringComparer.Ordinal).ToArray();
        var catalog=await GetAccountGroupOverviewAsync(ct);
        var known=catalog.Groups.Select(g=>g.GroupId).ToHashSet(StringComparer.Ordinal);
        if(ids.Any(id=>!known.Contains(id)))
            throw new InvalidOperationException("群组目录已变化。本次未更改归档，请刷新后重试。");

        using var c=Open();
        using var tx=c.BeginTransaction();
        using var cmd=c.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText=request.Archived
            ?"INSERT OR IGNORE INTO v8_group_archive(group_id,archived_at) VALUES($g,$n)"
            :"DELETE FROM v8_group_archive WHERE group_id=$g";
        var idParam=cmd.Parameters.Add("$g",SqliteType.Text);
        if(request.Archived)cmd.Parameters.AddWithValue("$n",DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        foreach(var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            idParam.Value=id;
            cmd.ExecuteNonQuery();
        }
        ct.ThrowIfCancellationRequested();
        tx.Commit();
        return ids.Length;
    }
}

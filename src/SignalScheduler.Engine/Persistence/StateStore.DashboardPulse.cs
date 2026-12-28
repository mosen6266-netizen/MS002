using SignalScheduler.Shared;

namespace SignalScheduler.Engine.Persistence;

public sealed partial class StateStore
{
    // Five-second shell refresh: no script bodies, account directory or group
    // membership rows cross the UI pipe. Keep the old dashboard for diagnostics.
    public DashboardPulse GetDashboardPulse(SignalGuardianSnapshot signal,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var c=Open();
        using var tx=c.BeginTransaction(deferred:true);
        using var cmd=c.CreateCommand();
        cmd.Transaction=tx;
        var tables=new HashSet<string>(StringComparer.Ordinal);
        cmd.CommandText="SELECT name FROM sqlite_master WHERE type='table'";
        using(var rows=cmd.ExecuteReader())while(rows.Read())tables.Add(rows.GetString(0));

        var legacy=tables.Contains("accounts")&&tables.Contains("groups")&&tables.Contains("scripts");
        cmd.CommandText="SELECT value FROM v8_schema WHERE key='v7_metadata_migration'";
        var migrated=cmd.ExecuteScalar() as string=="complete-v1";
        var groups=new List<string>();
        if(tables.Contains("v8_groups"))
            groups.Add("SELECT group_id FROM (SELECT group_id FROM v8_groups ORDER BY name,legacy_id LIMIT 500)");
        if(tables.Contains("v8_signal_groups"))
            groups.Add("SELECT group_id FROM (SELECT group_id FROM v8_signal_groups ORDER BY name,account LIMIT 2000)");
        cmd.CommandText=groups.Count==0?"SELECT 0":
            "SELECT count(DISTINCT group_id) FROM ("+string.Join(" UNION ALL ",groups)+")";
        var groupCount=Convert.ToInt32(cmd.ExecuteScalar());
        cmd.CommandText=tables.Contains("v8_editor_scripts")?"SELECT min(300,count(*)) FROM v8_editor_scripts":
            tables.Contains("v8_scripts")?"SELECT min(300,count(*)) FROM v8_scripts":"SELECT 0";
        var scripts=Convert.ToInt32(cmd.ExecuteScalar());
        var pending=new List<string>();
        if(tables.Contains("v8_legacy_jobs"))
        {
            cmd.CommandText="""
                SELECT legacy_id FROM (SELECT legacy_id,mapped_state,recovery_needed FROM v8_legacy_jobs
                    ORDER BY legacy_id DESC LIMIT 200)
                WHERE mapped_state='RecoveryRequired' OR recovery_needed<>0
                """;
            using var rows=cmd.ExecuteReader();
            while(rows.Read())pending.Add("legacy:"+rows.GetInt64(0));
        }
        // Batch alerts include the group and reason. Keep generic alerts only
        // for other job types, so one incident no longer opens two dialogs.
        cmd.CommandText="SELECT job_id FROM v8_jobs j WHERE state='RecoveryRequired'"+
            (tables.Contains("v8_live_batch_jobs")?
                " AND NOT EXISTS(SELECT 1 FROM v8_live_batch_jobs b WHERE b.job_id=j.job_id)":"");
        using(var rows=cmd.ExecuteReader())while(rows.Read())pending.Add(rows.GetString(0));
        tx.Commit();
        return new(signal.State,signal.Detail,signal.SignalCliVersion,signal.LiveAccounts.Count,
            legacy,migrated,groupCount,scripts,pending);
    }
}

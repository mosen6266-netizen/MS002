using System.Text.Json;
using SignalScheduler.Engine;
using SignalScheduler.Engine.Persistence;
using SignalScheduler.Shared;
using Xunit;

namespace SignalScheduler.Migration.Tests;

public sealed partial class LiveBatchTests
{
    static SignalGroupCatalogItem Member(string account,string group,string name)=>
        new(account,group,name,true,Array.Empty<string>());

    [Fact]
    public async Task LocalArchiveIsIdBasedAndSurvivesResyncRenameAndRestart()
    {
        var (s,db)=await NewStoreAsync();
        await SeedAsync(s);
        Assert.Equal(1,await s.SetGroupArchiveAsync(new(new[]{"g1","g1"},true),Ct));
        var entries=new[]{Member("+49123","g1","改名后"),Member("+49123","g2","改名后"),
            Member("+49124","g1","改名后")};
        var phones=new[]{"+49123","+49124"};
        await s.SyncSignalCatalogAsync(phones,entries,phones,Ct);
        var reopened=new StateStore(RuntimePaths.ForTesting(Path.GetDirectoryName(db)!,db));
        await reopened.InitializeAsync(Ct);
        var groups=(await reopened.GetAccountGroupOverviewAsync(Ct)).Groups;
        var first=Assert.Single(groups,x=>x.GroupId=="g1");
        Assert.True(first.Archived);
        Assert.True(first.Selected);
        Assert.Equal("改名后",first.Name);
        Assert.Equal(2,first.MemberAccounts);
        Assert.False(Assert.Single(groups,x=>x.GroupId=="g2").Archived);
        Assert.Equal("3",await ScalarAsync(db,"SELECT COUNT(*) FROM v8_signal_groups WHERE is_member=1"));
        Assert.Equal(1,await reopened.SetGroupArchiveAsync(new(new[]{"g1"},false),Ct));
        Assert.All((await s.GetAccountGroupOverviewAsync(Ct)).Groups,g=>Assert.False(g.Archived));
    }

    [Fact]
    public async Task ArchiveOperationsAreAtomicIndependentOfSendingLimitAndLocalOnly()
    {
        var (s,db)=await NewStoreAsync();
        var ids=Enumerable.Range(0,53).Select(i=>"local-"+i).ToArray();
        await s.SyncSignalCatalogAsync(new[]{"a"},ids.Select(id=>Member("a",id,id)).ToArray(),new[]{"a"},Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>s.SetGroupArchiveAsync(
            new(new[]{ids[0],"expired"},true),Ct));
        Assert.Equal("0",await ScalarAsync(db,"SELECT COUNT(*) FROM v8_group_archive"));
        Assert.Equal(53,await s.SetGroupArchiveAsync(new(ids,true),Ct));
        Assert.Equal(53,await s.SetGroupArchiveAsync(new(ids,true),Ct));
        Assert.Equal("53",await ScalarAsync(db,"SELECT COUNT(*) FROM v8_group_archive"));
        await s.SetGroupArchiveAsync(new(ids.Skip(2).ToArray(),false),Ct);
        Assert.Equal("2",await ScalarAsync(db,"SELECT COUNT(*) FROM v8_group_archive"));
        Assert.Equal("53",await ScalarAsync(db,"SELECT COUNT(*) FROM v8_signal_groups WHERE is_member=1"));
    }

    [Fact]
    public async Task ArchivingAfterPreflightBlocksEntireStaleStartButDoesNotStopExistingJobs()
    {
        var (s,db)=await NewStoreAsync();
        await SeedAsync(s);
        var script=await MakeScriptAsync(s,new[]{Step(0,"通知")});
        var both=new[]{"g1","g2"};
        Assert.True((await s.PreflightLiveBatchAsync(new(script.ScriptId,both),Ct)).CanStart);
        await s.SetGroupArchiveAsync(new(new[]{"g2"},true),Ct);
        var result=await s.PreflightLiveBatchAsync(new(script.ScriptId,both),Ct);
        Assert.False(result.CanStart);
        Assert.Contains(result.Issues,x=>x.Message.Contains("归档"));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>s.StartLiveBatchAsync(
            new(script.ScriptId,both,true),Ct));
        Assert.Equal("0",await ScalarAsync(db,"SELECT COUNT(*) FROM v8_live_batch_jobs"));
        await s.SetGroupArchiveAsync(new(new[]{"g2"},false),Ct);
        await s.StartLiveBatchAsync(new(script.ScriptId,both,true),Ct);
        await s.SetGroupArchiveAsync(new(both,true),Ct);
        Assert.Equal(2,(await s.FindDueLiveBatchAsync(long.MaxValue,20,Ct)).Count);
        Assert.Equal("0",await ScalarAsync(db,"SELECT COUNT(*) FROM v8_dispatch_journal"));
    }

    [Fact]
    public async Task ZipWithoutAccountsCanBeSavedThenMatchedInDifferentGroupsAtLaunch()
    {
        var (s,db)=await NewStoreAsync();
        var zip=Path.Combine(Path.GetDirectoryName(db)!,"portable.zip");
        var source=new ScriptSaveRequest("external","活动通知","external-group",6,
            new[]{Step(0,"第一句",true) with{Account="主持人",DelayAfter=14,TypingSeconds=3},
                Step(1,"第二句")});
        ScriptBundleArchive.Create(zip,new[]{source},new Dictionary<string,string>());
        var archive=ScriptBundleArchive.ExtractValidated(zip,Path.Combine(Path.GetDirectoryName(db)!,"staging"));
        var imported=PortableAccountMapping.ImportCopies(archive.Scripts,archive.Version).Single();
        var saved=await s.SaveEditorScriptAsync(imported,Ct);
        var doc=await s.ReadEditorScriptAsync(saved.ScriptId,Ct);
        Assert.Equal("role:主持人",doc.Steps[0].Account);
        Assert.True(doc.Steps[0].PauseAfter);
        Assert.Equal(14,doc.Steps[0].DelayAfter);
        Assert.Equal(3,doc.Steps[0].TypingSeconds);
        Assert.Empty(doc.TargetGroupId);
        Assert.Empty((await s.GetAccountGroupOverviewAsync(Ct)).Accounts);
        var groups=new[]{"one","two"};
        var members=new[]{Member("a","one","群一"),Member("b","two","群二")};
        var phones=new[]{"a","b"};
        await s.SyncSignalCatalogAsync(phones,members,phones,Ct);
        await s.UpdateManagedAccountAsync(new("a","主持人",true,0),Ct);
        var result=await s.PreflightLiveBatchAsync(new(doc.ScriptId,groups),Ct);
        Assert.False(result.CanStart);
        var issue=Assert.Single(result.Issues);
        Assert.Contains("群二",issue.Message);
        Assert.Contains("主持人",issue.Message);
        await Assert.ThrowsAsync<ArgumentException>(()=>s.StartLiveBatchAsync(new(doc.ScriptId,groups,true),Ct));
        Assert.Equal("0",await ScalarAsync(db,"SELECT COUNT(*) FROM v8_live_batch_jobs"));
        await s.UpdateManagedAccountAsync(new("b","主持人",true,0),Ct);
        Assert.True((await s.PreflightLiveBatchAsync(new(doc.ScriptId,groups),Ct)).CanStart);
        await s.StartLiveBatchAsync(new(doc.ScriptId,groups,true),Ct);
        foreach(var member in members)
        {
            var json=await ScalarAsync(db,$"SELECT steps_json FROM v8_live_batch_jobs WHERE group_id='{member.GroupId}'");
            Assert.All(JsonSerializer.Deserialize<ScriptEditorStep[]>(json!)!,row=>Assert.Equal(member.Account,row.Account));
        }
    }

    [Fact]
    public async Task MissingRolesAreListedOncePerGroupEvenWithoutOnlineMembers()
    {
        var (s,db)=await NewStoreAsync();
        await SeedAsync(s);
        var script=await MakeScriptAsync(s,Enumerable.Range(0,26).Select(i=>
            Step(i,"内容") with{Account=SenderRoleSelector.ForLabel($"发言人-{i%13:D2}")}).ToArray());
        await s.SyncSignalCatalogAsync(Array.Empty<string>(),Array.Empty<SignalGroupCatalogItem>(),Array.Empty<string>(),Ct);
        var check=await s.PreflightLiveBatchAsync(new(script.ScriptId,new[]{"g1","g2"}),Ct);
        Assert.False(check.CanStart);
        Assert.Equal(2,check.Issues.Count);
        foreach(var issue in check.Issues)
            for(int i=0;i<13;i++)
                Assert.Equal(2,issue.Message.Split($"发言人-{i:D2}").Length);
        Assert.Contains("群 0",check.Issues[0].Message);
        Assert.Contains("群 1",check.Issues[1].Message);
        Assert.Equal("0",await ScalarAsync(db,"SELECT COUNT(*) FROM v8_jobs"));
    }

    [Fact]
    public async Task AccountRenamedAfterCheckCannotStartUnderTheWrongRole()
    {
        var (s,db)=await NewStoreAsync();
        await SeedAsync(s);
        await s.UpdateManagedAccountAsync(new("+49123","主讲",true,0),Ct);
        var script=await MakeScriptAsync(s,new[]{Step(0,"内容") with{Account="role:主讲"}});
        var groups=new[]{"g1"};
        Assert.True((await s.PreflightLiveBatchAsync(new(script.ScriptId,groups),Ct)).CanStart);
        await s.UpdateManagedAccountAsync(new("+49123","主讲助理",true,1),Ct);
        var ex=await Assert.ThrowsAsync<ArgumentException>(()=>s.StartLiveBatchAsync(new(script.ScriptId,groups,true),Ct));
        Assert.Contains("主讲",ex.Message);
        Assert.Equal("0",await ScalarAsync(db,"SELECT COUNT(*) FROM v8_jobs"));
    }
}

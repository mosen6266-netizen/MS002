using System.IO.Compression;
using System.Text.Json;
using SignalScheduler.Shared;
using Xunit;

namespace SignalScheduler.Migration.Tests;

public sealed class PortableAccountMappingTests
{
    static ManagedAccount Account(string id,string label)=>
        new(id,label,true,true,1);

    static ScriptSaveRequest Script()=>new(
        "source-id","跨电脑完整剧本","source-computer-group-id",7,
        new[]{
            new ScriptEditorStep(0,"+491111","第一句","",false,"",15,5),
            new ScriptEditorStep(1,"+492222","第二句","",true,"请人工确认后继续",65,9),
            new ScriptEditorStep(2,"","默认成员消息","",false,"",6,4)
        });

    [Fact]
    public void ImportedRemarksRemainPortableAndKeepEverySetting()
    {
        var source=new[]{Account("+491111","角色A"),Account("+492222","角色B")};
        var portable=PortableAccountMapping.ToRemarks(new[]{Script()},source);
        Assert.Equal("角色A",portable[0].Steps[0].Account);
        Assert.Equal("角色B",portable[0].Steps[1].Account);
        Assert.Equal("",portable[0].Steps[2].Account);
        Assert.Equal("",portable[0].TargetGroupId);
        var restored=PortableAccountMapping.ImportCopies(portable,2);
        Assert.Equal("role:角色A",restored[0].Steps[0].Account);
        Assert.Equal("role:角色B",restored[0].Steps[1].Account);
        Assert.Equal("",restored[0].Steps[2].Account);
        Assert.Equal(Script().Steps[1].ReminderText,restored[0].Steps[1].ReminderText);
        Assert.True(restored[0].Steps[1].PauseAfter);
        Assert.Equal(65,restored[0].Steps[1].DelayAfter);
        Assert.Equal(9,restored[0].Steps[1].TypingSeconds);
        Assert.Null(restored[0].ScriptId);
        Assert.Equal("",restored[0].TargetGroupId);
    }

    [Fact]
    public void ImportedRolesCanBeReexportedWithoutAnyLocalAccountOrWithDuplicates()
    {
        var portable=PortableAccountMapping.ToRemarks(new[]{Script()},
            new[]{Account("+491111","角色A"),Account("+492222","角色B")});
        var copy=PortableAccountMapping.ImportCopies(portable,2);
        var again=PortableAccountMapping.ToRemarks(copy,Array.Empty<ManagedAccount>());
        Assert.Equal(portable.Single().Steps,again.Single().Steps);
        var duplicate=PortableAccountMapping.ToRemarks(copy,new[]{
            Account("x","角色A"),Account("y","角色A")});
        Assert.Equal(portable.Single().Steps,duplicate.Single().Steps);
    }

    [Fact]
    public void LegacyNumbersNeverBecomeLocalOrDefaultSenders()
    {
        var copy=PortableAccountMapping.ImportCopies(new[]{Script()},1).Single();
        Assert.Equal("unassigned:1",copy.Steps[0].Account);
        Assert.Equal("unassigned:2",copy.Steps[1].Account);
        Assert.Equal("",copy.Steps[2].Account);
        Assert.DoesNotContain("+49",JsonSerializer.Serialize(copy));
        Assert.Null(SenderRoleSelector.Resolve(copy.Steps[0].Account,new[]{"+491111"},
            new Dictionary<string,string>()));
        Assert.Throws<InvalidDataException>(()=>PortableAccountMapping.ToRemarks(
            new[]{copy},Array.Empty<ManagedAccount>()));
    }

    [Fact]
    public void NumericRemarkCannotImpersonateAnUnlabeledLocalAccount()
    {
        var copy=PortableAccountMapping.ImportCopies(new[]{Script()},2).Single();
        Assert.Null(SenderRoleSelector.Resolve(copy.Steps[0].Account,new[]{"+491111"},
            new Dictionary<string,string>{{"+491111","+491111"}}));
    }

    [Fact]
    public void ExportRejectsUnlabeledAndDuplicateSourceAccounts()
    {
        Assert.Throws<InvalidDataException>(()=>PortableAccountMapping.ToRemarks(
            new[]{Script()},new[]{Account("+491111","+491111"),
                Account("+492222","角色B")}));
        Assert.Throws<InvalidDataException>(()=>PortableAccountMapping.ToRemarks(
            new[]{Script()},new[]{Account("+491111","角色A"),
                Account("+492222","角色A")}));
    }

    [Fact]
    public void ZipManifestContainsOnlyRemarksAndNeverSourceAccountOrGroupIds()
    {
        var root=Path.Combine(Path.GetTempPath(),"ms002-portable-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var portable=PortableAccountMapping.ToRemarks(new[]{Script()},
                new[]{Account("+491111","角色A"),Account("+492222","角色B")});
            var zip=Path.Combine(root,"portable.zip");
            ScriptBundleArchive.Create(zip,portable,
                new Dictionary<string,string>());
            using(var archive=ZipFile.OpenRead(zip))
            using(var reader=new StreamReader(archive.GetEntry("manifest.json")!.Open()))
            {
                var json=reader.ReadToEnd();
                using var document=JsonDocument.Parse(json);
                var actualSteps=document.RootElement.GetProperty("Scripts")[0]
                    .GetProperty("Steps");
                Assert.Equal("角色A",actualSteps[0].GetProperty("Account").GetString());
                Assert.Equal("角色B",actualSteps[1].GetProperty("Account").GetString());
                Assert.Equal("请人工确认后继续",
                    actualSteps[1].GetProperty("ReminderText").GetString());
                Assert.DoesNotContain("+491111",json);
                Assert.DoesNotContain("+492222",json);
                Assert.DoesNotContain("source-computer-group-id",json);
                Assert.DoesNotContain("source-id",json);
                Assert.Equal(2,document.RootElement.GetProperty("Version").GetInt32());
            }
        }
        finally{Directory.Delete(root,true);}
    }
}

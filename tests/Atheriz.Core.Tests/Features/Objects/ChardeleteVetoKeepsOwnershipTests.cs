using Atheriz.Core.Commands;
using Atheriz.Core.Globals;
using Atheriz.Core.Objects;
using Atheriz.Core.Tests;

namespace Atheriz.Core.Tests.Features.Objects;

[Collection("Ported")]
public sealed class ChardeleteVetoKeepsOwnershipTests
{
    private sealed class VetoCharacter : GameObject
    {
        public override bool AtDelete(GameObject? caller) => false;
    }

    private static void Run(GameObject caller, string text)
    {
        var job = CommandDispatcher.DispatchLoggedIn(caller, text, immediate: true);
        Assert.NotNull(job);
        job!.Func(job.Caller, job.Args);
    }

    [Fact]
    public void ChardeleteConfirm_VetoedDelete_KeepsOwnershipAndReportsAborted()
    {
        using var env = GlobalTestEnv.Enter();
        var account = Account.Create("vetoacc", "password1");
        var target = new VetoCharacter { Name = "vetochar" };
        ObjectRegistry.AddObject(target);
        account.AddCharacter(target);
        var player = GameObject.Create("vetoplayer", isPc: true);
        ObjectRegistry.AddObject(player);
        account.AddCharacter(player);
        player.Session = new Session(account: account);

        Run(player, "chardelete --confirm vetochar");

        Assert.Contains(target.Id, account.Characters);
        Assert.NotNull(ObjectRegistry.GetSingle(target.Id));
        Assert.False(target.IsDeleted);
        var messages = string.Join("\n", player.PeekMessages());
        Assert.Contains("Deletion aborted.", messages);
        Assert.DoesNotContain("Deleted character", messages);
    }
}

using Atheriz.Core.Commands;
using Atheriz.Core.Commands.LoggedIn;
using Atheriz.Core.Globals;
using Atheriz.Core.Objects;

namespace Atheriz.Core.Tests.Features.Commands;

// Glued single-character aliases ('hello) dispatch to the glued verb
// with the remainder as its text.
[Collection("Ported")]
public sealed class GluedAliasDispatchTests
{
    private static GameObject MakeHero(string name = "hero")
    {
        ObjectRegistry.ClearAll();
        var hero = GameObject.Create(name, isPc: true);
        ObjectRegistry.AddObject(hero);
        hero.ClearMessages();
        return hero;
    }

    [Fact]
    public void Dispatcher_GluedQuoteAlias_SaysGluedText()
    {
        // The flattened chain still resolves a glued single-char alias: 'hi
        // reaches say with the remainder as its text.
        var hero = MakeHero();
        try
        {
            var job = CommandDispatcher.DispatchLoggedIn(hero, "'hello", immediate: true);
            Assert.NotNull(job);
            job!.Func(job.Caller, job.Args);
            Assert.Contains("hello", string.Join("\n", hero.PeekMessages()));
        }
        finally { ObjectRegistry.ClearAll(); }
    }

    private sealed class CaptureCommand(string key) : Command
    {
        public override string Key => key;
        public override bool UseParser => false;
        public (string Alias, string Arguments)? Invocation { get; private set; }

        public override (Action<IMessageTarget, object?>? func, IMessageTarget? caller, object? args)
            Execute(IMessageTarget caller, string argsString, string cmdstring = "")
            => ((_, _) => Invocation = (cmdstring, argsString), caller, argsString);
    }

    [Fact]
    public void DispatchLoggedIn_InternalGluedSymbolShadowsGlobalAndKeepsSuffixCase()
    {
        using var env = GlobalTestEnv.Enter();
        var hero = MakeHero();
        var internalQuote = new CaptureCommand("'");
        hero.InternalCmdSet?.Add(internalQuote);

        var job = Assert.IsType<CommandDispatcher.Job>(
            CommandDispatcher.DispatchLoggedIn(hero, "  'MiXeD   Next  Item ", immediate: true));
        job.Func(job.Caller, job.Args);

        Assert.Equal(("'", "MiXeD Next  Item"), internalQuote.Invocation);
    }

    [Fact]
    public void DispatchLoggedIn_InventoryGluedVerbReceivesOriginalArguments()
    {
        using var env = GlobalTestEnv.Enter();
        var hero = MakeHero();
        var item = GameObject.Create("inventory instrument");
        ObjectRegistry.AddObject(item);
        var verb = new CaptureCommand("%");
        Assert.NotNull(item.ExternalCmdSet);
        item.ExternalCmdSet.Add(verb);
        Assert.True(item.MoveTo(hero, force: true, announce: false));

        var job = Assert.IsType<CommandDispatcher.Job>(
            CommandDispatcher.DispatchLoggedIn(hero, "%Play   This", immediate: true));
        job.Func(job.Caller, job.Args);

        Assert.Equal(("%", "Play This"), verb.Invocation);
    }
}

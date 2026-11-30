using Atheriz.Core.Commands;
using Atheriz.Core.Tests;
using Atheriz.Core.Tests.Ported;

namespace Atheriz.Core.Tests.Features.Commands;

// Near-miss alias resolution skips access-denied commands, so a prefix
// shared with a hidden command behaves exactly like gibberish.
[Collection("Ported")]
public sealed class AutoAliasAccessTests
{
    private sealed class AccessStubCommand : Command
    {
        private readonly string _key;
        private readonly bool _allow;
        public AccessStubCommand(string key, bool allow) { _key = key; _allow = allow; }
        public override string Key => _key;
        public override bool UseParser => false;
        public override bool Access(IMessageTarget caller) => _allow;
        public override void Run(IMessageTarget caller, object? args) { }
    }

    [Fact]
    public void AutoAlias_SkipsAccessDeniedCandidate()
    {
        // Prefix "se" is shared by denied "secret" (sorts first) and
        // allowed "see": resolution must skip the denied candidate.
        using var env = GlobalTestEnv.Enter();
        var caller = PortedHelpers.MakeCaller("aliasu");
        var set = new CmdSet();
        var see = new AccessStubCommand("see", true);
        set.Add(new AccessStubCommand("secret", false));
        set.Add(see);
        var (cmd, alias) = CommandDispatcher.AutoAlias(set, "se", false, caller);
        Assert.Same(see, cmd);
        Assert.Equal("see", alias);
    }

    [Fact]
    public void DispatchLoggedIn_AccessDeniedPrefixFallsThroughWithWholeInput()
    {
        using var env = GlobalTestEnv.Enter();
        var caller = PortedHelpers.MakeCaller("aliasu");
        var set = CommandRegistry.LoggedIn;
        var denied = new AccessStubCommand("secretprobe", false);
        set.Add(denied);
        try
        {
            var job = Assert.IsType<CommandDispatcher.Job>(
                CommandDispatcher.DispatchLoggedIn(caller, "  secretpr   Keep Case ", immediate: true));
            var parsed = Assert.IsType<GameArgumentParser.ParsedArgs>(job.Args);
            Assert.Equal("none", parsed.CmdString);
            Assert.Equal(["secretpr", "Keep", "Case"], parsed.GetList(ParsedArgKeys.None));
            Assert.Empty(caller.PeekMessages());
        }
        finally { set.Remove(denied); }
    }

    [Fact]
    public void DispatchLoggedIn_ReservedAliasRefusesOnceWithoutFallback()
    {
        using var env = GlobalTestEnv.Enter();
        var caller = PortedHelpers.MakeCaller("aliasu");
        var directMove = CommandRegistry.LoggedIn.Get("n");
        Assert.Null(directMove);

        Assert.Null(CommandDispatcher.DispatchLoggedIn(caller, "n extra", immediate: true));
        Assert.Single(caller.PeekMessages());
    }

    [Fact]
    public void DispatchLoggedIn_NormalAliasWinsOverEarlierSocial()
    {
        using var env = GlobalTestEnv.Enter();
        var caller = PortedHelpers.MakeCaller("aliasu");
        var set = CommandRegistry.LoggedIn;
        var command = new AccessStubCommand("smilzprobe", true);
        Assert.IsType<Atheriz.Core.Commands.LoggedIn.SocialsCommand>(set.Get("smile"));
        set.Add(command);
        try
        {
            var job = Assert.IsType<CommandDispatcher.Job>(
                CommandDispatcher.DispatchLoggedIn(caller, "smil To You", immediate: true));
            Assert.Equal("To You", job.Args);
        }
        finally { set.Remove(command); }
    }
}

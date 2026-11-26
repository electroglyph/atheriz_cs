using Atheriz.Core;
using Atheriz.Core.Commands;
using Atheriz.Core.Commands.LoggedIn;
using Atheriz.Core.Commands.UnloggedIn;
using Atheriz.Core.Globals;
using Atheriz.Core.Objects;
using Atheriz.Core.Settings;
using Atheriz.Core.Tests.Features.Regression;
using Atheriz.Core.Tests;

namespace Atheriz.Core.Tests.Features.Regression;

// Pins for help/exam/menu/validation behavior.
[Collection("Ported")]
public class HelpExamMenuTests
{
    private static void RunJob(CommandDispatcher.Job? job)
    {
        Assert.NotNull(job);
        job!.Func(job.Caller, job.Args);
    }

    // Both help listings share one shape: the full listing carries the
    // blank-line prefix plus the per-command pointer (behavioral pins below).
    [Fact]
    public void LoggedInHelp_FullListing_StartsWithBlankLine()
    {
        ObjectRegistry.ClearAll();
        try
        {
            var admin = GameObject.Create("helped", privilege: Privilege.Admin);
            ObjectRegistry.AddObject(admin);
            var job = CommandDispatcher.DispatchLoggedIn(admin, "help", immediate: true);
            RunJob(job);
            var msgs = string.Join("\n", admin.PeekMessages());
            Assert.StartsWith("\n", msgs);
        }
        finally { ObjectRegistry.ClearAll(); }
    }

    [Fact]
    public void LoggedInHelp_FullListing_EndsWithHint()
    {
        // Bare help closes with a blank line plus the per-command pointer.
        ObjectRegistry.ClearAll();
        try
        {
            var admin = GameObject.Create("helped", privilege: Privilege.Admin);
            ObjectRegistry.AddObject(admin);
            var job = CommandDispatcher.DispatchLoggedIn(admin, "help", immediate: true);
            RunJob(job);
            var msgs = string.Join("\n", admin.PeekMessages());
            Assert.Contains("\n\nhelp <command> for more information", msgs);
        }
        finally { ObjectRegistry.ClearAll(); }
    }

    // Exam branches on the node type directly (behavioral pin below keeps
    // insertion order for the key list).
    [Fact]
    public void Exam_Node_ShowsAreaLine_Object_ShowsPlainLine()
    {
        ObjectRegistry.ClearAll();
        try
        {
            var node = new Node(new Coord("ExamArea", 0, 0, 0));
            ObjectRegistry.AddObject(node);
            var admin = GameObject.Create("examiner", privilege: Privilege.Builder);
            ObjectRegistry.AddObject(admin);
            Assert.True(admin.MoveTo(node, announce: false));
            var jn = CommandDispatcher.DispatchLoggedIn(admin, "exam here", immediate: true);
            RunJob(jn);
            Assert.Contains("area 'ExamArea'", string.Join("\n", admin.PeekMessages()));
            admin.ClearMessages();
            var jo = CommandDispatcher.DispatchLoggedIn(admin, "exam me", immediate: true);
            RunJob(jo);
            var msgs = string.Join("\n", admin.PeekMessages());
            Assert.Contains("Examining", msgs);
            Assert.DoesNotContain("area 'ExamArea'", msgs);
        }
        finally { ObjectRegistry.ClearAll(); }
    }

    // Null names fail like empty names: a message, never a throw — so every
    // caller keeps its uniform Msg(err) handling.
    [Fact]
    public void ValidateName_Null_ReturnsEmptyMessage()
    {
        Assert.Equal("Name cannot be empty.", Validation.ValidateName(null, 20));
        Assert.Equal("Name cannot be empty.", Validation.ValidateAccountName(null));
        Assert.Equal("Name cannot be empty.", Validation.ValidateCharacterName(null));
        var s = new AtherizSettings();
        Assert.Equal("Name cannot be empty.", Validation.ValidateAccountName(null, s));
    }

    // The connection screen never advertises a command the dispatch gate
    // demotes, under any settings spelling: passed, snapshot, or Global.
    // The gate check lives in the shared HintText helper both hint lines use.
    [Fact]
    public void ConnectionScreen_NeverAdvertisesDemotedGuest()
    {
        var origSnapshot = new AtherizSettings();
        CommandDispatcher.SetSettings(new AtherizSettings { GuestEnabled = false });
        try
        {
            var custom = new AtherizSettings { GuestEnabled = true };
            var screen = ConnectionScreen.Render(custom, session: null);
            Assert.DoesNotContain("enter 'guest'", screen.ToLowerInvariant());
        }
        finally { CommandDispatcher.SetSettings(origSnapshot); }
    }

    // Self-ban stays refused by the equal-or-higher rule, on purpose: the
    // refusal is the guardrail, not a missing exemption.
    [Fact]
    public void Ban_SelfBan_RefusedByPrivilegeRule()
    {
        using var env = GlobalTestEnv.Enter();
        var caller = GameObject.Create("selfbanner", isPc: true, privilege: Privilege.Builder);
        ObjectRegistry.AddObject(caller);
        caller.ClearMessages();
        var cmd = new BanCommand();
        cmd.Run(caller, cmd.Parser!.ParseArgs(["selfbanner"]));
        Assert.False(caller.IsBanned);
        Assert.Contains(caller.PeekMessages(), m => m.Contains("equal or higher"));
    }

    // Unknown menu keys are logged, not silently swallowed; the menu
    // stays on its node (keep-going). Behavioral pin, not a source scan:
    // the async rewrite keeps this in HandleInputAsync.
    [Fact]
    public async Task Menu_UnknownKey_Logged_StaysOnNode()
    {
        var engine = new MenuEngine(null, ctx => Task.FromResult<(string, List<Choice>)>(("text", [new Choice("a", "A", stay: true)])));
        await engine.RenderAsync();
        string log;
        using (var cap = new CaptureAtherizLog())
        {
            Assert.True(await engine.HandleInputAsync("zzz-no-such-key"));
            log = cap.Read();
        }
        Assert.True(engine.HasNode);
        Assert.Contains("menu unknown key", log);
    }
}

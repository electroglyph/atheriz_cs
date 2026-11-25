using System.Diagnostics;
using Atheriz.Core.Commands.LoggedIn;
using Atheriz.Core.Globals;
using Atheriz.Core.Objects;
using Atheriz.Core.Settings;
using Atheriz.Core.Tests;

namespace Atheriz.Core.Tests.Features.Concurrency;

// Concurrency regression pins: containment-cycle refusal, grid prior-owner
// detach, bulk-move single-churn, wrong-password creation parallelism,
// deleted-target look.
// All exercise real engine paths; no mocks.
[Collection("Ported")]
public sealed class ThreadSafetyRegression3Tests
{
    private sealed class CountingItem : GameObject
    {
        public int Drops;
        public CountingItem() { IsItem = true; }
        public override bool AtPreDrop(GameObject giver) => true;
        public override void AtDrop(GameObject giver) => Interlocked.Increment(ref Drops);
    }

    // Opposite containment moves never both succeed, never cycle.
    [Fact]
    public async Task MoveTo_OppositeContainmentMoves_NoCycleCommitted()
    {
        using var env = GlobalTestEnv.Enter();
        var room = new Node(new Coord("a3area", 0, 0, 0));
        for (int round = 0; round < 100; round++)
        {
            var c = GameObject.Create("a3c", isContainer: true);
            var d = GameObject.Create("a3d", isContainer: true);
            Assert.True(c.MoveTo(room, force: true, announce: false));
            Assert.True(d.MoveTo(room, force: true, announce: false));
            bool r1 = false, r2 = false;
            using var barrier = new Barrier(2);
            var t1 = Task.Run(() => { barrier.SignalAndWait(); r1 = d.MoveTo(c, force: true, announce: false); });
            var t2 = Task.Run(() => { barrier.SignalAndWait(); r2 = c.MoveTo(d, force: true, announce: false); });
            await Task.WhenAll([t1, t2]).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.False(r1 && r2);
            // The containment walk must terminate (no cycle committed).
            var seen = new HashSet<int>();
            var cur = (GameObject?)c;
            for (int i = 0; i < 1000 && cur is not null; i++)
            {
                Assert.True(seen.Add(cur.Id), "containment cycle committed");
                var next = cur.ResolveLocationObject();
                if (next is null || next.IsNode) break;
                cur = next;
            }
        }
    }

    // A grid added to a second area leaves the first (no dual-homing).
    [Fact]
    public async Task AddGrid_SecondArea_DetachesFromFirst()
    {
        using var env = GlobalTestEnv.Enter();
        var nh = new NodeHandler(autoLoad: false);
        NodeHandler.SetCurrent(nh);
        try
        {
            var a = new NodeArea("b9a");
            var b = new NodeArea("b9b");
            nh.AddArea(a);
            nh.AddArea(b);
            var grid = new NodeGrid("b9a", 0);
            a.AddGrid(grid);
            b.AddGrid(grid);
            Assert.Null(a.GetGrid(0));
            Assert.Same(grid, b.GetGrid(0));
            Assert.Equal("b9b", grid.Area);
            // Concurrent churn converges to exactly one owner.
            using var barrier = new Barrier(2);
            for (int i = 0; i < 50; i++)
            {
                var t1 = Task.Run(() => { barrier.SignalAndWait(); a.AddGrid(grid); });
                var t2 = Task.Run(() => { barrier.SignalAndWait(); b.AddGrid(grid); });
                await Task.WhenAll([t1, t2]).WaitAsync(TimeSpan.FromSeconds(30));
                bool inA = ReferenceEquals(a.GetGrid(0), grid);
                bool inB = ReferenceEquals(b.GetGrid(0), grid);
                Assert.True(inA ^ inB);
                Assert.Equal(inA ? "b9a" : "b9b", grid.Area);
            }
        }
        finally { NodeHandler.SetCurrent(null); }
    }

    // Concurrent same-dest moves churn exactly once.
    [Fact]
    public async Task MoveTo_ConcurrentSameDestMove_ChurnsOnce()
    {
        using var env = GlobalTestEnv.Enter();
        var nh = new NodeHandler(autoLoad: false);
        NodeHandler.SetCurrent(nh);
        try
        {
            for (int round = 0; round < 100; round++)
            {
                var pile = new Node(new Coord("e21area", 0, round, 0));
                var dest = new Node(new Coord("e21area", 1, round, 0));
                nh.AddNode(pile);
                nh.AddNode(dest);
                var item = GameObject.Create("e21item", isItem: true);
                Assert.True(item.MoveTo(pile, force: true, announce: false));
                bool c1 = false, c2 = false;
                using var barrier = new Barrier(2);
                var t1 = Task.Run(() => { barrier.SignalAndWait(); item.MoveTo(dest, null, true, false, null, out c1); });
                var t2 = Task.Run(() => { barrier.SignalAndWait(); item.MoveTo(dest, null, true, false, null, out c2); });
                await Task.WhenAll([t1, t2]).WaitAsync(TimeSpan.FromSeconds(30));
                // Exactly one churn: the loser either aborts on the R6
                // re-verify or observes the no-op — never a second churn.
                Assert.True(c1 ^ c2);
            }
        }
        finally { NodeHandler.SetCurrent(null); }
    }

    // A repeated bulk drop fires hooks exactly once.
    [Fact]
    public void DropAll_RepeatedRun_HooksFireOnce()
    {
        using var env = GlobalTestEnv.Enter();
        var nh = new NodeHandler(autoLoad: false);
        NodeHandler.SetCurrent(nh);
        try
        {
            var room = new Node(new Coord("e21barea", 0, 0, 0));
            nh.AddNode(room);
            var go = GameObject.Create("e21packer", isPc: true);
            try { ObjectRegistry.AddObject(go); } catch { }
            Assert.True(go.MoveTo(room, force: true, announce: false));
            var item = new CountingItem { Name = "e21widget" };
            try { ObjectRegistry.AddObject(item); } catch { }
            Assert.True(item.MoveTo(go, force: true, announce: false));
            go.ClearMessages();
            var drop = new DropCommand();
            drop.Run(go, drop.Parser!.ParseArgs(["all"]));
            Assert.Equal(1, item.Drops);
            go.ClearMessages();
            drop.Run(go, drop.Parser!.ParseArgs(["all"]));
            Assert.Equal(1, item.Drops);
            Assert.DoesNotContain(go.PeekMessages(), m => m.Contains("dropped"));
        }
        finally { NodeHandler.SetCurrent(null); }
    }

    // A failed password check is as reusable as a successful one while the
    // stored hash is unchanged. Compare wrong-password attempts with the
    // same attempts stopped by the character cap: both hash once, and only
    // the broken path performs a second PBKDF2 under the creation lock.
    [Fact]
    public async Task AtCharCreate_ConcurrentWrongPassword_DoesNotRehashUnderCreationLock()
    {
        using var env = GlobalTestEnv.Enter();
        var settings = new AtherizSettings { MaxCharacters = 1 };
        var home = new Node(settings.DefaultHome);
        ObjectRegistry.AddObject(home);
        var account = Account.Create("f6acc", "password123");
        var owner = GameObject.Create("F6Owner", isPc: true);
        ObjectRegistry.AddObject(owner);
        account.AddCharacter(owner);
        // Resolve the ambient node handler before measuring either path.
        _ = GlobalServices.GetNodeHandler();
        ServerEvents.AtCharCreate("f6acc", "F6WarmWrong", "wrongpass123", TextWriter.Null, settings);
        ServerEvents.AtCharCreate("f6acc", "F6WarmRight", "password123", TextWriter.Null, settings);

        async Task<(double Milliseconds, string[] Messages)> MeasureConcurrent(string password, string prefix)
        {
            using var barrier = new Barrier(8);
            var output = new StringWriter[8];
            var tasks = Enumerable.Range(0, 8).Select(i => Task.Run(() =>
            {
                output[i] = new StringWriter();
                barrier.SignalAndWait();
                ServerEvents.AtCharCreate("f6acc", $"{prefix}{i}", password, output[i], settings);
            })).ToArray();
            var wall = Stopwatch.StartNew();
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(120));
            wall.Stop();
            return (wall.Elapsed.TotalMilliseconds, output.Select(w => w.ToString()).ToArray());
        }

        var correct = await MeasureConcurrent("password123", "F6Cap");
        var wrong = await MeasureConcurrent("wrongpass123", "F6Wrong");
        Assert.All(correct.Messages, message => Assert.Contains("already has", message));
        Assert.All(wrong.Messages, message => Assert.Contains("different password", message));
        Assert.True(wrong.Milliseconds < 1.5 * correct.Milliseconds,
            $"wrong-password wall {wrong.Milliseconds:F0}ms vs capped-password wall {correct.Milliseconds:F0}ms");
    }

    // A deleted object renders nothing.
    [Fact]
    public void AtLook_DeletedTarget_RendersNothing()
    {
        using var env = GlobalTestEnv.Enter();
        var looker = GameObject.Create("a14looker", isPc: true);
        var target = GameObject.Create("a14target");
        target.Desc = "shiny";
        Assert.Contains("shiny", looker.AtLook(target));
        target.IsDeleted = true;
        Assert.Equal("You see nothing here.", looker.AtLook(target));
        Assert.Equal("You see nothing here.", target.ReturnAppearance(looker));
    }
}

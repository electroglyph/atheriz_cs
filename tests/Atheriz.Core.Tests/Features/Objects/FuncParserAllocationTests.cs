// Pins for the FuncParser hot-path allocation work: shared actor snapshots,
// shared empty defaults, single-map kwargs merges, and copy-free director
// formatting. Behavior pins cover snapshot refresh, instance isolation, and
// kwargs precedence.
using Atheriz.Core.Globals;
using Atheriz.Core.Objects;

namespace Atheriz.Core.Tests.Features.Objects;

[Collection("Ported")]
public sealed class FuncParserAllocationTests
{
    [Fact]
    public void StaticSnapshot_ReusedWhenTableUnchanged()
    {
        var first = FuncParser.SnapshotActorStanceCallables();
        var second = FuncParser.SnapshotActorStanceCallables();

        Assert.Same(first, second);
    }

    [Fact]
    public void StaticSnapshot_RefreshesAfterCooperativeRegistration()
    {
        var before = FuncParser.SnapshotActorStanceCallables();
        FuncParser.ParserCallable fn = (a, k, ctx, raw) => "x";
        FuncParser.AddActorStanceCallable("e1allocprobe", fn);
        try
        {
            var afterAdd = FuncParser.SnapshotActorStanceCallables();
            Assert.NotSame(before, afterAdd);
            Assert.Same(fn, afterAdd["e1allocprobe"]);
            var again = FuncParser.SnapshotActorStanceCallables();
            Assert.Same(afterAdd, again);
        }
        finally
        {
            FuncParser.RemoveActorStanceCallable("e1allocprobe");
        }
        var afterRemove = FuncParser.SnapshotActorStanceCallables();
        Assert.DoesNotContain("e1allocprobe", afterRemove.Keys);
    }

    [Fact]
    public void StaticSnapshot_SeesLegacyDirectWrites()
    {
        FuncParser.ParserCallable fn = (a, k, ctx, raw) => "direct";
        FuncParser.ActorStanceCallables["e1directprobe"] = fn;
        try
        {
            var snap = FuncParser.SnapshotActorStanceCallables();
            Assert.Same(fn, snap["e1directprobe"]);
        }
        finally
        {
            FuncParser.ActorStanceCallables.Remove("e1directprobe");
        }
        var after = FuncParser.SnapshotActorStanceCallables();
        Assert.DoesNotContain("e1directprobe", after.Keys);
    }

    [Fact]
    public void EmptyDefaults_SharedAcrossParsers()
    {
        using var env = GlobalTestEnv.Enter();
        var first = new FuncParser(new Dictionary<string, FuncParser.ParserCallable>(StringComparer.Ordinal));
        var second = new FuncParser(new Dictionary<string, FuncParser.ParserCallable>(StringComparer.Ordinal));

        Assert.Same(first.DefaultKwargs, second.DefaultKwargs);
        Assert.Empty(first.DefaultKwargs);
    }

    [Fact]
    public void InstanceCallables_IsolatedFromSourceMutation()
    {
        using var env = GlobalTestEnv.Enter();
        FuncParser.ParserCallable foo = (a, k, ctx, raw) => "foo";
        FuncParser.ParserCallable bar = (a, k, ctx, raw) => "bar";
        var source = new Dictionary<string, FuncParser.ParserCallable>(StringComparer.Ordinal)
        {
            ["foo"] = foo,
        };
        var parser = new FuncParser(source);
        source["bar"] = bar;
        source.Remove("foo");

        Assert.True(parser.Callables.ContainsKey("foo"));
        Assert.False(parser.Callables.ContainsKey("bar"));
        Assert.Equal("foo", parser.Parse("$foo()")?.ToString());
        Assert.Equal("$bar()", parser.Parse("$bar()")?.ToString());
    }

    [Fact]
    public void Execute_PrecedenceDefaultsThenParsedThenReserved()
    {
        using var env = GlobalTestEnv.Enter();
        string? seen = null;
        FuncParser.ParserCallable fn = (a, k, ctx, raw) =>
        {
            seen = k["x"];
            return "";
        };
        var parser = new FuncParser(
            new Dictionary<string, FuncParser.ParserCallable>(StringComparer.Ordinal) { ["who"] = fn, },
            defaultKwargs: new Dictionary<string, object?> { ["x"] = (object?)"default" });
        var pf = new FuncParser.ParsedFunc { FuncName = "who" };
        pf.Kwargs["x"] = "parsed";

        parser.Execute(pf, false, new Dictionary<string, object?> { ["x"] = (object?)"reserved" });
        Assert.Equal("reserved", seen);

        seen = null;
        parser.Execute(pf);
        Assert.Equal("parsed", seen);

        seen = null;
        var bare = new FuncParser.ParsedFunc { FuncName = "who" };
        var parser2 = new FuncParser(
            new Dictionary<string, FuncParser.ParserCallable>(StringComparer.Ordinal) { ["who"] = fn, },
            defaultKwargs: new Dictionary<string, object?> { ["x"] = (object?)"default" });
        parser2.Execute(bare);
        Assert.Equal("default", seen);
    }

    [Fact]
    public void StaticParse_CustomCallable_SeesReservedCaller()
    {
        using var env = GlobalTestEnv.Enter();
        var hero = GameObject.Create("Hero");
        var villain = GameObject.Create("Villain");
        FuncParser.ParserCallable fn = (a, k, ctx, raw) => ctx.Caller == hero ? "hero" : "other";
        FuncParser.AddActorStanceCallable("e1callerprobe", fn);
        try
        {
            Assert.Equal("hero", FuncParser.Parse("$e1callerprobe()", hero, villain, null));
        }
        finally
        {
            FuncParser.RemoveActorStanceCallable("e1callerprobe");
        }
    }

    [Fact]
    public void DirectorFormatting_DoesNotCopyUnreferencedMappingEntries()
    {
        using var env = GlobalTestEnv.Enter();
        var mapping = new Dictionary<string, object?>(StringComparer.Ordinal);
        for (int i = 0; i < 1000; i++)
            mapping["pad" + i] = new string('p', 32);
        mapping["keep"] = "Hello";
        string template = "say {keep} now";
        for (int i = 0; i < 20; i++)
            Assert.Equal("say Hello now", FuncParser.Parse(template, null, null, mapping));

        long before = GC.GetAllocatedBytesForCurrentThread();
        string? result = null;
        for (int i = 0; i < 100; i++)
            result = FuncParser.Parse(template, null, null, mapping);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal("say Hello now", result);
        // Copying all 1000 padded entries twice (display map plus format map)
        // costs well over 100KB per 100 parses; on-demand key conversion
        // stays near the output strings alone.
        Assert.InRange(allocated, 0, 60000);
    }

    [Fact]
    public void DirectorFormatting_PreservesNullMissingAndObjectSemantics()
    {
        using var env = GlobalTestEnv.Enter();
        var looker = GameObject.Create("Looker");
        var hero = GameObject.Create("Hero");
        ObjectRegistry.AddObject(looker);
        ObjectRegistry.AddObject(hero);
        var mapping = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["hero"] = hero,
            ["blank"] = null,
            ["count"] = 7,
        };

        Assert.Equal($"{hero.GetDisplayName(looker)} arrives.", FuncParser.Parse("{hero} arrives.", null, looker, mapping));
        Assert.Equal("Hero arrives.", FuncParser.Parse("{hero} arrives.", null, null, mapping));
        Assert.Equal(" 7 open.", FuncParser.Parse("{blank} {count} open.", null, null, mapping));
        Assert.Equal("{missing} stays.", FuncParser.Parse("{missing} stays.", null, null, mapping));
    }
}

using Atheriz.Core.Objects;

namespace Atheriz.Core.Tests.Features.Objects;

// Hook dispatch needs one contract: hook failures surface as the hook's own
// error and a bad replace delegate never takes down the op. Known hooks get
// attach-time arg-count check: a delegate that cannot take any dispatch
// shape is refused loudly at InstallHook, so the op runs hook-free.
[Collection("Ported")]
public class HookDispatchTests
{
    private sealed class BoomHooks
    {
        [Before]
        public string FailBefore(GameObject? target) => throw new InvalidOperationException("boom-before");

        [Replace]
        public int WrongArgCount(GameObject? a, GameObject? b, GameObject? c) => 99;

        [Before]
        public string BeforeWrongArgCount(GameObject? a, GameObject? b, GameObject? c) => "never";

        [After]
        public string AfterBoom(GameObject? target) => throw new InvalidOperationException("boom-after");
    }

    private static T HookFor<T>(string name) where T : Delegate
    {
        var host = new BoomHooks();
        return (T)typeof(BoomHooks).GetMethod(name)!.CreateDelegate(typeof(T), host);
    }

    [Fact]
    public void BeforeHook_Throw_SurfacesOriginalError()
    {
        // Correct: a throwing before-hook aborts with its own error, not a
        // reflection wrapper, so callers can handle it.
        var obj = new GameObject();
        obj.InstallHook("at_look", HookBinding.Before("at_look", HookFor<Func<GameObject?, string>>("FailBefore")));
        var ex = Assert.Throws<InvalidOperationException>(() =>
            obj.Hookable<string>("at_look", () => "orig", (GameObject?)null));
        Assert.Equal("boom-before", ex.Message);
    }

    [Fact]
    public void ReplaceHook_ArgCountMismatch_RefusedAtAttach()
    {
        // A replace delegate that cannot take the call args is refused at
        // attach (loud log, no install), so the original runs hook-free.
        var obj = new GameObject();
        obj.InstallHook("at_look", HookBinding.Replace("at_look", HookFor<Func<GameObject?, GameObject?, GameObject?, int>>("WrongArgCount")));
        Assert.False(obj.HasHook("at_look"));
        Assert.Equal("orig", obj.Hookable<string>("at_look", () => "orig", (GameObject?)null));
    }

    [Fact]
    public void BeforeHook_ArgCountMismatch_RefusedAtAttach()
    {
        // A mis-signed before hook is refused at attach instead of
        // installing and skipping at every dispatch: MoveTo-style callers
        // see a normal return with no hook installed.
        var obj = new GameObject();
        obj.InstallHook("at_look", HookBinding.Before("at_look", HookFor<Func<GameObject?, GameObject?, GameObject?, string>>("BeforeWrongArgCount")));
        Assert.False(obj.HasHook("at_look"));
        Assert.Equal("orig", obj.Hookable<string>("at_look", () => "orig", (GameObject?)null));
    }

    [Fact]
    public void AfterHook_ThrowOnArgsOnlyMismatch_Propagates()
    {
        // The hook skips the args+result attempt on arg-count, matches the
        // args-only attempt, and throws there: the error propagates instead
        // of being swallowed by the fallback's old catch-all.
        var obj = new GameObject();
        obj.InstallHook("at_look", HookBinding.After("at_look", HookFor<Func<GameObject?, string>>("AfterBoom")));
        var ex = Assert.Throws<InvalidOperationException>(() =>
            obj.Hookable<string>("at_look", () => "orig", (GameObject?)null));
        Assert.Equal("boom-after", ex.Message);
    }

    [Fact]
    public void InstallHook_UnknownName_BypassesValidation()
    {
        // Custom hook names define their own shapes: any delegate attaches.
        var obj = new GameObject();
        Action<string, bool, int> custom = (_, _, _) => { };
        obj.InstallHook("at_custom_shape", custom);
        Assert.True(obj.HasHook("at_custom_shape"));
    }

    [Fact]
    public void MarkedDelegateHooksUseMethodDefaultsAndDispatchInOrder()
    {
        var obj = new GameObject();
        var calls = new List<string>();
        [Before] void Before(string value = "default") => calls.Add(value);
        [After] int After(int result) => result + calls.Count;
        [Replace] int Replace() => 17;

        obj.InstallHook("score", (Action<string>)Before);
        obj.InstallHook("score", (Func<int, int>)After);
        Assert.Equal(5, obj.Hookable("score", () => 4));
        Assert.Equal(["default"], calls);
        obj.InstallHook("score", (Func<int>)Replace);
        Assert.Equal(17, obj.Hookable<int>("score", () => throw new InvalidOperationException()));
    }

    private sealed class TickProbe
    {
        public bool Fired;
        [Before]
        public void OnTick() { Fired = true; }
    }

    [Fact]
    public void InstallHook_HookNameOverload_AttachesAndDispatches()
    {
        // The typed overload installs a valid hook that fires on dispatch.
        var obj = new GameObject();
        var probe = new TickProbe();
        obj.InstallHook(HookName.AtTick, HookBinding.Before(HookNames.AtTick, (Action)probe.OnTick));
        Assert.True(obj.HasHook(HookName.AtTick));
        obj.Hookable<int>(HookName.AtTick, () => 0);
        Assert.True(probe.Fired);
    }

    [Fact]
    public void HookName_Name_RoundTrips_AllMembers()
    {
        // Every enum member maps to a distinct non-empty runtime name and
        // TryParseName inverts the mapping: adding a member without mapper
        // arms fails here, not as a silently unvalidated hook.
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (HookName name in Enum.GetValues<HookName>())
        {
            string runtime = name.Name();
            Assert.False(string.IsNullOrEmpty(runtime));
            Assert.True(names.Add(runtime));
            Assert.Equal(name, HookNameExtensions.TryParseName(runtime));
        }
        Assert.Null(HookNameExtensions.TryParseName("at_no_such_hook"));
        Assert.Null(HookNameExtensions.TryParseName(null));
    }

    private sealed class RemovingScript(List<string> calls) : Script
    {
        protected override IReadOnlyList<HookBinding> GetHookBindings() =>
        [
            HookBinding.Before("at_custom_order", (Action)Remove),
            HookBinding.After("at_custom_order", (Func<string, string>)After)
        ];

        private void Remove()
        {
            calls.Add("before");
            RemoveHooks();
        }

        private string After(string result)
        {
            calls.Add(result);
            return "after";
        }
    }

    [Fact]
    public void Hookable_SelfRemoval_LeavesCurrentDispatchIntact()
    {
        var child = new GameObject();
        List<string> calls = [];
        var script = new RemovingScript(calls);
        script.InstallHooks(child);

        Assert.Equal("after", child.Hookable("at_custom_order", () => "original"));
        Assert.Equal(["before", "original"], calls);
        Assert.Equal("original", child.Hookable("at_custom_order", () => "original"));
        Assert.Equal(2, calls.Count);
    }

    [Fact]
    public void Hookable_MismatchedFirstReplacement_SkipsLaterReplacement()
    {
        const string name = "at_custom_order";
        var child = new GameObject();
        List<string> calls = [];
        child.InstallHook(name, HookBinding.Replace(name, (Func<int, string>)(_ => "wrong arity")));
        child.InstallHook(name, HookBinding.Replace(name, (Func<string>)(() => "later replacement")));
        child.InstallHook(name, HookBinding.Before(name, (Func<string>)(() =>
        {
            calls.Add("before");
            return "ignored";
        })));
        child.InstallHook(name, HookBinding.After(name, (Func<string, string>)(result =>
        {
            calls.Add(result);
            return "after";
        })));

        Assert.Equal("after", child.Hookable(name, () =>
        {
            calls.Add("original");
            return "result";
        }));
        Assert.Equal(["before", "original", "result"], calls);
    }

    [Fact]
    public void Hookable_MultipleMarkers_InvokesBindingBeforeAndAfter()
    {
        const string name = "at_marked_twice";
        var child = new GameObject();
        int calls = 0;
        Func<string> hook = () => $"call {++calls}";
        var binding = HookBinding.Create(name, hook, HookKind.Before | HookKind.After, 0, 0, null, _ => hook(), null);
        child.InstallHook(name, binding);
        child.InstallHook(name, binding);

        Assert.Equal("call 2", child.Hookable(name, () =>
        {
            Assert.Equal(1, calls);
            return "original";
        }));
    }
}

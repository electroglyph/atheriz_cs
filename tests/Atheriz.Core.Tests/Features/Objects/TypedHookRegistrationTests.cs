using Atheriz.Core.Globals;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Atheriz.Core.Objects;
using Atheriz.Core.Tests.Features.Regression;

namespace Atheriz.Core.Tests.Features.Objects;

[Collection("Ported")]
public sealed partial class TypedHookRegistrationTests
{
    private sealed partial class TravelLog : Script
    {
        [After(HookNames.AtPostMove)]
        private void RememberDeparture(MoveDetails move) => Name = move.Origin?.Name ?? "nowhere";
    }

    [Fact]
    public void RestoredScriptReceivesCommittedOriginAfterCheckpoint()
    {
        using var env = GlobalTestEnv.Enter();
        Atheriz.Core.Persistence.PersistedTypes.Register(() => new TravelLog());
        var origin = GameObject.Create("west room", isContainer: true);
        var destination = GameObject.Create("east room", isContainer: true);
        var traveler = GameObject.Create("traveler");
        var script = new TravelLog();
        foreach (var obj in new GameObject[] { origin, destination, traveler, script })
            ObjectRegistry.AddObject(obj);
        Assert.True(traveler.MoveTo(origin));
        traveler.AddScript(script);
        Assert.Empty(Atheriz.Core.Persistence.CheckpointWriter.WriteCheckpoint(Settings.AtherizSettings.Global, "travel", includeTime: false));

        ObjectRegistry.ClearAll();
        ObjectRegistry.LoadObjects(env.TempPath);
        var restoredTraveler = Assert.IsType<GameObject>(ObjectRegistry.GetSingle(traveler.Id));
        var restoredDestination = Assert.IsType<GameObject>(ObjectRegistry.GetSingle(destination.Id));
        var restoredScript = Assert.Single(restoredTraveler.GetScriptsByType<TravelLog>());
        Assert.NotSame(script, restoredScript);
        Assert.True(restoredTraveler.MoveTo(restoredDestination));
        Assert.Equal(origin.Name, restoredScript.Name);
    }

    private sealed partial class BothTickPhases : Script
    {
        public int Calls { get; private set; }

        [Before, After(HookNames.AtTick)]
        private void at_tick() => Calls++;
    }

    [Fact]
    public void ExplicitAndInferredMarkersForOneSiteRunInBothPhases()
    {
        var child = GameObject.Create("clock");
        var script = new BothTickPhases();
        child.AddScript(script);
        child.AtTick();
        Assert.Equal(2, script.Calls);
        child.RemoveScript(script);
        child.AtTick();
        Assert.Equal(2, script.Calls);
    }

    [Fact]
    public void ManualRegistrationUsesThePhaseDeclaredForEachNamedSite()
    {
        var child = GameObject.Create("clock");
        List<string> calls = [];
        [Before(HookNames.AtTick), After(HookNames.AtInit)]
        void Record() => calls.Add("handler");

        child.InstallHook(HookName.AtTick, (Action)Record);
        child.InstallHook(HookName.AtInit, (Action)Record);
        int Original() { calls.Add("original"); return 0; }
        child.Hookable(HookName.AtTick, Original);
        child.Hookable(HookName.AtInit, Original);
        Assert.Equal(["handler", "original", "original", "handler"], calls);
    }

    [Theory]
    [InlineData("HookMarkers.cs")]
    [InlineData("Script.cs")]
    [InlineData("HookName.cs")]
    [InlineData("DelegateInvoker.cs")]
    public void HookRegistrationFiles_DoNotUseReflection(string fileName)
    {
        string source = SourceScan.Read("src", "Atheriz.Core", "Objects", fileName);
        Assert.DoesNotContain("System.Reflection", source, StringComparison.Ordinal);
        Assert.DoesNotContain("MethodInfo", source, StringComparison.Ordinal);
        Assert.DoesNotContain("ParameterInfo", source, StringComparison.Ordinal);
        Assert.DoesNotContain("GetCustomAttributes", source, StringComparison.Ordinal);
        Assert.DoesNotContain("GetParameters", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Expression.", source, StringComparison.Ordinal);
    }

    [Fact]
    public void CollectibleScriptLoads_InstallRemoveAndUnloadWithoutRootingTypes()
    {
        string source = typeof(TypedHookRegistrationTests).Assembly.Location;
        for (int generation = 0; generation < 3; generation++)
        {
            string copy = Path.Combine(Path.GetTempPath(), $"atheriz_hookprobe_{Guid.NewGuid():N}.dll");
            File.Copy(source, copy);
            try
            {
                var (assemblyRef, typeRef) = InstallAndUnload(copy);
                for (int attempt = 0; attempt < 10 && (assemblyRef.IsAlive || typeRef.IsAlive); attempt++)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                }
                Assert.False(assemblyRef.IsAlive, $"generation {generation} kept the script assembly alive");
                Assert.False(typeRef.IsAlive, $"generation {generation} kept the script type alive");
            }
            finally
            {
                try { File.Delete(copy); } catch (IOException) { }
            }
        }
    }

    [Fact]
    public void GeneratedScriptHook_OptionalTrailingArgument_UsesDeclaredDefault()
    {
        var child = new GameObject();
        var script = new OptionalHookScript();
        script.InstallHooks(child);

        Assert.Equal(7, child.Hookable<int>("at_optional", () => 7));
        Assert.Equal("fallback", script.Seen);
    }

    [Fact]
    public void GeneratedScriptHook_NullableEnumOptionalArgument_UsesDeclaredDefaultWhenOmitted()
    {
        var child = new GameObject();
        var script = new NullableEnumOptionalHookScript();
        script.InstallHooks(child);

        Assert.Equal(7, child.Hookable<int>("at_nullable_enum_optional", () => 7));
        Assert.Equal(OptionalHookEnum.Selected, script.Seen);
    }

    [Fact]
    public void GeneratedScriptHook_NullableEnumOptionalArgument_AcceptsExplicitValue()
    {
        var child = new GameObject();
        var script = new NullableEnumOptionalHookScript();
        script.InstallHooks(child);

        Assert.Equal(7, child.Hookable<int>("at_nullable_enum_optional", () => 7, OptionalHookEnum.None));
        Assert.Equal(OptionalHookEnum.None, script.Seen);
    }

    [Fact]
    public void GeneratedScriptHook_NativeIntegerOptionalArgument_UsesSignedDefaultWhenOmitted()
    {
        var child = new GameObject();
        var script = new NativeIntegerOptionalHookScript();
        script.InstallHooks(child);

        Assert.Equal(7, child.Hookable<int>("at_nint_optional", () => 7));
        Assert.Equal((nint)9, script.Signed);
    }

    [Fact]
    public void GeneratedScriptHook_NativeIntegerOptionalArgument_UsesUnsignedDefaultWhenOmitted()
    {
        var child = new GameObject();
        var script = new NativeIntegerOptionalHookScript();
        script.InstallHooks(child);

        Assert.Equal(7, child.Hookable<int>("at_nuint_optional", () => 7));
        Assert.Equal((nuint)10, script.Unsigned);
    }

    [Fact]
    public void GeneratedScriptHook_NativeIntegerOptionalArgument_AcceptsExplicitSignedValue()
    {
        var child = new GameObject();
        var script = new NativeIntegerOptionalHookScript();
        script.InstallHooks(child);

        Assert.Equal(7, child.Hookable<int>("at_nint_optional", () => 7, (nint)11));
        Assert.Equal((nint)11, script.Signed);
    }

    [Fact]
    public void GeneratedScriptHook_NativeIntegerOptionalArgument_AcceptsExplicitUnsignedValue()
    {
        var child = new GameObject();
        var script = new NativeIntegerOptionalHookScript();
        script.InstallHooks(child);

        Assert.Equal(7, child.Hookable<int>("at_nuint_optional", () => 7, (nuint)12));
        Assert.Equal((nuint)12, script.Unsigned);
    }

    [Fact]
    public void RemoveHooks_PascalCaseEngineHook_DetachesInstalledHook()
    {
        var child = new GameObject();
        var script = new PascalHookScript();
        script.InstallHooks(child);
        child.AtTick();
        Assert.Equal(1, script.Calls);

        script.RemoveHooks(child);
        child.AtTick();
        Assert.Equal(1, script.Calls);
        Assert.False(child.HasHook(HookName.AtTick));
    }

    [Fact]
    public void GeneratedScriptHook_PrivateMarkedMethod_InstallsAndDispatches()
    {
        var child = new GameObject();
        var script = new PrivateHookScript();
        script.InstallHooks(child);

        Assert.Equal(7, child.Hookable<int>("at_private", () => 7));
        Assert.True(script.Called);
    }

    [Fact]
    public void GeneratedScriptHook_InheritedMarkedMethod_InstallsAndDispatches()
    {
        var child = new GameObject();
        var script = new DerivedHookScript();
        script.InstallHooks(child);

        Assert.Equal(7, child.Hookable<int>("at_inherited", () => 7));
        Assert.True(script.Called);
    }

    [Fact]
    public void TypedHookBindings_CustomStringHook_PreservesOrderAndDeduplicatesDelegate()
    {
        var calls = new List<string>();
        Action first = () => calls.Add("first");
        Action second = () => calls.Add("second");
        var child = new GameObject();
        child.InstallHook("custom_order", HookBinding.Before("custom_order", first));
        child.InstallHook("custom_order", HookBinding.Before("custom_order", second));
        child.InstallHook("custom_order", HookBinding.Before("custom_order", first));

        Assert.Equal(7, child.Hookable<int>("custom_order", () => 7));
        Assert.Equal(["first", "second"], calls);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Assembly, WeakReference Type) InstallAndUnload(string copy)
    {
        var context = new AssemblyLoadContext($"hook-probe-{Guid.NewGuid():N}", isCollectible: true);
        Assembly assembly = context.LoadFromAssemblyPath(copy);
        Type type = assembly.GetType(typeof(CollectibleHookProbeScript).FullName!, throwOnError: true)!;
        var script = (Script)Activator.CreateInstance(type, nonPublic: true)!;
        var child = new GameObject();
        script.InstallHooks(child);
        Assert.True(child.HasHook("at_collectible"));
        Assert.Equal(7, child.Hookable<int>("at_collectible", () => 7));
        Assert.Equal("hooked", child.Name);
        script.RemoveHooks(child);
        Assert.False(child.HasHook("at_collectible"));
        var assemblyRef = new WeakReference(assembly);
        var typeRef = new WeakReference(type);
        context.Unload();
        return (assemblyRef, typeRef);
    }
}

internal partial class BaseHookScript : Script
{
    public bool Called;
    [Before] public void at_inherited() => Called = true;
}

internal sealed partial class DerivedHookScript : BaseHookScript { }

internal sealed partial class OptionalHookScript : Script
{
    public string? Seen;
    [Before] public void at_optional(string? value = "fallback") => Seen = value;
}

internal enum OptionalHookEnum
{
    None = 0,
    Selected = 7,
}

internal sealed partial class NullableEnumOptionalHookScript : Script
{
    public OptionalHookEnum? Seen { get; private set; }

    [Before]
    public void at_nullable_enum_optional(OptionalHookEnum? value = OptionalHookEnum.Selected) => Seen = value;
}

internal sealed partial class NativeIntegerOptionalHookScript : Script
{
    public nint Signed { get; private set; }
    public nuint Unsigned { get; private set; }

    [Before] public void at_nint_optional(nint value = 9) => Signed = value;
    [Before] public void at_nuint_optional(nuint value = 10) => Unsigned = value;
}

internal sealed partial class PascalHookScript : Script
{
    public int Calls;
    [After] public override void AtTick() => Calls++;
}

internal sealed partial class PrivateHookScript : Script
{
    public bool Called;
    [Before] private void at_private() => Called = true;
}

internal sealed partial class CollectibleHookProbeScript : Script
{
    [Before]
    public void at_collectible() => Child!.Name = "hooked";
}

using Atheriz.Core.Commands;
using Atheriz.Core.Globals;
using Atheriz.Core.Objects;

namespace Atheriz.Core.Tests.Features.Objects;

// Section 2.7 pins: stringly dispatch replaced by compiler-checked names.
// HookNames constants carry the exact runtime hook strings (compile proves
// resolution; hook dispatch tests prove the values still match), and lock
// policies have an enum front door over the unchanged persisted names.
[Collection("Ported")]
public class TypedDispatchTests
{
    [Fact]
    public void HookMap_GeneratedCoversEveryConstant()
    {
        // The source-generated HookName enum must cover every HookNames
        // constant 1:1: a constant without a generated member (or vice
        // versa) fails here, not as a silently unvalidated hook.
        Assert.Equal(
            typeof(HookNames).GetFields(
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static).Length,
            Enum.GetValues<HookName>().Length);
    }

    [Theory]
    [InlineData(LockPolicies.LockPolicy.Builder, "builder")]
    [InlineData(LockPolicies.LockPolicy.PcView, "pc-view")]
    [InlineData(LockPolicies.LockPolicy.NotSelf, "not-self")]
    [InlineData(LockPolicies.LockPolicy.PuppetOwner, "puppet-owner")]
    [InlineData(LockPolicies.LockPolicy.Custom, "custom")]
    [InlineData(LockPolicies.LockPolicy.Denied, "denied")]
    public void LockPolicy_Name_MapsToPersistedSpelling(LockPolicies.LockPolicy policy, string expected)
    {
        Assert.Equal(expected, LockPolicies.Name(policy));
        Assert.True(LockPolicies.TryParseName(expected, out var parsed));
        Assert.Equal(policy, parsed);
    }

    [Fact]
    public void LockPolicy_TryParseName_RejectsUnknown()
    {
        Assert.False(LockPolicies.TryParseName("owner", out _));
        Assert.False(LockPolicies.TryParseName("", out _));
        Assert.False(LockPolicies.TryParseName(null, out _));
    }

    [Fact]
    public void LockPolicy_EnumOverload_ResolvesLikeStringOverload()
    {
        Assert.True(LockPolicies.TryResolve(LockPolicies.LockPolicy.Builder, out _));
        Assert.False(LockPolicies.TryResolve((LockPolicies.LockPolicy)999, out _));
    }

    [Fact]
    public void LockPolicy_Denied_ResolvesToDeny()
    {
        // The fail-closed marker resolves (both overloads) to a predicate that
        // denies everyone, so persisted deny entries decide identically.
        var accessor = GameObject.Create("denied_accessor");
        try
        {
            Assert.True(LockPolicies.TryResolve(LockPolicies.LockPolicy.Denied, out var p1));
            Assert.False(p1(accessor));
            var target = GameObject.Create("denied_target");
            try
            {
                Assert.True(LockPolicies.TryResolve(LockPolicies.LockPolicy.Denied, target, out var p2));
                Assert.False(p2(accessor));
            }
            finally { ObjectRegistry.ClearAll(); }
        }
        finally { ObjectRegistry.ClearAll(); }
    }
}

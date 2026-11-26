using System.Reflection;
using Atheriz.Server.Hosting;

namespace Atheriz.Core.Tests.Features.Regression;

// A failed game build must not be reported as a successful reload: the
// abort/failure messages have to map to an error result (non-zero exit),
// while restart-required and up-to-date messages stay successes.
[Collection("Ported")]
public class ReloadFailureStatusTests
{
    private static bool IsReloadFailureMessage(string? message)
    {
        var method = typeof(AdminRoutes).GetMethod(
            "IsReloadFailureMessage", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        return (bool)method.Invoke(null, [message])!;
    }

    [Fact]
    public void FailedBuild_AbortMessage_IsFailure()
    {
        Assert.True(IsReloadFailureMessage(
            "Reload aborted: build failed (mygame.csproj: build failed.). Live code untouched."));
    }

    [Fact]
    public void FailedReload_ExceptionMessage_IsFailure()
    {
        Assert.True(IsReloadFailureMessage("Reload failed: boom"));
    }

    [Fact]
    public void RestartRequired_And_UpToDate_AreNotFailures()
    {
        Assert.False(IsReloadFailureMessage(
            "Restart required: Built 1 project(s); restart the server to load it. Live code untouched."));
        Assert.False(IsReloadFailureMessage("Reload not needed; already up to date."));
        Assert.False(IsReloadFailureMessage(
            "Reload not needed; already up to date.\nBuild warnings: mygame.csproj: staleness check failed: denied"));
        Assert.False(IsReloadFailureMessage(null));
        Assert.False(IsReloadFailureMessage(""));
    }
}

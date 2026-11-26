using Atheriz.Core.Plugins;
using Atheriz.Core.Tests;

namespace Atheriz.Core.Tests.Features.Objects;

// A source tree that cannot be fully inspected is not reported as up to
// date: the check fails closed and asks for a build.
[Collection("Ported")]
public sealed class BuildInspectionFailureNeedsBuildTests
{
    [Fact]
    public void DllNeedsBuild_UnreadableSubtree_ReportsNeedsBuild()
    {
        if (OperatingSystem.IsWindows()) return; // chmod semantics are POSIX-only
        using var env = GlobalTestEnv.Enter();
        var root = Path.Combine(Path.GetTempPath(), $"atheriz_buildprobe_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var locked = Path.Combine(root, "locked");
        try
        {
            var csproj = Path.Combine(root, "probe.csproj");
            File.WriteAllText(csproj, "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            var src = Path.Combine(root, "code.cs");
            File.WriteAllText(src, "class ProbeCode {}");
            var dllDir = Path.Combine(root, "bin", "Release", "net11.0");
            Directory.CreateDirectory(dllDir);
            var dll = Path.Combine(dllDir, "probe.dll");
            File.WriteAllBytes(dll, [0]);
            File.SetLastWriteTimeUtc(src, DateTime.UtcNow.AddHours(-2));
            File.SetLastWriteTimeUtc(csproj, DateTime.UtcNow.AddHours(-2));
            File.SetLastWriteTimeUtc(dll, DateTime.UtcNow);
            Assert.False(PluginBuilder.DllNeedsBuild(csproj, out _));

            Directory.CreateDirectory(locked);
            File.WriteAllText(Path.Combine(locked, "hidden.cs"), "class Hidden {}");
            File.SetUnixFileMode(locked, UnixFileMode.None);
            try
            {
                Assert.True(PluginBuilder.DllNeedsBuild(csproj, out var reason));
                Assert.NotEqual("", reason);
            }
            finally
            {
                File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}

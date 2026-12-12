using System.Globalization;
using System.Reflection;
using Atheriz.Server.Infrastructure;

namespace Atheriz.Core.Tests.Features.Hosting;

// Concurrent starters must not both claim one save directory: removing a
// stale pid file has to verify the file still holds the stale claim that
// was inspected, so a winner's fresh claim is never deleted mid-flight.
[Collection("Ported")]
public class PidStaleClaimRaceTests
{
    private static object NewClaim(int pid, DateTime? written)
    {
        var claimType = typeof(PidFile).Assembly.GetType("Atheriz.Server.Infrastructure.PidClaim")!;
        return Activator.CreateInstance(claimType, [pid, written])!;
    }

    private static object? TryReadClaim(string path)
        => typeof(PidFile).GetMethod("TryReadClaim", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [path]);

    private static bool TryRemoveStaleClaim(string pidPath, object? expected)
    {
        var method = typeof(PidFile).GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
            .Single(m => m.Name == "TryRemoveStaleClaim");
        return (bool)method.Invoke(null, [pidPath, expected])!;
    }

    private static string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "atheriz_stalerace_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void TryRemoveStaleClaim_MatchingStaleFile_RemovesIt()
    {
        var dir = NewDir();
        try
        {
            var pidPath = Path.Combine(dir, "server.pid");
            File.WriteAllText(pidPath, "99999999\n2020-01-01T00:00:00.0000000Z\n");
            var expected = TryReadClaim(pidPath);
            Assert.NotNull(expected);

            Assert.True(TryRemoveStaleClaim(pidPath, expected));
            Assert.False(File.Exists(pidPath));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void TryRemoveStaleClaim_ReplacedClaim_IsPreserved()
    {
        // A rival claimed between our verdict and our delete: the file now
        // holds a different claim, so the removal must refuse and leave the
        // winner's file alone.
        var dir = NewDir();
        try
        {
            var pidPath = Path.Combine(dir, "server.pid");
            File.WriteAllText(pidPath, "99999999\n2020-01-01T00:00:00.0000000Z\n");
            var stale = TryReadClaim(pidPath);
            Assert.NotNull(stale);

            File.WriteAllText(pidPath, "99999998\n2020-06-01T00:00:00.0000000Z\n");
            var winner = TryReadClaim(pidPath);
            Assert.NotNull(winner);

            Assert.False(TryRemoveStaleClaim(pidPath, stale));
            Assert.Equal(winner, TryReadClaim(pidPath));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void TryAcquire_ReplacesDeadStaleClaim()
    {
        // The verified delete must not break the normal path: a dead claim
        // is still replaced by a fresh acquire.
        var dir = NewDir();
        try
        {
            File.WriteAllText(
                Path.Combine(dir, "server.pid"), "99999999\n2020-01-01T00:00:00.0000000Z\n");
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            int freePort = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            Assert.True(PidFile.TryAcquire(dir, out var acquired, out var reason, freePort), reason);
            using (acquired)
            {
                var lines = File.ReadAllLines(Path.Combine(dir, "server.pid"));
                Assert.Equal(Environment.ProcessId, int.Parse(lines[0], CultureInfo.InvariantCulture));
            }
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}

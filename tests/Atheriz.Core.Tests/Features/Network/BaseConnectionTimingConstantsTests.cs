using System.Reflection;
using Atheriz.Core.Network;
using Atheriz.Core.Tests;

namespace Atheriz.Core.Tests.Features.Network;

// "Never busy" is an invariant, not a tuned value: it must stay NegativeInfinity.
[Collection("Ported")]
public sealed class BaseConnectionTimingConstantsTests
{
    [Fact]
    public void FreshConnection_LastInputBusy_IsNever()
    {
        // "Never busy" must be NegativeInfinity (like
        // AsyncThreadPool._lastFullLogSeconds): 0.0 is a real timestamp, not
        // "never", and suppresses the first window under any clock below it.
        using var env = GlobalTestEnv.Enter();
        var conn = new TestConnection();
        var field = typeof(BaseConnection).GetField("_lastInputBusy", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Assert.Equal(double.NegativeInfinity, (double)field.GetValue(conn)!);
    }
}

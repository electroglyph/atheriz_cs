using Atheriz.Core.Tests.Features.Regression;

namespace Atheriz.Core.Tests.Features.Regression;

// Pins for connection/input/setup behavior.
[Collection("Ported")]
public class ConnectionInputSetupTests
{
    // Id generation is a lock-free counter: unique under concurrency.
    [Fact]
    public void GenerateConnectionId_UniqueUnderConcurrency()
    {
        using var env = Atheriz.Core.Tests.GlobalTestEnv.Enter();
        var mgr = Atheriz.Core.Tests.Ported.PortedHelpers.MakeManager();
        try
        {
            var bag = new System.Collections.Concurrent.ConcurrentBag<string>();
            var threads = Enumerable.Range(0, 8).Select(_ => new Thread(() =>
            {
                for (int i = 0; i < 50; i++) bag.Add(mgr.GenerateConnectionId());
            })).ToList();
            threads.ForEach(t => t.Start());
            threads.ForEach(t => t.Join(10000));
            Assert.Equal(400, bag.Count);
            Assert.Equal(400, new HashSet<string>(bag).Count);
            var src = SourceScan.Read("src", "Atheriz.Core", "Network", "ConnectionManager.cs");
            Assert.Contains("Interlocked.Increment(ref _connectionCounter)", src);
        }
        finally { mgr.Atp.Stop(wait: false); }
    }
}

using System.Threading.Channels;
using Atheriz.Server.Hosting;

namespace Atheriz.Core.Tests.Features.ServerLog;

// Each server-log stream gets its own queue; a slow viewer must not grow
// that queue without bound while global logging keeps enqueueing.
[Collection("Ported")]
public class SseViewerBoundTests
{
    [Fact]
    public void ViewerQueue_DropsOldest_WhenViewerFallsBehind()
    {
        Channel<(long Seq, long Timestamp, string Text)> queue = ServerLogEndpoints.CreateViewerQueue();
        int capacity = ServerLogEndpoints.MaxViewerQueue;
        Assert.True(capacity > 0);

        for (long i = 1; i <= capacity + 200; i++)
            Assert.True(queue.Writer.TryWrite((i, 0, $"m{i}")));

        int kept = 0;
        long last = 0;
        while (queue.Reader.TryRead(out var item)) { kept++; last = item.Seq; }

        Assert.True(kept <= capacity);
        Assert.Equal(capacity + 200, last);
    }

    [Fact]
    public void ViewerQueue_FitsRecentHistoryPlusBurst()
    {
        // A viewer replaying the snapshot depth plus a live burst must not
        // lose anything: the bound has to cover normal catch-up with room.
        Channel<(long Seq, long Timestamp, string Text)> queue = ServerLogEndpoints.CreateViewerQueue();
        Assert.True(ServerLogEndpoints.MaxViewerQueue >= ServerLogEndpoints.MaxSnapshotLines * 2);

        for (long i = 1; i <= ServerLogEndpoints.MaxSnapshotLines * 2; i++)
            Assert.True(queue.Writer.TryWrite((i, 0, $"m{i}")));

        int kept = 0;
        while (queue.Reader.TryRead(out _)) kept++;
        Assert.Equal(ServerLogEndpoints.MaxSnapshotLines * 2, kept);
    }
}

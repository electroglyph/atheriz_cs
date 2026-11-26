using Atheriz.Core.Globals;
using Atheriz.Core.Objects;
using Atheriz.Core.Tests;

namespace Atheriz.Core.Tests.Features.Objects;

// Deleting a map-tracked object removes its listener and mapable presence:
// the deleted id stays out of map dictionaries and renders.
[Collection("Ported")]
public sealed class DeletedObjectLeavesMapTests
{
    [Fact]
    public void Delete_RemovesListenerAndMapablePresence()
    {
        using var env = GlobalTestEnv.Enter();
        var mh = new MapHandler(autoLoad: false);
        GlobalServices.SetMapHandler(mh);
        try
        {
            var mi = mh.EnsureMapInfo("mapdel", 0);
            var obj = GameObject.Create("MapToken");
            ObjectRegistry.AddObject(obj);
            mi.AddListener(obj);
            mi.AddMapable(obj);
            Assert.True(mi.Listeners.ContainsKey(obj.Id));
            Assert.True(mi.Objects.ContainsKey(obj.Id));

            obj.Delete();

            Assert.False(mi.Listeners.ContainsKey(obj.Id));
            Assert.False(mi.Objects.ContainsKey(obj.Id));
        }
        finally
        {
            ObjectRegistry.ClearAll();
            GlobalServices.Reset();
        }
    }
}

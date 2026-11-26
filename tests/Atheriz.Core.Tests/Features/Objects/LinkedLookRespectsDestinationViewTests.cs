using Atheriz.Core.Globals;
using Atheriz.Core.Objects;
using Atheriz.Core.Tests;

namespace Atheriz.Core.Tests.Features.Objects;

// Looking through a linked exit must respect the destination view lock: a
// denied destination resolves to no match instead of leaking its appearance.
[Collection("Ported")]
public sealed class LinkedLookRespectsDestinationViewTests
{
    [Fact]
    public void TryResolveLookTarget_DeniedDestinationView_ReturnsNull()
    {
        using var env = GlobalTestEnv.Enter();
        var nh = new NodeHandler(autoLoad: false);
        NodeHandler.SetCurrent(nh);
        var room = new Node(new Coord("denysrc", 0, 0, 0), desc: "Home room.");
        var dest = new Node(new Coord("denysrc", 0, 1, 0), desc: "Secret vault.");
        nh.AddNode(room);
        nh.AddNode(dest);
        room.AddLink(new NodeLink("north", dest.Coord, ["n"]));
        dest.AddLock("view", _ => false);
        var looker = GameObject.Create("Peeker", isPc: true);
        ObjectRegistry.AddObject(looker);

        Assert.Null(room.TryResolveLookTarget("north", looker));
    }
}

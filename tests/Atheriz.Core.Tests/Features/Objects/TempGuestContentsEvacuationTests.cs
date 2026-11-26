using Atheriz.Core.Globals;
using Atheriz.Core.Objects;
using Atheriz.Core.Persistence.Dto;
using Atheriz.Core.Tests;

namespace Atheriz.Core.Tests.Features.Objects;

[Collection("Ported")]
public sealed class TempGuestContentsEvacuationTests
{
    [Fact]
    public void TemporaryGuestDisconnect_MovesInventoryToFormerRoom()
    {
        using var env = GlobalTestEnv.Enter();
        var room = new Node(new Coord("limbo", 4, 4, 4));
            ObjectRegistry.AddObject(room);
            var guest = GameObject.Create("guest", isPc: true);
            guest.IsTemporary = true;
            ObjectRegistry.AddObject(guest);
            Assert.True(guest.MoveTo(room, force: true, announce: false));
            var item = GameObject.Create("sword");
            ObjectRegistry.AddObject(item);
            Assert.True(item.MoveTo(guest, force: true, announce: false));

            var session = new Session { Puppet = guest };
            guest.Session = session;
            session.AtConnect();
            session.Puppet = guest;
            session.AtDisconnect();

            Assert.True(guest.IsDeleted);
            Assert.Null(ObjectRegistry.GetSingle(guest.Id));
            var liveItem = ObjectRegistry.GetSingle(item.Id);
            Assert.NotNull(liveItem);
            Assert.False(liveItem!.IsDeleted);
            var itemRoom = liveItem.ResolveLocationObject();
            Assert.NotNull(itemRoom);
            Assert.Equal(room.Id, itemRoom!.Id);
    }

    [Fact]
    public void TemporaryGuestDisconnect_RemovesTemporaryChildWithGuest()
    {
        using var env = GlobalTestEnv.Enter();
        var room = new Node(new Coord("limbo", 1, 1, 1));
            ObjectRegistry.AddObject(room);
            var guest = GameObject.Create("guest2", isPc: true);
            guest.IsTemporary = true;
            ObjectRegistry.AddObject(guest);
            Assert.True(guest.MoveTo(room, force: true, announce: false));
            var tempToy = GameObject.Create("toy");
            tempToy.IsTemporary = true;
            ObjectRegistry.AddObject(tempToy);
            Assert.True(tempToy.MoveTo(guest, force: true, announce: false));

            var session = new Session { Puppet = guest };
            guest.Session = session;
            session.AtConnect();
            session.Puppet = guest;
            session.AtDisconnect();

            Assert.True(tempToy.IsDeleted);
    }
}

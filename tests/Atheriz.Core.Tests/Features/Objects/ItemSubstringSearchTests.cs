using Atheriz.Core.Commands;
using Atheriz.Core.Commands.LoggedIn;
using Atheriz.Core.Globals;
using Atheriz.Core.Objects;
using Atheriz.Core.Tests.Ported;

namespace Atheriz.Core.Tests.Features.Objects;

[Collection("Ported")]
public class ItemSubstringSearchTests
{
    [Fact]
    public void ItemCommands_NameAndAliasFragments_FindTheSameItem()
    {
        using var env = GlobalTestEnv.Enter();
        var room = new Node(new Coord("search", 0, 0, 0));
        ObjectRegistry.AddObject(room);
        var caller = PortedHelpers.MakeCaller("Alice", Privilege.Player, room);
        var item = AddItem("marble commode", room);
        item.Desc = "A polished wooden seat.";
        item.Aliases = ["bathroom fixture"];

        Run(new LookCommand(), caller, "comm");
        Assert.Contains(caller.PeekMessages(), message => message.Contains(item.Desc));
        Run(new GetCommand(), caller, "ARBL OMM");
        Assert.Contains(item.Id, caller.ContentsSnapshot);
        Run(new DropCommand(), caller, "IXTU");
        Assert.Contains(item.Id, room.ContentsSnapshot);
    }

    [Fact]
    public void SearchWithFallback_ExactRoomWordTakesPrecedenceOverInventoryFragment()
    {
        using var env = GlobalTestEnv.Enter();
        var room = new Node(new Coord("precedence", 0, 0, 0));
        ObjectRegistry.AddObject(room);
        var caller = PortedHelpers.MakeCaller("Alice", Privilege.Player, room);
        var carried = AddItem("pinwheel", caller);
        var pin = AddItem("silver pin", room);

        Assert.Same(pin, Assert.Single(CommandHelpers.SearchWithFallback(caller, "pin")));
        pin.AddLock("view", _ => false);
        Assert.Same(carried, Assert.Single(CommandHelpers.SearchWithFallback(caller, "pin")));
    }

    [Fact]
    public void Search_IndexedFragment_SelectsFromVisibleMatches()
    {
        using var env = GlobalTestEnv.Enter();
        var bag = GameObject.Create("bag");
        bag.IsContainer = true;
        ObjectRegistry.AddObject(bag);
        AddItem("wooden spool", bag);
        AddItem("wooden spoon", bag).AddLock("view", _ => false);
        AddItem("silver spoon", bag);
        var all = bag.Search("all poo");
        Assert.Equal(2, all.Count);
        Assert.Same(all[1], Assert.Single(bag.Search("poo 2")));
        Assert.Empty(bag.Search("poo 3"));
    }

    private static GameObject AddItem(string name, GameObject location)
    {
        var item = GameObject.Create(name);
        ObjectRegistry.AddObject(item);
        item.MoveTo(location);
        return item;
    }

    private static void Run(Command command, GameObject caller, string args)
    {
        var (action, target, parsed) = command.Execute(caller, args, command.Key);
        if (action is not null) action(target!, parsed);
        else command.Run(caller, parsed);
    }
}

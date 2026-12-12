using Atheriz.Core.Globals;
using Atheriz.Core.Persistence;
// Pins for the typed SaveOperation row: the checkpoint row carries the object
// id plus its DTO JSON payload (no SQL text, no positional params), and the
// flag truth table (non-clearing restores, clearing leaves cleared) is unchanged.
using Atheriz.Core.Objects;
using Atheriz.Core.Persistence.Dto;

namespace Atheriz.Core.Tests.Features.Persistence;

[Collection("Ported")]
public sealed class GameObjectSaveOperationTests
{
    [Fact]
    public void GetSaveOperation_NonClearing_CarriesIdAndJson()
    {
        using var env = GlobalTestEnv.Enter();
        var obj = GameObject.Create("saved-plain");
        var op = obj.GetSaveOperation();
        Assert.Equal(obj.Id, op.Id);
        var dto = GameObjectDtoSerializer.FromJson(op.Json);
        Assert.Equal(obj.Id, dto.Id);
        Assert.Equal("saved-plain", dto.Name);
    }

    [Fact]
    public void GetSaveOperationClearing_CarriesIdAndJson()
    {
        using var env = GlobalTestEnv.Enter();
        var obj = GameObject.Create("saved-clearing");
        var op = obj.GetSaveOperationClearing();
        Assert.Equal(obj.Id, op.Id);
        var dto = GameObjectDtoSerializer.FromJson(op.Json);
        Assert.Equal(obj.Id, dto.Id);
        Assert.Equal("saved-clearing", dto.Name);
    }

    [Fact]
    public void GetSaveOperation_BothPaths_ShareOneCore()
    {
        using var env = GlobalTestEnv.Enter();
        var obj = GameObject.Create("saved-twin");
        var plain = obj.GetSaveOperation();
        var clearing = obj.GetSaveOperationClearing();
        Assert.Equal(plain.Id, clearing.Id);
        var a = GameObjectDtoSerializer.FromJson(plain.Json);
        var b = GameObjectDtoSerializer.FromJson(clearing.Json);
        Assert.Equal(a.Name, b.Name);
        // Both rows snapshot with the flag cleared (the non-clearing path
        // restores it on the live object afterwards, not in the row).
        Assert.False(a.IsModified);
        Assert.False(b.IsModified);
    }

    [Fact]
    public void GetSaveOperation_Success_RestoresModifiedFlag()
    {
        using var env = GlobalTestEnv.Enter();
        var obj = GameObject.Create("saved-dirty");
        Assert.True(obj.IsModified);
        obj.GetSaveOperation();
        Assert.True(obj.IsModified);
    }

    [Fact]
    public void GetSaveOperationClearing_Success_LeavesModifiedFlagCleared()
    {
        using var env = GlobalTestEnv.Enter();
        var obj = GameObject.Create("saved-cleared");
        Assert.True(obj.IsModified);
        obj.GetSaveOperationClearing();
        Assert.False(obj.IsModified);
    }

    [Fact]
    public void SaveObjects_ForceIncludesCleanObjectsButSkipsTemporaryObjectsAndNodes()
    {
        using var env = GlobalTestEnv.Enter();
        var clean = GameObject.Create("clean and persistent");
        clean.IsModified = false;
        var dirty = GameObject.Create("dirty and persistent");
        var temporary = GameObject.Create("temporary");
        temporary.IsTemporary = true;
        var node = new Node(new Coord("save", 0, 0, 0));
        foreach (var obj in new GameObject[] { clean, dirty, temporary, node }) ObjectRegistry.AddObject(obj);

        using (var db = new AtherizDbContext(env.TempPath))
        {
            ObjectRegistry.SaveObjects(db);
            Assert.Equal(dirty.Id, Assert.Single(db.Objects).Id);
        }
        using (var db = new AtherizDbContext(env.TempPath))
        {
            ObjectRegistry.SaveObjects(db, force: true);
            Assert.Equal([clean.Id, dirty.Id], db.Objects.Select(row => row.Id).Order().ToArray());
        }
    }

    private sealed class ChangeAfterSnapshot : GameObject
    {
        public Action? OnSnapshot { get; set; }

        public override SaveOperation GetSaveOperationClearing()
        {
            var operation = base.GetSaveOperationClearing();
            var change = OnSnapshot;
            OnSnapshot = null;
            change?.Invoke();
            return operation;
        }
    }

    [Fact]
    public void SaveObjects_ReplacementAfterSerializationDoesNotWriteStaleRow()
    {
        using var env = GlobalTestEnv.Enter();
        var original = new ChangeAfterSnapshot { Name = "stale instance", IsModified = true };
        var replacement = new GameObject { Id = original.Id, Name = "live instance", IsModified = true };
        original.OnSnapshot = () => ObjectRegistry.AddObject(replacement);
        ObjectRegistry.AddObject(original);

        using (var db = new AtherizDbContext(env.TempPath))
        {
            ObjectRegistry.SaveObjects(db);
            Assert.Empty(db.Objects);
        }
        using var retry = new AtherizDbContext(env.TempPath);
        ObjectRegistry.SaveObjects(retry);
        Assert.Equal("live instance", GameObjectDtoSerializer.FromJson(Assert.Single(retry.Objects).Data).Name);
    }

    [Fact]
    public void SaveObjects_MutationAfterSerializationPersistsOnNextSave()
    {
        using var env = GlobalTestEnv.Enter();
        var obj = new ChangeAfterSnapshot { Name = "first edit", IsModified = true };
        obj.OnSnapshot = () => obj.Name = "second edit";
        ObjectRegistry.AddObject(obj);

        using (var db = new AtherizDbContext(env.TempPath))
        {
            ObjectRegistry.SaveObjects(db);
            Assert.Equal("first edit", GameObjectDtoSerializer.FromJson(Assert.Single(db.Objects).Data).Name);
        }
        using var retry = new AtherizDbContext(env.TempPath);
        ObjectRegistry.SaveObjects(retry);
        Assert.Equal("second edit", GameObjectDtoSerializer.FromJson(Assert.Single(retry.Objects).Data).Name);
    }

    [Fact]
    public void SaveObjects_DeletionOnlyCheckpointRemovesPersistedRow()
    {
        using var env = GlobalTestEnv.Enter();
        var obj = GameObject.Create("persistent item");
        ObjectRegistry.AddObject(obj);
        using (var db = new AtherizDbContext(env.TempPath))
        {
            ObjectRegistry.SaveObjects(db);
            Assert.Equal(obj.Id, Assert.Single(db.Objects).Id);
        }

        ObjectRegistry.RemoveObject(obj);
        ObjectRegistry.NoteDeleted(obj.Id);
        using var probe = new AtherizDbContext(env.TempPath);
        ObjectRegistry.SaveObjects(probe);
        Assert.Empty(probe.Objects);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IncrementalCheckpointRestoresInventoryAfterDirectMembershipChange(bool add)
    {
        using var env = GlobalTestEnv.Enter();
        var bag = GameObject.Create("bag", isContainer: true);
        var item = GameObject.Create("coin");
        ObjectRegistry.AddObject(bag);
        ObjectRegistry.AddObject(item);
        if (!add) bag.AddObject(item);
        var settings = Settings.AtherizSettings.Global;
        Assert.Empty(CheckpointWriter.WriteCheckpoint(settings, "seed", includeTime: false));
        if (add) bag.AddObject(item);
        else bag.RemoveObject(item);
        Assert.Empty(CheckpointWriter.WriteCheckpoint(settings, "inventory", includeTime: false));
        using var db = new AtherizDbContext(env.TempPath);
        ObjectRegistry.LoadObjects(db);
        var restored = ObjectRegistry.GetSingle(bag.Id);
        var child = ObjectRegistry.GetSingle(item.Id);
        Assert.NotNull(restored);
        Assert.NotNull(child);
        Assert.Equal(add, restored.ContentsSnapshot.Contains(item.Id));
        Assert.Same(add ? restored : null, child.ResolveLocationObject());
    }

    [Fact]
    public void TransferDuringCheckpointRestoresExactlyOneContainer()
    {
        using var env = GlobalTestEnv.Enter();
        var source = GameObject.Create("source", isContainer: true);
        var destination = GameObject.Create("destination", isContainer: true);
        var item = GameObject.Create("item");
        ObjectRegistry.AddObject(source);
        ObjectRegistry.AddObject(destination);
        ObjectRegistry.AddObject(item);
        source.AddObject(item);
        bool moved = false;
        GameObjectDtoSerializer.ToJsonHook = dto =>
        {
            if (dto.Id == source.Id) moved = item.MoveTo(destination, force: true);
            return System.Text.Json.JsonSerializer.Serialize(dto, JsonOptions.Default);
        };
        try
        {
            Assert.Empty(CheckpointWriter.WriteCheckpoint(Settings.AtherizSettings.Global, "transfer", includeTime: false));
        }
        finally { GameObjectDtoSerializer.ToJsonHook = null; }
        Assert.True(moved);
        using var db = new AtherizDbContext(env.TempPath);
        ObjectRegistry.LoadObjects(db);
        var child = ObjectRegistry.GetSingle(item.Id);
        Assert.NotNull(child);
        var parent = Assert.Single(ObjectRegistry.FilterBy(o => o.ContentsSnapshot.Contains(item.Id)));
        Assert.Same(child.ResolveLocationObject(), parent);
    }

    [Fact]
    public void ParentOnlyLinkSurvivesRepeatedCheckpointsUntilRemoved()
    {
        using var env = GlobalTestEnv.Enter();
        var parent = GameObject.Create("parent");
        var child = GameObject.Create("child");
        ObjectRegistry.AddObject(parent);
        ObjectRegistry.AddObject(child);
        parent.AddContent(child.Id);
        for (int i = 0; i < 3; i++)
        {
            Assert.Empty(CheckpointWriter.WriteCheckpoint(Settings.AtherizSettings.Global, "contents", includeTime: false));
            using var db = new AtherizDbContext(env.TempPath);
            ObjectRegistry.LoadObjects(db);
            var restored = ObjectRegistry.GetSingle(parent.Id);
            Assert.NotNull(restored);
            Assert.Equal(i < 2, restored.ContentsSnapshot.Contains(child.Id));
            if (i == 1) restored.RemoveContent(child.Id);
            else restored.IsModified = true;
        }
    }
}

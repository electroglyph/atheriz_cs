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
}

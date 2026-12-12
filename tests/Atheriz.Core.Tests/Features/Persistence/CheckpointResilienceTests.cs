using Atheriz.Core.Commands.LoggedIn;
using Atheriz.Core.Persistence.Dto;
using Atheriz.Core.Globals;
using Atheriz.Core.Objects;
using Atheriz.Core.Persistence;
using Atheriz.Core.Tests;
using Microsoft.EntityFrameworkCore;

namespace Atheriz.Core.Tests.Features.Persistence;

// Failure-isolation contracts: one bad row/table must not take down the world.
[Collection("Ported")]
public class CheckpointResilienceTests
{
    [Fact]
    public void SaveCommand_GameDataFails_RollsBackWorldAndGameDataThenRetriesBoth()
    {
        using var env = GlobalTestEnv.Enter();
        var saver = GameObject.Create("saver", isPc: true);
        ObjectRegistry.AddObject(saver);
        using (var db = new AtherizDbContext(env.TempPath))
        {
            db.Database.EnsureCreated();
            db.Database.ExecuteSqlRaw("CREATE TABLE game_state (value INTEGER)");
        }
        bool fail = true;
        var command = new SaveCommand
        {
            SaveGameData = db =>
            {
                db.Database.ExecuteSqlRaw("INSERT INTO game_state VALUES (1)");
                if (fail) throw new InvalidOperationException("game write failed");
            }
        };
        command.Run(saver, null);
        Assert.Contains(saver.PeekMessages(), m => m.Contains("Save game data failed: game write failed"));
        using (var db = new AtherizDbContext(env.TempPath))
        {
            Assert.Null(db.Objects.Find(saver.Id));
            Assert.Empty(db.Database.SqlQueryRaw<int>("SELECT value FROM game_state"));
        }
        fail = false;
        command.Run(saver, null);
        using var probe = new AtherizDbContext(env.TempPath);
        Assert.NotNull(probe.Objects.Find(saver.Id));
        Assert.Equal(1, Assert.Single(probe.Database.SqlQueryRaw<int>("SELECT value FROM game_state")));
    }

    // --- Failed map load keeps prior state ---

    [Fact]
    public void SaveObjects_ContextFailsBeforeTransaction_NextSaveWritesObject()
    {
        using var env = GlobalTestEnv.Enter();
        var obj = GameObject.Create("checkpoint retry");
        ObjectRegistry.AddObject(obj);
        var closedContext = new AtherizDbContext(env.TempPath);
        closedContext.Dispose();
        Assert.Throws<ObjectDisposedException>(() => ObjectRegistry.SaveObjects(closedContext));
        using (var db = new AtherizDbContext(env.TempPath)) ObjectRegistry.SaveObjects(db);
        using var probe = new AtherizDbContext(env.TempPath);
        Assert.NotNull(probe.Objects.Find(obj.Id));
    }

    [Fact]
    public void MapHandler_FailedLoad_PreservesLiveMap()
    {
        // A load whose rows are all corrupt must leave the live map untouched
        // (MapHandler.cs:891-917): transient corruption is not a deletion, so
        // live entries must survive instead of being swapped out for empty.
        using var env = GlobalTestEnv.Enter();
        var mh = new MapHandler(autoLoad: false);
        mh.SetMapInfo("zona", 0, new MapInfo());
        using (var db = new AtherizDbContext(env.TempPath)) { db.Database.EnsureCreated(); mh.Save(db, force: true); }
        mh.SetMapInfo("live-only", 0, new MapInfo());
        using (var db = new AtherizDbContext(env.TempPath))
        {
            foreach (var row in db.MapData.ToList()) row.Data = "{corrupt-json";
            db.SaveChanges();
        }
        using (var db = new AtherizDbContext(env.TempPath)) { mh.Load(db); }
        Assert.NotNull(mh.GetMapInfo("zona", 0));
        Assert.NotNull(mh.GetMapInfo("live-only", 0));
    }

    // --- Deleted node rows stay deleted ---

    [Fact]
    public void NodeHandler_DeletedRow_StaysDeletedAfterLoad()
    {
        // Rows deleted from the database must not resurrect from memory on the
        // next load (NodeHandler.cs:62-94 never clears missing areas): after a
        // delete plus load the node must be gone from the handler and the
        // registry instead of being rewritten on the following save.
        using var env = GlobalTestEnv.Enter();
        var nh = new NodeHandler(autoLoad: false);
        NodeHandler.SetCurrent(nh);
        try
        {
            var coord = new Coord("limbo", 0, 0, 0);
            var node = new Node(coord);
            if (ObjectRegistry.Get(node.Id).Count == 0) ObjectRegistry.AddObject(node);
            nh.AddNode(node);
            using (var db = new AtherizDbContext(env.TempPath)) { db.Database.EnsureCreated(); nh.Save(db, force: true); }
            using (var db = new AtherizDbContext(env.TempPath))
            {
                var rows = db.Areas.Where(r => r.Name == "limbo").ToList();
                Assert.NotEmpty(rows);
                db.Areas.RemoveRange(rows);
                db.SaveChanges();
            }
            using (var db = new AtherizDbContext(env.TempPath)) { nh.Load(db); }
            Assert.Null(nh.GetNode(coord));
            Assert.Empty(ObjectRegistry.Get(node.Id));
        }
        finally { NodeHandler.SetCurrent(null); }
    }

    // --- One poison row must not abort the checkpoint ---

    private sealed class PoisonObject : GameObject
    {
        public PoisonObject(int id)
        {
            Id = id;
            Name = "poison";
            IsModified = true;
        }
        public override global::Atheriz.Core.Persistence.Dto.SaveOperation GetSaveOperationClearing()
            => throw new InvalidOperationException("injected poison row");
    }

    [Fact]
    public void SaveObjects_PoisonRow_AbortsCheckpointAndRestoresFlags()
    {
        // A poison row is skipped and reported: healthy rows still commit
        // (clean), the poison row is never written and stays dirty, and the
        // error does not propagate.
        using var env = GlobalTestEnv.Enter();
        var a = GameObject.Create("healthy-a");
        ObjectRegistry.AddObject(a);
        var b = GameObject.Create("healthy-b");
        ObjectRegistry.AddObject(b);
        var poison = new PoisonObject(GameObject.GetNextId());
        ObjectRegistry.AddObject(poison);
        using (var db = new AtherizDbContext(env.TempPath)) { db.Database.EnsureCreated(); }
        using (var db = new AtherizDbContext(env.TempPath))
        {
            var ex = Record.Exception(() => ObjectRegistry.SaveObjects(db, force: true));
            Assert.Null(ex);
        }
        Assert.False(a.IsModified);
        Assert.False(b.IsModified);
        Assert.True(poison.IsModified);
        using (var probe = new AtherizDbContext(env.TempPath))
        {
            Assert.NotNull(probe.Objects.Find(a.Id));
            Assert.NotNull(probe.Objects.Find(b.Id));
            Assert.Null(probe.Objects.Find(poison.Id));
        }
    }

    // --- Node load must not burn generator ids ---

    [Fact]
    public void NodeHandler_Load_DoesNotBurnIdGenerator()
    {
        // Loading rows must adopt the ids stored in the rows
        // (Node.cs:58-75 registers a transient id per row before replacing
        // it): loading low ids over a high generator watermark must leave the
        // watermark untouched instead of consuming one value per row on a
        // registration that is immediately thrown away.
        using var env = GlobalTestEnv.Enter();
        var seed = new NodeHandler(autoLoad: false);
        NodeHandler.SetCurrent(seed);
        try
        {
            var n0 = new Node(new Coord("limbo", 0, 0, 0));
            if (ObjectRegistry.Get(n0.Id).Count == 0) ObjectRegistry.AddObject(n0);
            seed.AddNode(n0);
            var n1 = new Node(new Coord("limbo", 4, 0, 0));
            if (ObjectRegistry.Get(n1.Id).Count == 0) ObjectRegistry.AddObject(n1);
            seed.AddNode(n1);
            using (var db = new AtherizDbContext(env.TempPath)) { db.Database.EnsureCreated(); seed.Save(db, force: true); }
        }
        finally { NodeHandler.SetCurrent(null); }
        ObjectRegistry.ClearAll();
        IdGenerator.SetId(100);
        var loader = new NodeHandler(autoLoad: false);
        NodeHandler.SetCurrent(loader);
        try
        {
            using (var db = new AtherizDbContext(env.TempPath)) { loader.Load(db); }
            Assert.Equal(100, IdGenerator.GetId());
            Assert.NotEmpty(ObjectRegistry.Get(0));
            Assert.NotEmpty(ObjectRegistry.Get(1));
            Assert.Empty(ObjectRegistry.Get(101));
            Assert.Empty(ObjectRegistry.Get(102));
        }
        finally { NodeHandler.SetCurrent(null); }
    }

    [Theory]
    [InlineData("dirty", false)]
    [InlineData("clean", true)]
    public void WriteCheckpoint_JournalFailure_ReportsWhetherWorldCommitted(string state, bool committed)
    {
        using var env = GlobalTestEnv.Enter();
        var settings = Settings.AtherizSettings.Global;
        var obj = GameObject.Create("before checkpoint");
        ObjectRegistry.AddObject(obj);
        Assert.Empty(CheckpointWriter.WriteCheckpoint(settings, "seed", includeTime: false));
        obj.Name = "after checkpoint";
        using (var db = new AtherizDbContext(env.TempPath))
        {
            var condition = committed ? "clean" : "dirty";
            db.Database.ExecuteSqlRaw("""
                CREATE TRIGGER reject_checkpoint BEFORE UPDATE ON checkpoints
                WHEN NEW.State = 'STATE' BEGIN SELECT RAISE(ABORT, 'injected journal failure'); END;
                """.Replace("STATE", condition, StringComparison.Ordinal));
        }
        var failure = Assert.Single(CheckpointWriter.WriteCheckpoint(settings, "test", includeTime: false));
        Assert.Equal($"journal-{state}", failure.Name);
        Assert.Equal(committed, failure.Message.Contains("World committed", StringComparison.Ordinal));
        Assert.Equal(!committed, obj.IsModified);
        Assert.Equal(committed, CheckpointJournal.IsDirty(env.TempPath));
        using var probe = new AtherizDbContext(env.TempPath);
        var row = Assert.Single(probe.Objects);
        Assert.Equal(committed ? "after checkpoint" : "before checkpoint",
            GameObjectDtoSerializer.FromJson(row.Data).Name);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task WriteCheckpoint_BusyGate_PreservesJournalAndPendingWorldChanges()
    {
        using var env = await GlobalTestEnv.EnterAsync();
        var settings = Settings.AtherizSettings.Global;
        var map = GlobalServices.GetMapHandler();
        var obj = GameObject.Create("before admission");
        var originalLocation = LocationRef.FromCoord(new Coord("original floor", 0, 0, 0));
        obj.Location = originalLocation;
        ObjectRegistry.AddObject(obj);
        Assert.Empty(CheckpointWriter.WriteCheckpoint(settings, "seed", includeTime: false));
        string token;
        using (var db = new AtherizDbContext(env.TempPath)) token = db.Checkpoints.Single().Token;

        obj.Name = "after admission";
        var location = LocationRef.FromCoord(new Coord("new floor", 1, 2, 0));
        obj.Location = location;
        map.SetMapInfo("new floor", 0, new MapInfo { IsModified = true });
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = Task.Run(() =>
        {
            Assert.True(DbWriteGate.TryEnter(TimeSpan.FromSeconds(5)));
            try
            {
                held.Set();
                Assert.True(release.Wait(TimeSpan.FromSeconds(45)));
            }
            finally { DbWriteGate.Exit(); }
        });
        try
        {
            Assert.True(held.Wait(TimeSpan.FromSeconds(6)));
            var failure = Assert.Single(CheckpointWriter.WriteCheckpoint(settings, "busy", includeTime: false));
            Assert.Equal("gate", failure.Name);
        }
        finally
        {
            release.Set();
            await holder.WaitAsync(TimeSpan.FromSeconds(5));
        }
        using (var db = new AtherizDbContext(env.TempPath))
        {
            Assert.Equal(token, db.Checkpoints.Single().Token);
            var persisted = GameObjectDtoSerializer.FromJson(db.Objects.Single().Data);
            Assert.Equal("before admission", persisted.Name);
            Assert.Equal(originalLocation, persisted.Location);
            Assert.Empty(db.MapData);
        }
        Assert.True(obj.IsModified);
        Assert.Empty(CheckpointWriter.WriteCheckpoint(settings, "retry", includeTime: false));
        using var saved = new AtherizDbContext(env.TempPath);
        var persistedAfterRetry = GameObjectDtoSerializer.FromJson(saved.Objects.Single().Data);
        Assert.Equal("after admission", persistedAfterRetry.Name);
        Assert.Equal(location, persistedAfterRetry.Location);
        Assert.Single(saved.MapData);
    }

    private sealed class FailingMap : MapHandler
    {
        public FailingMap() : base(autoLoad: false) { }
        public int Attempts { get; private set; }
        public override void Save(AtherizDbContext db, bool force = false)
        {
            Attempts++;
            throw new InvalidOperationException("map unavailable");
        }
    }

    [Fact]
    public void WriteCheckpoint_SectionFailure_RestoresDirtyObjectsAndDeletesForRetry()
    {
        using var env = GlobalTestEnv.Enter();
        var settings = Settings.AtherizSettings.Global;
        var changed = GameObject.Create("before rollback");
        var removed = GameObject.Create("to be deleted");
        ObjectRegistry.AddObject(changed);
        ObjectRegistry.AddObject(removed);
        Assert.Empty(CheckpointWriter.WriteCheckpoint(settings, "seed", includeTime: false));
        changed.Name = "after rollback";
        ObjectRegistry.RemoveObject(removed);
        ObjectRegistry.NoteDeleted(removed.Id);

        var map = new FailingMap();
        var failure = Assert.Single(CheckpointWriter.WriteCheckpoint(settings, "rollback", map, includeTime: false));
        Assert.Equal("map", failure.Name);
        Assert.Equal(2, map.Attempts);
        Assert.True(changed.IsModified);
        Assert.True(CheckpointJournal.IsDirty(env.TempPath));
        using (var db = new AtherizDbContext(env.TempPath))
        {
            Assert.Contains("before rollback", db.Objects.Find(changed.Id)?.Data);
            Assert.NotNull(db.Objects.Find(removed.Id));
        }

        Assert.Empty(CheckpointWriter.WriteCheckpoint(settings, "retry", includeTime: false));
        using var probe = new AtherizDbContext(env.TempPath);
        Assert.Contains("after rollback", Assert.Single(probe.Objects).Data);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CheckpointCallers_ReportRefusedAdmission(bool autosave)
    {
        using var env = GlobalTestEnv.Enter();
        using var log = new CaptureAtherizLog();
        using var finished = new ManualResetEventSlim();
        var caller = GameObject.Create("save operator", privilege: Privilege.Admin);
        Task? save = null;
        await Task.Run(() =>
        {
            Assert.True(DbWriteGate.TryEnter(TimeSpan.FromSeconds(5)));
            try
            {
                // A fork inherits the gate's context but cannot enter while
                // the parent owns it. The independent timeout is tested separately.
                save = Task.Run(() =>
                {
                    try
                    {
                        if (autosave) Autosave.AutosaveTick();
                        else new SaveCommand().Run(caller, "");
                    }
                    finally { finished.Set(); }
                });
                Assert.True(finished.Wait(TimeSpan.FromSeconds(5)));
            }
            finally { DbWriteGate.Exit(); }
        }).WaitAsync(TimeSpan.FromSeconds(12));
        Assert.NotNull(save);
        await save.WaitAsync(TimeSpan.FromSeconds(5));

        if (autosave)
            Assert.Contains("Autosave failed for: gate", log.Read(), StringComparison.Ordinal);
        else
            Assert.Contains(caller.PeekMessages(), message => message.Contains("gate failed", StringComparison.Ordinal));
    }

    private sealed class EditingMap : MapHandler
    {
        public EditingMap() : base(autoLoad: false) { }
        public Action? AfterSnapshot { get; set; }

        protected override string SerializeSnapshot(object dto)
        {
            AfterSnapshot?.Invoke();
            return base.SerializeSnapshot(dto);
        }
    }

    [Fact]
    public void MapEditDuringSerializationStaysDirtyUntilItsOwnCommit()
    {
        using var env = GlobalTestEnv.Enter();
        var maps = new EditingMap();
        var map = maps.EnsureMapInfo("river", 0);
        map.UpdateGrid((1, 0), "a");
        maps.AfterSnapshot = () => map.UpdateGrid((1, 0), "b");
        var settings = Settings.AtherizSettings.Global;
        Assert.Empty(CheckpointWriter.WriteCheckpoint(settings, "first", maps, includeTime: false));
        Assert.True(map.IsModified);
        Assert.Equal("a", new MapHandler().EnsureMapInfo("river", 0).PreGrid[(1, 0)]);
        maps.AfterSnapshot = null;
        Assert.Empty(CheckpointWriter.WriteCheckpoint(settings, "second", maps, includeTime: false));
        Assert.False(map.IsModified);
        Assert.Equal("b", new MapHandler().EnsureMapInfo("river", 0).PreGrid[(1, 0)]);
    }

    private sealed class UnavailableTime : GameTime
    {
        public UnavailableTime() : base(null, autoLoad: false) { }
        public override void Save(AtherizDbContext db) => throw new InvalidOperationException("clock unavailable");
    }

    [Fact]
    public void MapSaveRemainsPendingWhenALaterCheckpointSectionRollsBack()
    {
        using var env = GlobalTestEnv.Enter();
        var maps = new MapHandler(false);
        var map = maps.EnsureMapInfo("ridge", 0);
        map.UpdateGrid((0, 0), "x");
        var settings = Settings.AtherizSettings.Global;
        Assert.Single(CheckpointWriter.WriteCheckpoint(settings, "rollback", maps, time: new UnavailableTime()));
        Assert.True(map.IsModified);
        Assert.Null(new MapHandler().GetMapInfo("ridge", 0));
        Assert.Empty(CheckpointWriter.WriteCheckpoint(settings, "retry", maps, includeTime: false));
        Assert.Equal("x", new MapHandler().EnsureMapInfo("ridge", 0).PreGrid[(0, 0)]);
    }
}

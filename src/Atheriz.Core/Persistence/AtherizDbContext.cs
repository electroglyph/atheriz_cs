using Atheriz.Core.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace Atheriz.Core.Persistence;

/// <summary>
/// EF Core context. Single SQLite file at <c>{SavePath}/database.sqlite3</c>,
/// matching Python's <c>atheriz/database_setup.py:get_database</c>.
/// Uses serialized writes via SemaphoreSlim (replaces Database.lock RLock).
/// </summary>
public sealed class AtherizDbContext : DbContext
{
    internal List<(Action? Commit, Action? Rollback)>? CheckpointActions { get; set; }
    private readonly string _savePath;
    private readonly string _dbPath;

    public DbSet<ObjectRow> Objects => Set<ObjectRow>();
    public DbSet<MapDataRow> MapData => Set<MapDataRow>();
    public DbSet<AreaRow> Areas => Set<AreaRow>();
    public DbSet<TransitionRow> Transitions => Set<TransitionRow>();
    public DbSet<DoorRow> Doors => Set<DoorRow>();
    public DbSet<GameTimeRow> GameTime => Set<GameTimeRow>();
    public DbSet<CheckpointRow> Checkpoints => Set<CheckpointRow>();

    // Shared write gate lives in DbWriteGate (re-entrant RLock semantics).
    // (An earlier per-class SemaphoreSlim was removed: zero uses, DbWriteGate only.)

    private static bool _closed = false;
    private static readonly Lock _initLock = new();
    public static bool IsClosed { get { lock (_initLock) return _closed; } }

// clears _CLOSED flag for reset command (atheriz.py:1472)
    public static void ReopenDatabase()
    {
        lock (_initLock) _closed = false;
    }

    public static void CloseDatabase()
    {
        lock (_initLock) _closed = true;
    }

    // Instance close is instance-scoped: it closes this context's own
    // connection only. The old static-flag flip poisoned the whole process —
    // every later `new AtherizDbContext` on any thread threw, tearing
    // mid-checkpoint saves. Process-wide maintenance still uses the static
    // CloseDatabase/ReopenDatabase pair (reset command).
    private bool _instanceClosed;
    public bool IsInstanceClosed { get { lock (_initLock) return _instanceClosed; } }
    public void Close()
    {
        lock (_initLock) _instanceClosed = true;
        try { Database.CloseConnection(); } catch (Exception) { }
    }

    public AtherizDbContext(string savePath)
    {
        lock (_initLock)
        {
            if (_closed) throw new InvalidOperationException("database is closed; refusing to reopen");
        }
        PathGuards.GuardSavePath(savePath);
        _savePath = savePath;
        _dbPath = Path.Combine(_savePath, "database.sqlite3");
    }

    public AtherizDbContext(AtherizSettings settings) : this(AtherizDbContextFactory.ResolveSavePath(settings)) { }

    // For testing — in-memory or temp file via options (bypasses _closed guard)
    public AtherizDbContext(DbContextOptions<AtherizDbContext> options) : base(options)
    {
        _savePath = "";
        _dbPath = "";
    }

    protected override void OnConfiguring(DbContextOptionsBuilder options)
    {
        if (options.IsConfigured) return;
        if (!string.IsNullOrEmpty(_savePath))
            Directory.CreateDirectory(_savePath);
        options.UseSqlite($"Data Source={_dbPath};Cache=Shared");
    }

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<ObjectRow>().ToTable("objects");
        b.Entity<ObjectRow>().HasKey(x => x.Id);
        b.Entity<ObjectRow>().Property(x => x.Id).ValueGeneratedNever();

        b.Entity<MapDataRow>().ToTable("mapdata");
        b.Entity<MapDataRow>().HasKey(x => new { x.Area, x.Z });

        b.Entity<AreaRow>().ToTable("areas");
        b.Entity<TransitionRow>().ToTable("transitions");
        b.Entity<TransitionRow>().HasKey(x => new { x.FromArea, x.FromX, x.FromY, x.FromZ, x.ToArea, x.ToX, x.ToY, x.ToZ });
        b.Entity<DoorRow>().ToTable("doors");
        b.Entity<DoorRow>().HasKey(x => new { x.Area, x.X, x.Y, x.Z });
        b.Entity<GameTimeRow>().ToTable("gametime");
        b.Entity<GameTimeRow>().HasKey(x => x.Id);
        b.Entity<GameTimeRow>().Property(x => x.Id).ValueGeneratedNever();

        b.Entity<CheckpointRow>().ToTable("checkpoints");
        b.Entity<CheckpointRow>().HasKey(x => x.Id);
        b.Entity<CheckpointRow>().Property(x => x.Id).ValueGeneratedNever();
    }

    // Shared PRAGMA core for the WAL attempt + DELETE fallback: the journal_mode
    // is the only per-path variation (verified: synchronous + busy_timeout are
    // identical on all paths), so one helper emits identical SQL in identical order.
    private void ApplyPragmas(string journalMode)
    {
        // Literal SQL per mode (not interpolation): the only callers pass
        // "WAL" and "DELETE", so the switch arms emit identical statements.
        Database.ExecuteSqlRaw(journalMode switch
        {
            "WAL" => "PRAGMA journal_mode=WAL;",
            _ => "PRAGMA journal_mode=DELETE;",
        });
        Database.ExecuteSqlRaw("PRAGMA synchronous=NORMAL;");
        Database.ExecuteSqlRaw("PRAGMA busy_timeout=5000;");
    }

    private void ApplyWalPragmas()
    {
        // one statement per ExecuteSqlRaw. A multi-statement batch
        // applies provider-dependently (partial apply on mid-batch failure);
        // individual statements keep each pragma's success/failure explicit.
        // (Python database_setup.py:76 uses executescript for the same three.)
        try
        {
            ApplyPragmas("WAL");
        }
        catch (Exception ex)
        {
            // Loud: falling back to DELETE journaling on a multi-context workload
            // risks SQLITE_BUSY surfacing to saves; the fallback stays (port) but must be visible.
            AtherizLogger.LogError($"WAL pragmas failed ({ex.Message}); falling back to DELETE journal.", ex);
            try { ApplyPragmas("DELETE"); }
            catch (Exception ex2) { AtherizLogger.LogError($"WAL fallback pragmas failed: {ex2.Message}", ex2); }
        }
    }

    private void TryApplyWalPragmas()
    {
        try { ApplyWalPragmas(); } catch (Exception ex) { Console.Error.WriteLine($"WAL pragma fallback: {ex.Message}"); }
    }

    // truncate the WAL on shutdown so -wal/-shm files cannot grow
    // unbounded across restarts. Best-effort: runs after the final save.
    public void CheckpointWal()
    {
        DbWriteGate.Enter();
        try { Database.ExecuteSqlRaw("PRAGMA wal_checkpoint(TRUNCATE);"); }
        catch (Exception ex) { try { AtherizLogger.LogError($"WAL checkpoint failed: {ex.Message}", ex); } catch { Console.Error.WriteLine($"WAL checkpoint failed: {ex.Message}"); } }
        finally { DbWriteGate.Exit(); }
    }

    public async Task EnsureCreatedAsync(CancellationToken ct = default)
    {
        using (await DbWriteGate.EnterAsync(ct).ConfigureAwait(false))
        {
            await Database.EnsureCreatedAsync(ct).ConfigureAwait(false);
            TryApplyWalPragmas();
        }
    }

    public void EnsureCreated()
    {
        DbWriteGate.Enter();
        try
        {
            Database.EnsureCreated();
            TryApplyWalPragmas();
        }
        finally { DbWriteGate.Exit(); }
    }

    // Convenience: create tables if missing, mirroring do_setup() CREATE TABLE IF NOT EXISTS
    public static async Task<AtherizDbContext> CreateAndMigrateAsync(string savePath, CancellationToken ct = default)
    {
        var ctx = new AtherizDbContext(savePath);
        await ctx.EnsureCreatedAsync(ct).ConfigureAwait(false);
        return ctx;
    }
}

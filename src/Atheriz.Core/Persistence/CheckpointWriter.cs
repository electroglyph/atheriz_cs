using System.Diagnostics;
using Atheriz.Core.Globals;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Atheriz.Core.Persistence;

/// <summary>
/// One checkpoint shape for every save entry: a single
/// context with a single transaction covering objects, map, node, and time.
/// Each section still logs its own failure; the transaction commits only when
/// every section succeeded, so a crash never tears between tables. Section
/// failures roll back the healthy rows too. The journal is marked dirty before
/// the transaction and clean after the commit and its acknowledgments.
/// </summary>
public static class CheckpointWriter
{
    public sealed record SectionFailure(string Name, string Message);

    /// <summary>
    /// Runs the full checkpoint. Null map/nodes resolve from the live
    /// singletons; time saves only when <paramref name="includeTime"/> is set
    /// and a handler is available. Returns the failed sections (empty = clean).
    /// </summary>
    public static List<SectionFailure> WriteCheckpoint(
        AtherizSettings settings,
        string caller,
        MapHandler? map = null,
        NodeHandler? nodes = null,
        GameTime? time = null,
        bool includeTime = true,
        bool forceNodes = false) =>
        WriteCheckpoint(settings, caller, map, nodes, time, includeTime, forceNodes, null);

    internal static List<SectionFailure> WriteCheckpoint(
        AtherizSettings settings,
        string caller,
        MapHandler? map,
        NodeHandler? nodes,
        GameTime? time,
        bool includeTime,
        bool forceNodes,
        Action<AtherizDbContext>? saveGameData)
    {
        ArgumentNullException.ThrowIfNull(settings);
        string savePath = AtherizDbContextFactory.ResolveSavePath(settings);
        List<SectionFailure> failures = [];
        var wait = Stopwatch.StartNew();
        if (!DbWriteGate.TryEnter(TimeSpan.FromSeconds(30)))
        {
            const string message = "DbWriteGate held for over 30s; checkpoint was not admitted.";
            failures.Add(new("gate", message));
            AtherizLogger.LogRobust(LogLevel.Warning, $"checkpoint {caller}: {message} (waited {wait.Elapsed.TotalMilliseconds} milliseconds)");
            return failures;
        }

        wait.Stop();
        var hold = Stopwatch.StartNew();
        string stage = "journal-dirty";
        try
        {
            CheckpointJournal.MarkChecked(savePath, "dirty");
            stage = "context";
            using var db = AtherizDbContextFactory.Create(savePath);
            List<(Action? Commit, Action? Rollback)> actions = [];
            db.CheckpointActions = actions;
            bool committed = false;
            try
            {
                using var tx = db.Database.BeginTransaction();
                RunSections(db, failures, caller, map, nodes, time, includeTime, forceNodes);
                if (failures.Count == 0 && saveGameData is not null)
                    RunSection(db, failures, caller, "game data", saveGameData);
                if (failures.Count == 0)
                {
                    stage = "commit";
                    tx.Commit();
                    committed = true;
                }
            }
            finally
            {
                foreach (var (commit, rollback) in actions)
                    RunSection(db, failures, caller, committed ? "acknowledge" : "restore",
                        _ => (committed ? commit : rollback)?.Invoke());
            }

            if (failures.Count == 0)
            {
                stage = "journal-clean";
                CheckpointJournal.MarkChecked(savePath, "clean");
            }
        }
        catch (Exception ex)
        {
            var message = stage == "journal-clean" ? $"World committed; {ex.Message}" : ex.Message;
            failures.Add(new(stage, message));
            AtherizLogger.LogErrorRobust($"checkpoint {caller}: {stage} failed:\n{ex}");
        }
        finally
        {
            hold.Stop();
            DbWriteGate.Exit();
            AtherizLogger.LogInformationRobust($"checkpoint {caller} waited {wait.Elapsed.TotalMilliseconds} milliseconds and held the gate {hold.Elapsed.TotalMilliseconds} milliseconds ({failures.Count} failures).");
        }
        return failures;
    }

    private static void RunSections(
        AtherizDbContext db,
        List<SectionFailure> failures,
        string caller,
        MapHandler? map,
        NodeHandler? nodes,
        GameTime? time,
        bool includeTime,
        bool forceNodes)
    {
        RunSection(db, failures, caller, "objects", h => ObjectRegistry.SaveObjects(h));
        // Map/node saves get one same-context retry: a separate context would
        // hit SQLITE_BUSY against this open transaction (and break the very
        // atomicity the checkpoint exists for). The tracker is cleared first —
        // a failed SaveChanges may have left it poisoned; the save re-fetches
        // via Find. Objects are not wrapped: SaveObjects retries internally.
        RunSection(db, failures, caller, "map",
            h => Resolve(map, GlobalServices.GetMapHandler).Save(h),
            h => Resolve(map, GlobalServices.GetMapHandler).Save(h));
        RunSection(db, failures, caller, "nodes",
            h => Resolve(nodes, GlobalServices.GetNodeHandler).Save(h, forceNodes),
            h => Resolve(nodes, GlobalServices.GetNodeHandler).Save(h, forceNodes));
        if (includeTime)
            RunSection(db, failures, caller, "time",
                h => Resolve(time, GlobalServices.GetGameTime).Save(h));
    }

    private static T Resolve<T>(T? cached, Func<T> getter) where T : class
        => cached ?? getter();

    private static void RunSection(AtherizDbContext db, List<SectionFailure> failures, string caller, string name, Action<AtherizDbContext> save, Action<AtherizDbContext>? retry = null)
    {
        try { save(db); }
        catch (Exception ex)
        {
            if (retry is null)
            {
                failures.Add(new SectionFailure(name, ex.Message));
                AtherizLogger.LogErrorRobust($"checkpoint {caller}: {name} failed:\n{ex}");
                return;
            }
            try
            {
                db.ChangeTracker.Clear();
                retry(db);
            }
            catch (Exception retryEx)
            {
                failures.Add(new SectionFailure(name, retryEx.Message));
                AtherizLogger.LogErrorRobust($"checkpoint {caller}: {name} failed:\n{retryEx}");
            }
        }
    }
}

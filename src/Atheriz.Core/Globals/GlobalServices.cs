// Centralized lazy singletons via Lazy<T> (execution-and-publication).
using Atheriz.Core.Concurrency;
using Atheriz.Core.Network;

namespace Atheriz.Core.Globals;

public static class GlobalServices
{
    private static readonly Lock _resetGate = new();

    private static Lazy<AsyncThreadPool> _asyncThreadPool = FreshPool();
    private static Lazy<AsyncTicker> _asyncTicker = FreshTicker();
    private static volatile NodeHandler? _nodeHandler;
    private static volatile MapHandler? _mapHandler;
    private static volatile GameTime? _gameTime;
    private static Lazy<CmdSet> _loggedInCmdSet = FreshLoggedInCmdSet();
    private static Lazy<CmdSet> _unloggedInCmdSet = FreshUnloggedInCmdSet();
    private static Lazy<ConnectionManager> _connectionManager = FreshConnectionManager();

    // Reset and failed first reads restore the default factory for each lazy service.
    private static Lazy<AsyncThreadPool> FreshPool() =>
        new(CreatePool, LazyThreadSafetyMode.ExecutionAndPublication);
    private static Lazy<AsyncTicker> FreshTicker() =>
        new(() => new AsyncTicker(GetAsyncThreadPool()), LazyThreadSafetyMode.ExecutionAndPublication);
    private static Lazy<CmdSet> FreshLoggedInCmdSet() =>
        new(() => CommandRegistry.LoggedIn, LazyThreadSafetyMode.ExecutionAndPublication);
    private static Lazy<CmdSet> FreshUnloggedInCmdSet() =>
        new(() => CommandRegistry.UnloggedIn, LazyThreadSafetyMode.ExecutionAndPublication);
    private static Lazy<ConnectionManager> FreshConnectionManager() =>
        new(CreateConnectionManager, LazyThreadSafetyMode.ExecutionAndPublication);

    // The server channel needs live-validation (a deleted/renamed channel
    // must not be returned), so it stays a plain slot under the reset gate
    // instead of a Lazy.
    private static GameObject? _serverChannel;

    public static int GetId() => IdGenerator.GetId();
    public static void SetId(int id) => IdGenerator.SetId(id);
    public static int GetUniqueId() => IdGenerator.GetUniqueId();

    private static AsyncThreadPool CreatePool()
    {
        var settings = AtherizSettings.Global;
        int limit = settings.ThreadpoolLimit ?? Environment.ProcessorCount;
        if (limit < 1) limit = 1;
        return new AsyncThreadPool(
            maxThreads: limit,
            queueLimit: settings.ThreadpoolQueueLimit,
            reliefLimit: settings.ThreadpoolReliefLimit,
            watchdogSeconds: TimeSpan.FromSeconds(settings.ThreadpoolWatchdogSeconds),
            watchdogInterval: TimeSpan.FromSeconds(settings.ThreadpoolWatchdogInterval));
    }

    public static AsyncThreadPool GetAsyncThreadPool() => ReadSlot(ref _asyncThreadPool, FreshPool);

    public static AsyncTicker GetAsyncTicker() => ReadSlot(ref _asyncTicker, FreshTicker);

    // Boot publishes these services in stages. Reads never open a world database.
    public static NodeHandler GetNodeHandler() =>
        _nodeHandler ?? throw new InvalidOperationException("The node handler has not been initialized.");
    public static NodeHandler GetNodeHandler(AtherizSettings settings) => GetNodeHandler();
    public static MapHandler GetMapHandler() =>
        _mapHandler ?? throw new InvalidOperationException("The map handler has not been initialized.");
    public static MapHandler GetMapHandler(AtherizSettings settings) => GetMapHandler();
    public static MapHandler? GetMapHandlerOrDefault() => _mapHandler;
    public static GameTime GetGameTime() =>
        _gameTime ?? throw new InvalidOperationException("Game time has not been initialized.");
    public static GameTime GetGameTime(AtherizSettings settings) => GetGameTime();

    // Fault-tolerant slot read. Lazy<T> caches factory exceptions, but the
    // pre-Lazy manual singletons stored nothing on failure so later callers
    // retried — DoStartup leans on that: it logs boot failures and carries
    // on (a node handler whose database is briefly unavailable must stay
    // retryable, not wedged for the life of the process). A faulted read
    // therefore swaps in a fresh Lazy (only if nobody beat us to it) and
    // rethrows the original failure.
    private static T ReadSlot<T>(ref Lazy<T> slot, Func<Lazy<T>> fresh)
    {
        var snap = Volatile.Read(ref slot);
        try { return snap.Value; }
        catch
        {
            Interlocked.CompareExchange(ref slot, fresh(), snap);
            throw;
        }
    }

    // First-creation-wins for the settings-pinned overloads. The gate is
    // only taken while the slot is still uncreated; the created hot path
    // stays a lock-free Lazy read. A failed pinned creation wins nothing:
    // the slot falls back to the ambient maker so the next caller retries
    // with its own factory instead of inheriting the cached exception or
    // re-running the failed pinned factory (same contract as ReadSlot).
    private static T GetOrCreatePinned<T>(ref Lazy<T> slot, Func<T> factory, Func<Lazy<T>> ambientFresh)
    {
        var snap = Volatile.Read(ref slot);
        if (snap.IsValueCreated) return snap.Value;
        lock (_resetGate)
        {
            if (!slot.IsValueCreated)
                slot = new(factory, LazyThreadSafetyMode.ExecutionAndPublication);
            try { return slot.Value; }
            catch
            {
                slot = ambientFresh();
                throw;
            }
        }
    }

    // One choke point for the fast-path and post-upgrade server-channel
    // validation below: same IsDeleted + name checks with the same nested
    // try/catch (a throwing getter fails closed, never live).
    private static bool IsLiveServerChannel(GameObject? c)
    {
        if (c is null) return false;
        bool isDel = false;
        string name = "";
        try { isDel = c.IsDeleted; } catch { isDel = true; }
        try { name = c.Name ?? ""; } catch { name = ""; }
        bool nameOk;
        try { nameOk = name.ToLowerInvariant() == "server"; } catch { nameOk = false; }
        return !isDel && nameOk;
    }

    public static GameObject? GetServerChannel()
    {
        lock (_resetGate)
        {
            if (IsLiveServerChannel(_serverChannel)) return _serverChannel;
            _serverChannel = null;
            _serverChannel = ObjectRegistry.FindFirst(o =>
                o.IsChannel && !o.IsDeleted && (o.Name is not null && o.Name.ToLowerInvariant() == "server"));
            if (_serverChannel is null)
            {
                AtherizLogger.LogWarning("Server channel not found.");
            }
            return _serverChannel;
        }
    }

    internal static void ReplaceCachedServerChannel(GameObject old, Channel replacement)
    {
        lock (_resetGate)
            if (ReferenceEquals(_serverChannel, old)) _serverChannel = replacement;
    }

    public static CmdSet GetLoggedInCmdSet() => ReadSlot(ref _loggedInCmdSet, FreshLoggedInCmdSet);

    public static CmdSet GetUnloggedInCmdSet() => ReadSlot(ref _unloggedInCmdSet, FreshUnloggedInCmdSet);

    private static ConnectionManager CreateConnectionManager()
    {
        var cm = ConnectionManager.GlobalInstance ?? new ConnectionManager();
        ConnectionManager.GlobalInstance = cm;
        return cm;
    }
    public static ConnectionManager GetConnectionManager() => ReadSlot(ref _connectionManager, FreshConnectionManager);

    // Overload allowing caller-provided pool/settings (for Startup wiring)
    public static ConnectionManager GetConnectionManager(AtherizSettings settings, AsyncThreadPool pool) =>
        GetOrCreatePinned(ref _connectionManager, () =>
        {
            var cm = ConnectionManager.GlobalInstance ?? new ConnectionManager(pool, settings);
            ConnectionManager.GlobalInstance = cm;
            return cm;
        }, FreshConnectionManager);

    // Call with _resetGate held. Clears more than the three Python
    // names: world handlers must release so the next boot reloads instead of
    // resurrecting stale in-memory world, and command sets are rebuilt lazily
    // (reusing them across a world reload keeps references to discarded world).
    private static void ClearHoldersLocked()
    {
        ClearWorldServicesLocked();
        _asyncThreadPool = FreshPool();
        _asyncTicker = FreshTicker();
        _serverChannel = null;
        _loggedInCmdSet = FreshLoggedInCmdSet();
        _unloggedInCmdSet = FreshUnloggedInCmdSet();
        _connectionManager = FreshConnectionManager();
    }

    internal static void ClearForShutdown()
    {
        lock (_resetGate)
        {
            ClearHoldersLocked();
        }
    }

    // For tests / reset — clears all holders
    public static void Reset()
    {
        lock (_resetGate)
        {
            ClearHoldersLocked();
        }
        // Also reset underlying registries that are not singletons but global
        try { CommandRegistry.Reset(); } catch (Exception) { }
        try { ConnectionManager.GlobalInstance = null; } catch (Exception) { }
    }

    private static T? TryRead<T>(ref Lazy<T> slot) where T : class
    {
        try
        {
            var snap = Volatile.Read(ref slot);
            return snap.IsValueCreated ? snap.Value : null;
        }
        catch { return null; }
    }

    public static AsyncTicker? TryGetTicker() => TryRead(ref _asyncTicker);
    public static AsyncThreadPool? TryGetPool() => TryRead(ref _asyncThreadPool);
    public static GameTime? TryGetGameTime() => _gameTime;
    public static MapHandler? TryGetMapHandler() => _mapHandler;
    public static NodeHandler? TryGetNodeHandler() => _nodeHandler;
    public static ConnectionManager? TryGetConnectionManager() => TryRead(ref _connectionManager);

    // Swap core for the Set overrides below. The replacement is forced to
    // created before publishing: TryGet paths treat a Set value as live
    // (IsValueCreated), exactly like the old non-null field check.
    // Call with _resetGate held.
    private static void SwapCreated<T>(ref Lazy<T> slot, T value)
    {
        var fresh = new Lazy<T>(() => value, LazyThreadSafetyMode.ExecutionAndPublication);
        var _ = fresh.Value;
        Volatile.Write(ref slot, fresh);
    }

    // Typed singleton overrides. Same-gate swap, no behavior change.
    public static void SetAsyncTicker(AsyncTicker ticker)
    {
        ArgumentNullException.ThrowIfNull(ticker);
        lock (_resetGate)
        {
            SwapCreated(ref _asyncTicker, ticker);
        }
    }
    public static void SetAsyncThreadPool(AsyncThreadPool pool)
    {
        ArgumentNullException.ThrowIfNull(pool);
        lock (_resetGate)
        {
            SwapCreated(ref _asyncThreadPool, pool);
        }
    }
    public static void SetNodeHandler(NodeHandler nh)
    {
        ArgumentNullException.ThrowIfNull(nh);
        lock (_resetGate)
        {
            NodeHandler.SetCurrent(nh);
            _nodeHandler = nh;
        }
    }

    public static void SetMapHandler(MapHandler mh)
    {
        ArgumentNullException.ThrowIfNull(mh);
        lock (_resetGate) _mapHandler = mh;
    }

    internal static void SetGameTime(GameTime clock)
    {
        lock (_resetGate) _gameTime = clock;
    }

    internal static void ClearWorldServices()
    {
        lock (_resetGate) ClearWorldServicesLocked();
    }

    private static void ClearWorldServicesLocked()
    {
        _nodeHandler = null;
        NodeHandler.SetCurrent(null);
        _mapHandler = null;
        _gameTime = null;
    }
}

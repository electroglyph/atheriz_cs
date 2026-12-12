using Atheriz.Core;

namespace Atheriz.Core.Globals;

// ---------------------------------------------------------------------------
// MapInfo — mirrors atheriz/globals/map.py:MapInfo
// ---------------------------------------------------------------------------

/// <summary>
/// Keeps public fields, locks, IsDirty/MapChanged semantics, BFS stubs.
/// JSON persistence replaces dill.
/// </summary>
public class MapInfo
{
    public string Name { get; set; } = "unknown";
    // every MapChanged=true bumps the dirty generation, so Render
    // can clear only dirtiness it already rendered (an UpdateGrid landing
    // between PreRender and the clear must survive for the next render).
    private long _mapGen;
    public bool MapChanged
    {
        get;
        set { if (value) System.Threading.Interlocked.Increment(ref _mapGen); field = value; }
    } = true;
    private long _saveGeneration;
    public bool IsModified
    {
        get;
        set
        {
            if (value) Interlocked.Increment(ref _saveGeneration);
            field = value;
        }
    } = true;

    internal MapInfoPersistDto? CaptureSave(bool force, out long generation)
    {
        using (ReadScope())
        {
            generation = _saveGeneration;
            // An open editor batch stays dirty until its last scope closes.
            if (_batchUpdate > 0 || (!force && !IsModified)) return null;
            return MapInfoPersistDto.CopyLocked(this);
        }
    }

    internal void AcknowledgeSave(long generation)
    {
        using (WriteScope())
        {
            if (_saveGeneration == generation) IsModified = false;
        }
    }
    // Snapshot copies: the getters return copies under the read lock, so a
    // reader enumerating the copy never races a concurrent mutator. The lock
    // is NoRecursion, so lock-held internals below touch _preGrid/_postGrid/
    // _legendEntries/_objects/_listeners directly, and external callers that
    // used to mutate the live dict under their own mi scope use the locked
    // cell mutators (SetPreCell/RemovePreCell/SetPostCell/...) instead.
    private Dictionary<(int X, int Y), string> _preGrid = new();
    public Dictionary<(int X, int Y), string> PreGrid
    {
        get { using (ReadScope()) return new Dictionary<(int X, int Y), string>(_preGrid); }
    }
    private Dictionary<(int X, int Y), string> _postGrid = new();
    public Dictionary<(int X, int Y), string> PostGrid
    {
        get { using (ReadScope()) return new Dictionary<(int X, int Y), string>(_postGrid); }
    }
    private List<LegendEntry> _legendEntries = new();
    public List<LegendEntry> LegendEntries
    {
        get { using (ReadScope()) return new List<LegendEntry>(_legendEntries); }
    }
    private Dictionary<int, GameObject> _objects = new();
    public Dictionary<int, GameObject> Objects
    {
        get { using (ReadScope()) return new Dictionary<int, GameObject>(_objects); }
    }
    private Dictionary<int, GameObject> _listeners = new();
    public Dictionary<int, GameObject> Listeners
    {
        get { using (ReadScope()) return new Dictionary<int, GameObject>(_listeners); }
    }
    // Lock uses NoRecursion (no re-entrant path; snapshots used)
    private readonly ReaderWriterLockSlim _lock = new(LockRecursionPolicy.NoRecursion);
    public ReaderWriterLockSlim SyncRoot => _lock;
    // Compat: keep public Lock for Ported tests (now delegates to private _lock); new code should use SyncRoot/ReadScope/WriteScope
    public ReaderWriterLockSlim Lock => _lock;
    public IDisposable ReadScope() { _lock.EnterReadLock(); return new LockScope(_lock, false); }
    public IDisposable WriteScope() { _lock.EnterWriteLock(); return new LockScope(_lock, true); }
    private int _batchUpdate = 0;
    private bool _legendSuppressed = false;

    // Settings reference for caps and placeholders
    public AtherizSettings Settings { get; set; } = new();

    public MapInfo() { }
    public MapInfo(string name, Dictionary<(int, int), string>? preGrid = null,
        Dictionary<(int, int), string>? postGrid = null, List<LegendEntry>? legendEntries = null,
        AtherizSettings? settings = null)
    {
        Name = name;
        Settings = settings ?? AtherizSettings.Global;
        if (preGrid is not null) foreach (var kv in preGrid) _preGrid[kv.Key] = kv.Value;
        if (postGrid is not null) foreach (var kv in postGrid) _postGrid[kv.Key] = kv.Value;
        if (legendEntries is not null) _legendEntries.AddRange(legendEntries);
    }

    private bool IsOverLegendCap()
    {
        return (_objects.Count + _legendEntries.Count) > Settings.MaxObjectsPerLegend;
    }

    public bool Equals(MapInfo? other)
    {
        if (other is null) return false;
        if (Name != other.Name) return false;
        // Snapshot each side under its own read lock (taking both info locks
        // here would order them arbitrarily).
        var myPre = PreGrid; var otherPre = other.PreGrid;
        if (myPre.Count != otherPre.Count) return false;
        var myPost = PostGrid; var otherPost = other.PostGrid;
        if (myPost.Count != otherPost.Count) return false;
        if (!myPre.OrderBy(kv => kv.Key).SequenceEqual(otherPre.OrderBy(kv => kv.Key))) return false;
        if (!myPost.OrderBy(kv => kv.Key).SequenceEqual(otherPost.OrderBy(kv => kv.Key))) return false;
        var myLegend = LegendEntries; var otherLegend = other.LegendEntries;
        if (myLegend.Count != otherLegend.Count) return false;
        return myLegend.SequenceEqual(otherLegend);
    }

    // --- grid helpers ---

    /// <summary>Number of pre-render cells, read without copying the grid.</summary>
    public int PreGridCount
    {
        get { _lock.EnterReadLock(); try { return _preGrid.Count; } finally { _lock.ExitReadLock(); } }
    }

    /// <summary>Reads one pre-render cell under the map lock.</summary>
    public bool TryGetPreCell((int X, int Y) coord, out string value)
    {
        _lock.EnterReadLock();
        try
        {
            if (_preGrid.TryGetValue(coord, out var found))
            {
                value = found;
                return true;
            }
        }
        finally { _lock.ExitReadLock(); }
        value = "";
        return false;
    }

    /// <summary>Checks for a post-render cell without copying the grid.</summary>
    public bool HasPostCell((int X, int Y) coord)
    {
        _lock.EnterReadLock();
        try { return _postGrid.ContainsKey(coord); }
        finally { _lock.ExitReadLock(); }
    }

    internal (string? North, string? South, string? East, string? West) GetNeighborValues((int X, int Y) coord)
    {
        _lock.EnterReadLock();
        try
        {
            _preGrid.TryGetValue((coord.X, coord.Y + 1), out var north);
            _preGrid.TryGetValue((coord.X, coord.Y - 1), out var south);
            _preGrid.TryGetValue((coord.X + 1, coord.Y), out var east);
            _preGrid.TryGetValue((coord.X - 1, coord.Y), out var west);
            return (north, south, east, west);
        }
        finally { _lock.ExitReadLock(); }
    }

    /// <summary>Finds a legend entry by label and coordinate without copying the legend.</summary>
    public LegendEntry? FindLegendEntry(string label, (int X, int Y) coord)
    {
        _lock.EnterReadLock();
        try
        {
            foreach (var entry in _legendEntries)
                if (entry.Coord is var cell && cell.HasValue && cell.Value == coord
                    && string.Equals(entry.Desc, label, StringComparison.Ordinal))
                    return entry;
            return null;
        }
        finally { _lock.ExitReadLock(); }
    }

    public void PlaceWalls((int X, int Y) coord, string ch)
    {
        using (WriteScope())
        {
            int cx = coord.X, cy = coord.Y;
            for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dy == 0) continue;
                    var key = (cx + dx, cy + dy);
                    if (_preGrid.TryGetValue(key, out var existing) && existing == Settings.RoomPlaceholder)
                        continue;
                    _preGrid[key] = ch;
                }
            MapChanged = true;
            IsModified = true;
        }
    }

    public static (string Rendered, int MinX, int MaxY) RenderGrid(Dictionary<(int X, int Y), string> grid)
        => new Terrain(grid, AtherizSettings.Global).Render(null);

    private sealed class Terrain
    {
        private const int MaxCells = 1_000_000;
        private readonly Dictionary<(int X, int Y), string> _cells;
        private readonly int _minX;
        private readonly int _maxX;
        private readonly int _minY;
        private readonly int _maxY;
        private readonly int _width;
        private readonly int _height;

        public Terrain(Dictionary<(int X, int Y), string> cells, AtherizSettings settings)
        {
            _cells = cells;
            if (cells.Count == 0) return;
            _minX = _minY = int.MaxValue;
            _maxX = _maxY = int.MinValue;
            foreach (var (x, y) in cells.Keys)
            {
                _minX = Math.Min(_minX, x);
                _maxX = Math.Max(_maxX, x);
                _minY = Math.Min(_minY, y);
                _maxY = Math.Max(_maxY, y);
            }
            long width = (long)_maxX - _minX + 1;
            long height = (long)_maxY - _minY + 1;
            _width = (int)Math.Min(width, Math.Clamp(settings.MapSizeMaxWidth, 1, MaxCells));
            _height = (int)Math.Min(height, Math.Clamp(settings.MapSizeMaxHeight, 1, MaxCells / _width));
        }

        private string? _fullText;

        public Dictionary<(int X, int Y), string> CopyCells() => new(_cells);

        public (string Rendered, int MinX, int MaxY) Render(GameObject? viewer)
        {
            if (_cells.Count == 0) return ("", 0, 0);
            bool full = (long)_maxX - _minX + 1 == _width && (long)_maxY - _minY + 1 == _height;
            if (full && Volatile.Read(ref _fullText) is { } cached) return (cached, _minX, _maxY);
            int left = _minX;
            int top = _maxY;
            if (viewer is not null && TryGetLocationCoord(viewer, out var center))
            {
                left = (int)Math.Clamp((long)center.x - _width / 2, _minX, (long)_maxX - _width + 1);
                top = (int)Math.Clamp((long)center.y + _height / 2, (long)_minY + _height - 1, _maxY);
            }
            var text = new System.Text.StringBuilder(_width * _height + _height - 1);
            for (int row = 0; row < _height; row++)
            {
                if (row != 0) text.Append('\n');
                for (int column = 0; column < _width; column++)
                    text.Append(_cells.GetValueOrDefault((left + column, top - row), " "));
            }
            string rendered = text.ToString();
            if (full) Volatile.Write(ref _fullText, rendered);
            return (rendered, left, top);
        }
    }

    // The List<string> overload was removed; callers pass HashSet<string> directly
    // to avoid a per-call copy. This narrows the public surface: external game
    // code calling the removed overload will fail to compile. No in-repo callers
    // remain, but out-of-repo callers cannot be verified from this tree.
    public static (bool N, bool S, bool E, bool W) GetDirs(Dictionary<(int X, int Y), string> grid, (int X, int Y) coord, HashSet<string> chars)
    {
        bool n = false, s = false, e = false, w = false;
        int cx = coord.X, cy = coord.Y;
        if (grid.TryGetValue((cx, cy + 1), out var v) && chars.Contains(GameUtils.StripAnsi(v))) n = true;
        if (grid.TryGetValue((cx, cy - 1), out v) && chars.Contains(GameUtils.StripAnsi(v))) s = true;
        if (grid.TryGetValue((cx + 1, cy), out v) && chars.Contains(GameUtils.StripAnsi(v))) e = true;
        if (grid.TryGetValue((cx - 1, cy), out v) && chars.Contains(GameUtils.StripAnsi(v))) w = true;
        return (n, s, e, w);
    }

    public static string ResolveChar(bool n, bool s, bool e, bool w, string style)
    {
        if (n && s && e && w) return style == "double" ? "╬" : "┼";
        if (style == "single")
        {
            if (n && s && e) return "├";
            if (n && s && w) return "┤";
            if (n && e && w) return "┴";
            if (s && e && w) return "┬";
            if (n && e) return "└";
            if (n && w) return "┘";
            if (s && e) return "┌";
            if (s && w) return "┐";
            if (n && s) return "│";
            if (e && w) return "─";
            if (n || s) return "│";
            return "─";
        }
        if (style == "double")
        {
            if (n && s && e) return "╠";
            if (n && s && w) return "╣";
            if (n && e && w) return "╩";
            if (s && e && w) return "╦";
            if (n && e) return "╚";
            if (n && w) return "╝";
            if (s && e) return "╔";
            if (s && w) return "╗";
            if (n && s) return "║";
            if (e && w) return "═";
            if (n || s) return "║";
            return "═";
        }
        if (style == "rounded")
        {
            if (n && s && e) return "├";
            if (n && s && w) return "┤";
            if (n && e && w) return "┴";
            if (s && e && w) return "┬";
            if (n && e) return "╰";
            if (n && w) return "╯";
            if (s && e) return "╭";
            if (s && w) return "╮";
            if (n && s) return "│";
            if (e && w) return "─";
            if (n || s) return "│";
            return "─";
        }
        return "─";
    }

    private Terrain? _terrain;
    private readonly record struct TerrainStyle(string Single, string Double, string Rounded,
        string Path, string Road, string Room, int Width, int Height);

    private TerrainStyle _terrainSettings;

    private TerrainStyle TerrainSettings =>
        new(Settings.SingleWallPlaceholder, Settings.DoubleWallPlaceholder, Settings.RoundedWallPlaceholder,
         Settings.PathPlaceholder, Settings.RoadPlaceholder, Settings.RoomPlaceholder,
         Settings.MapSizeMaxWidth, Settings.MapSizeMaxHeight);

    public void PreRender()
    {
        using (WriteScope()) ResolveTerrain();
    }

    private void ResolveTerrain()
    {
        _terrain = null;
        Dictionary<string, string> placeholderStyles = new()
        {
            [Settings.SingleWallPlaceholder] = "single",
            [Settings.DoubleWallPlaceholder] = "double",
            [Settings.RoundedWallPlaceholder] = "rounded",
            [Settings.PathPlaceholder] = "rounded",
            [Settings.RoadPlaceholder] = "double",
        };
        var allSymbols = new HashSet<string>(Settings.AllSymbols);
        // No working copy of the grid: the resolve pass reads PreGrid
        // (stable under the held write lock, identical to the old copy)
        // and the publish pass writes PostGrid, so in-progress glyphs
        // never pollute neighbor reads. The style table stays per-call:
        // placeholders and symbols are per-Settings-instance.
        Dictionary<(int, int), string> toPlace = [];
        foreach (var kv in _preGrid)
        {
            // StripAnsi first: colored walls carry the same placeholder
            // core with an ANSI wrapper, and they must resolve to box
            // glyphs that keep their color (bare placeholders take the
            // byte-identical path via RewrapWall).
            var core = GameUtils.StripAnsi(kv.Value);
            if (placeholderStyles.TryGetValue(core, out var style))
            {
                var (n, s, e, w) = GetDirs(_preGrid, kv.Key, allSymbols);
                toPlace[kv.Key] = RewrapWall(kv.Value, core, ResolveChar(n, s, e, w, style));
            }
            else if (kv.Value == Settings.RoomPlaceholder)
            {
                toPlace[kv.Key] = " ";
            }
        }
        _postGrid.Clear();
        _postGrid.EnsureCapacity(_preGrid.Count);
        foreach (var kv in _preGrid) _postGrid[kv.Key] = toPlace.TryGetValue(kv.Key, out var resolved) ? resolved : kv.Value;
    }

    // Re-apply a colored placeholder's ANSI wrapper to its resolved box
    // glyph. Bare placeholders resolve unchanged (byte-identical path).
    private static string RewrapWall(string raw, string core, string resolved)
    {
        if (raw == core) return resolved;
        if (core.Length == 0) return resolved;
        int idx = raw.IndexOf(core, StringComparison.Ordinal);
        if (idx < 0) return resolved;
        return string.Concat(raw.AsSpan(0, idx), resolved, raw.AsSpan(idx + core.Length));
    }

    public void UpdateGrid((int X, int Y) coord, string newSymbol)
    {
        bool shouldRender;
        using (WriteScope())
        {
            _preGrid[coord] = newSymbol;
            MapChanged = true;
            IsModified = true;
            shouldRender = _batchUpdate == 0;
        }
        if (shouldRender) Render(true);
    }

    public IDisposable BatchUpdate()
    {
        using (WriteScope())
        {
            _batchUpdate++;
            if (_preGrid.Count == 0 && _postGrid.Count > 0)
            {
                foreach (var kv in _postGrid) _preGrid[kv.Key] = kv.Value;
            }
        }
        return new BatchScope(this);
    }

    private sealed class BatchScope : IDisposable
    {
        private readonly MapInfo _mi;
        private bool _disposed;
        public BatchScope(MapInfo mi) => _mi = mi;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            bool shouldRender;
            using (_mi.WriteScope())
            {
                _mi._batchUpdate--;
                shouldRender = _mi._batchUpdate == 0 && _mi.MapChanged;
            }
            if (shouldRender) _mi.Render(true);
        }
    }

    // --- map dispatch helpers (faithful to Python getattr duck-typing) ---
    private static bool TryGetLocationCoord(GameObject obj, out (int x, int y) coord)
    {
        coord = default;
        try
        {
            var loc = obj.Location;
            if (loc is null) return false;
            if (loc is Persistence.Dto.LocationRef.NullLocation) return false;
            if (loc is Persistence.Dto.LocationRef.CoordLocation cl)
            {
                coord = (cl.Coord.X, cl.Coord.Y);
                return true;
            }
            if (loc is Persistence.Dto.LocationRef.ObjectLocation ol)
            {
                var target = Globals.ObjectRegistry.GetSingle(ol.ObjectId);
                if (target is not null)
                {
                    if (target is Node n) { coord = (n.Coord.X, n.Coord.Y); return true; }
                    var tloc = target.Location;
                    if (tloc is Persistence.Dto.LocationRef.CoordLocation tcl) { coord = (tcl.Coord.X, tcl.Coord.Y); return true; }
                }
                return false;
            }
        }
        catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed BatchScope.TryGetLocationCoord: {logEx.Message}", "BatchScope"); }
        return false;
    }

    // Single suppression point for game-override calls: a throwing override
    // degrades to the fallback instead of breaking the render for everyone
    // else. (The old per-call wrappers duplicated this try/catch six times.)
    internal static T Suppress<T>(Func<T> call, T fallback, string what)
    {
        try { return call(); }
        catch (Exception ex) { AtherizLogger.LogDebug($"Suppressed MapHandler.{what}: {ex.Message}", "MapHandler"); return fallback; }
    }

    internal static void Suppress(Action call, string what)
    {
        try { call(); }
        catch (Exception ex) { AtherizLogger.LogDebug($"Suppressed MapHandler.{what}: {ex.Message}", "MapHandler"); }
    }

    private static (List<(int oid, (string sym, string desc, (int x, int y) coord) entry)> objEntries, List<(string, string, (int, int))> staticEntries)
        BuildEntries(List<GameObject> objectsSnapshot, List<LegendEntry> staticSnapshot)
    {
        List<(int oid, (string sym, string desc, (int x, int y) coord) entry)> objEntries = [];
        foreach (var o in objectsSnapshot)
        {
            if (TryGetLocationCoord(o, out var c))
            {
                string sym = Suppress(() => o.Symbol ?? "", "", "Symbol");
                string desc = Suppress(() => o.Name ?? "", "", "Name");
                objEntries.Add((o.Id, (sym, desc, c)));
            }
        }
        var staticEntries = new List<(string, string, (int, int))>(staticSnapshot.Count);
        foreach (var e in staticSnapshot)
        {
            if (e.Coord is not null)
                staticEntries.Add((e.Symbol ?? "", e.Desc ?? "", e.Coord.Value));
        }
        return (objEntries, staticEntries);
    }

    private static List<(string, string, (int, int))> EntriesForViewer(
        List<(int oid, (string sym, string desc, (int x, int y) coord) entry)> objects,
        List<(string, string, (int, int))> areaEntries, GameObject viewer,
        ref List<(string, string, (int, int))>? shared)
    {
        shared ??= [.. objects.Select(o => o.entry), .. areaEntries];
        int index = objects.FindIndex(o => o.oid == viewer.Id);
        string symbol;
        (int x, int y) coord;
        if (index >= 0)
        {
            var entry = objects[index].entry;
            symbol = entry.sym;
            coord = entry.coord;
        }
        else if (TryGetLocationCoord(viewer, out coord))
            symbol = viewer.Symbol;
        else
            return shared;

        var entries = new List<(string, string, (int, int))>(shared);
        if (index >= 0) entries.RemoveAt(index);
        entries.Insert(0, (symbol, "you", coord));
        return entries;
    }

    public virtual void RenderLegend()
    {
        List<GameObject> listenersSnapshot;
        bool isOver;
        List<GameObject> objectsSnapshot;
        List<LegendEntry> staticSnapshot;
        using (WriteScope())
        {
            isOver = IsOverLegendCap();
            bool wasSuppressed = _legendSuppressed;
            _legendSuppressed = isOver;
            if (_listeners.Count == 0 || (isOver && wasSuppressed)) return;

            listenersSnapshot = _listeners.Values.ToList();
            objectsSnapshot = isOver ? [] : _objects.Values.ToList();
            staticSnapshot = isOver ? [] : _legendEntries.ToList();
        }

        var (objEntries, staticEntries) = BuildEntries(objectsSnapshot, staticSnapshot);
        List<(string, string, (int, int))>? sharedEntries = null;
        foreach (var l in listenersSnapshot)
        {
            var entries = EntriesForViewer(objEntries, staticEntries, l, ref sharedEntries);
            Suppress(() => { l.AtLegendUpdate(entries, !isOver, Name); }, "AtLegendUpdate");
        }
    }

    public virtual void Render(bool force = false) => RenderCore(force);

    internal void RenderMovement(GameObject mover)
    {
        // Custom map implementations own their rendering policy.
        if (GetType() != typeof(MapInfo)) Render(true);
        else RenderCore(false, mover);
    }

    private HashSet<GameObject>? _waitingViewers;

    private void QueueObserver(GameObject viewer, double interval)
    {
        using (WriteScope())
        {
            if (_waitingViewers is not null)
            {
                _waitingViewers.Add(viewer);
                return;
            }
            _waitingViewers = new(ReferenceEqualityComparer.Instance) { viewer };
        }
        _ = FlushObserversAsync(interval);
    }

    private async Task FlushObserversAsync(double interval)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(1, interval * 1000))).ConfigureAwait(false);
            HashSet<GameObject>? viewers;
            using (WriteScope())
            {
                viewers = _waitingViewers;
                _waitingViewers = null;
            }
            if (viewers is { Count: > 0 }) RenderCore(true, deferred: viewers);
        }
        catch (Exception ex) { AtherizLogger.LogWarning($"Could not refresh map {Name}: {ex.Message}"); }
    }

    private void RenderCore(bool force, GameObject? mover = null, HashSet<GameObject>? deferred = null)
    {
        List<GameObject> listeners;
        Terrain terrain;
        List<GameObject> objectsSnapshot;
        List<LegendEntry> staticSnapshot;
        bool showLegend;
        using (WriteScope())
        {
            if (_batchUpdate > 0)
            {
                // The final batch render must also deliver any pending movement.
                MapChanged = true;
                return;
            }
            var settings = TerrainSettings;
            if (MapChanged || _terrainSettings != settings)
            {
                long generation = _mapGen;
                if (_preGrid.Count > 0) ResolveTerrain();
                _terrain = null;
                _terrainSettings = settings;
                if (_mapGen == generation) MapChanged = false;
            }
            if (_listeners.Count == 0) return;
            showLegend = !IsOverLegendCap();
            listeners = deferred is null ? [.. _listeners.Values] : _listeners.Values.Where(deferred.Contains).ToList();
            if (listeners.Count == 0) return;
            objectsSnapshot = [.. _objects.Values];
            staticSnapshot = [.. _legendEntries];
            terrain = _terrain ??= new Terrain(new(_postGrid), Settings);
        }

        var (objEntries, staticEntries) = BuildEntries(objectsSnapshot, staticSnapshot);
        List<(string, string, (int, int))>? sharedEntries = null;

        // The handler's own settings, not the ambient global: an
        // explicit-settings boot must throttle with its own limit.
        double fpsLimit = Suppress(() => { int limit = Settings.MapFpsLimit; return limit > 0 ? 1.0 / limit : 0; }, 0.0, "MapFpsLimit");
        double now = global::Atheriz.Core.Utils.GameClock.MonotonicSeconds();

        foreach (var listener in listeners)
        {
            if (!listener.MapEnabled) continue;
            if (!force && !ReferenceEquals(listener, mover) && fpsLimit > 0
                && listener.LastMapTime is double last && last != 0 && now - last <= fpsLimit)
            {
                if (mover is not null) QueueObserver(listener, fpsLimit);
                continue;
            }
            if (deferred is null && Volatile.Read(ref _waitingViewers) is not null)
            {
                using (WriteScope()) _waitingViewers?.Remove(listener);
            }
            var entries = EntriesForViewer(objEntries, staticEntries, listener, ref sharedEntries);
            bool custom = listener.GetType() != typeof(GameObject);
            if ((mover is not null || deferred is not null) && (custom || listener.HasHook(HookName.AtLegendUpdate)))
                Suppress(() => listener.AtLegendUpdate([.. entries], showLegend, Name), "AtLegendUpdate");

            var view = terrain;
            if (custom || listener.HasHook(HookName.AtPreMapRender))
            {
                var copy = terrain.CopyCells();
                var overlay = Suppress(() => listener.AtPreMapRender(copy), copy, "AtPreMapRender");
                view = new Terrain(overlay, Settings);
            }
            var (mapStr, minX, maxY) = view.Render(listener);
            Suppress(() => listener.AtMapUpdate(mapStr, entries, minX, maxY, showLegend, Name), "AtMapUpdate");
        }
    }

    public virtual void AddLegendEntry(LegendEntry entry)
    {
        using (WriteScope()) { _legendEntries.Add(entry); MapChanged = true; IsModified = true; }
        RenderLegend();
    }

    public virtual void RemoveLegendEntry(LegendEntry entry)
    {
        using (WriteScope()) { _legendEntries.Remove(entry); MapChanged = true; IsModified = true; }
        RenderLegend();
    }

    internal void SetPresence(int id, GameObject obj, bool listener, bool mapable)
    {
        using (WriteScope())
        {
            if (listener) _listeners[id] = obj;
            else _listeners.Remove(id);
            if (mapable) _objects[id] = obj;
            else _objects.Remove(id);
        }
    }

    public virtual void AddListener(GameObject listener, bool notify = false)
    {
        using (WriteScope()) { _listeners[listener.Id] = listener; }
        if (notify) Render(true);
    }

    public virtual void RemoveListener(GameObject listener)
    {
        using (WriteScope()) { _listeners.Remove(listener.Id); }
    }

    public virtual void AddMapable(GameObject mapable, bool notify = true)
    {
        using (WriteScope()) { _objects[mapable.Id] = mapable; }
        if (notify) RenderLegend();
    }

    public virtual void RemoveMapable(GameObject mapable)
    {
        using (WriteScope()) { _objects.Remove(mapable.Id); }
        RenderLegend();
    }

    public virtual void AddMapableList(IEnumerable<GameObject> mapables, bool notify = true)
    {
        using (WriteScope()) { foreach (var m in mapables) _objects[m.Id] = m; }
        if (notify) RenderLegend();
    }

    // Locked cell mutators for external writers that used to mutate the live
    // grid dictionaries. Each mutation records its own persistence state.
    public void SetPreCell((int X, int Y) coord, string symbol)
    {
        using (WriteScope())
        {
            _preGrid[coord] = symbol;
            MapChanged = true;
            IsModified = true;
        }
    }
    // Room-creation stamp: check and set under one scope so a concurrent
    // draw cannot slip between them (a lost race would overwrite drawn
    // art with a placeholder). Render scheduling matches UpdateGrid.
    public bool SetPreCellIfAbsent((int X, int Y) coord, string symbol)
    {
        bool stamped;
        bool shouldRender;
        using (WriteScope())
        {
            stamped = !_preGrid.ContainsKey(coord);
            if (stamped) { _preGrid[coord] = symbol; MapChanged = true; IsModified = true; }
            shouldRender = stamped && _batchUpdate == 0;
        }
        if (shouldRender) Render(true);
        return stamped;
    }
    public void RemovePreCell((int X, int Y) coord)
    {
        using (WriteScope())
        {
            if (!_preGrid.Remove(coord)) return;
            // Only an imported post-only grid should seed the next batch.
            if (_preGrid.Count == 0) _postGrid.Clear();
            MapChanged = true;
            IsModified = true;
        }
    }
    public void SetPostCell((int X, int Y) coord, string symbol)
    {
        using (WriteScope())
        {
            _terrain = null;
            _postGrid[coord] = symbol;
            IsModified = true;
        }
    }
    // Door glyph repaint: post cell always, pre cell only when the pre grid
    // is populated, plus map-dirty. One scope — the old manual mi.Lock block
    // read PreGrid.Count inside it, which a snapshot getter cannot do on a
    // NoRecursion lock.
    public void PaintSymbol((int X, int Y) coord, string glyph)
    {
        using (WriteScope())
        {
            _terrain = null;
            _postGrid[coord] = glyph;
            IsModified = true;
            if (_preGrid.Count > 0) { _preGrid[coord] = glyph; MapChanged = true; }
        }
    }
    // Legend bulk replace for the network legend-update path: swaps the whole
    // list and marks map-dirty under one scope (no render — the caller renders).
    public void ReplaceLegendEntries(List<LegendEntry> newEntries)
    {
        ArgumentNullException.ThrowIfNull(newEntries);
        using (WriteScope())
        {
            _legendEntries.Clear();
            _legendEntries.AddRange(newEntries);
            MapChanged = true;
            IsModified = true;
        }
    }
    // Hot-reload rewire core: swap stale listener/mapable instances for the
    // replacement (same id) under one scope.
    public void ReplaceEntry(int id, GameObject replacement)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        using (WriteScope())
        {
            if (_listeners.TryGetValue(id, out var l) && !ReferenceEquals(l, replacement))
                _listeners[id] = replacement;
            if (_objects.TryGetValue(id, out var o) && !ReferenceEquals(o, replacement))
                _objects[id] = replacement;
        }
    }
    // Same-map move core: listener + mapable land under one scope.
    public void AddListenerAndMapable(GameObject obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        using (WriteScope()) { _listeners[obj.Id] = obj; _objects[obj.Id] = obj; }
    }

    // DTO for JSON persistence
    public sealed record MapInfoPersistDto
    {
        public string Name { get; set; } = "unknown";
        public Dictionary<string, string> PreGrid { get; set; } = new();
        public Dictionary<string, string> PostGrid { get; set; } = new();
        public List<LegendEntryDto> LegendEntries { get; set; } = new();

        public static MapInfoPersistDto FromDomain(MapInfo mi)
        {
            using (mi.ReadScope()) return CopyLocked(mi);
        }

        internal static MapInfoPersistDto CopyLocked(MapInfo mi) => new()
        {
            Name = mi.Name,
            PreGrid = mi._preGrid.ToDictionary(kv => $"{kv.Key.X},{kv.Key.Y}", kv => kv.Value),
            PostGrid = mi._postGrid.ToDictionary(kv => $"{kv.Key.X},{kv.Key.Y}", kv => kv.Value),
            LegendEntries = mi._legendEntries.Select(LegendEntryDto.FromDomain).ToList(),
        };

        public MapInfo ToDomain(AtherizSettings settings)
        {
            var mi = new MapInfo { Name = Name, Settings = settings, MapChanged = false, IsModified = false };
            foreach (var kv in PreGrid)
            {
                var parts = kv.Key.Split(',');
                if (parts is [var x0, var y0] && int.TryParse(x0, out var x) && int.TryParse(y0, out var y))
                    mi._preGrid[(x, y)] = kv.Value;
                // malformed persisted grid keys warn, not vanish silently.
                else AtherizLogger.LogWarning($"[Load] skipping malformed pre-grid key '{kv.Key}' in area '{Name}'.");
            }
            foreach (var kv in PostGrid)
            {
                var parts = kv.Key.Split(',');
                if (parts is [var x0, var y0] && int.TryParse(x0, out var x) && int.TryParse(y0, out var y))
                    mi._postGrid[(x, y)] = kv.Value;
                else AtherizLogger.LogWarning($"[Load] skipping malformed post-grid key '{kv.Key}' in area '{Name}'.");
            }
            foreach (var le in LegendEntries)
            {
                // Malformed persisted entries warn, not vanish silently —
                // and must not abort the whole area load (same convention
                // as the malformed grid keys above).
                try { mi._legendEntries.Add(le.ToDomain()); }
                catch (Exception ex) { AtherizLogger.LogWarning($"[Load] skipping malformed legend entry in area '{Name}': {ex.Message}"); }
            }
            mi.MapChanged = false;
            mi.IsModified = false;
            return mi;
        }
    }

    public sealed record LegendEntryDto
    {
        public string? Symbol { get; set; }
        public string? Desc { get; set; }
        public List<int>? Coord { get; set; }
        public bool Show { get; set; } = true;
        public double Fg { get; set; } = 170.0;
        public double? Bg { get; set; }
        public List<int>? FgRgb { get; set; }
        public List<int>? BgRgb { get; set; }

        public static LegendEntryDto FromDomain(LegendEntry e)
        {
            return new LegendEntryDto
            {
                Symbol = e.Symbol,
                Desc = e.Desc,
                Coord = e.Coord is null ? null : [e.Coord.Value.X, e.Coord.Value.Y],
                Show = e.Show,
                Fg = e.Fg,
                Bg = e.Bg,
                FgRgb = e.FgRgb is null ? null : new(e.FgRgb),
                BgRgb = e.BgRgb is null ? null : new(e.BgRgb),
            };
        }

        public LegendEntry ToDomain()
        {
            // A legend coord is exactly [x, y] (matches TupleCoordConverter
            // and the network validator): extras must not silently truncate
            // and singletons must not invent y=0 — both throw instead.
            // Null stays legal (coord-less entry).
            (int, int)? c = null;
            if (Coord is not null)
            {
                if (Coord.Count != 2)
                    throw new JsonException($"Coord array must have exactly 2 elements ([x, y]); got {Coord.Count}.");
                c = (Coord[0], Coord[1]);
            }
            var e = new LegendEntry(Symbol, Desc, c);
            e.Show = Show;
            e.Fg = Fg;
            e.Bg = Bg;
            e.FgRgb = FgRgb is null ? null : new(FgRgb);
            e.BgRgb = BgRgb is null ? null : new(BgRgb);
            return e;
        }
    }
}

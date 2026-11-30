using Atheriz.Core.Concurrency;
using Atheriz.Core.Persistence;
using Atheriz.Core.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace Atheriz.Core.Globals;

/// <summary>
/// Keeps public fields, locks, IsDirty/Save/Load semantics, tick logic, SunUp,
/// alarms with ? wildcard. Persistence via EF Core JSON in gametime id 0 (GameTimeRow).
/// Replaces dill blobs with JSON.
/// </summary>
public class GameTime
{
    // Private _lock with SupportsRecursion for re-entrant paths (Ticks setter inside Lock)
    private readonly ReaderWriterLockSlim _lock = new(LockRecursionPolicy.SupportsRecursion);
    public ReaderWriterLockSlim SyncRoot => _lock;
    // Compat: keep public Lock for Ported tests (now delegates to private _lock); new code should use SyncRoot/ReadScope/WriteScope
    public ReaderWriterLockSlim Lock => _lock;
    public IDisposable ReadScope() { _lock.EnterReadLock(); return new LockScope(_lock, false); }
    public IDisposable WriteScope() { _lock.EnterWriteLock(); return new LockScope(_lock, true); }
    private long _ticks;
    private readonly Dictionary<(string Hour, string Minute), List<AlarmEntry>> _alarms = new();
    public bool Started { get; private set; }

    // Single spelling of the log category for every LogDebug site in this file.
    private const string LogScope = "GameTime";

    private readonly AtherizSettings _settings;
    private readonly AsyncTicker? _tickerOverride;
    private readonly AsyncThreadPool? _poolOverride;

    // injected settings/ticker/pool for testability; mirrors Python global getters
    public GameTime() : this(null, null, null, true) { }
    public GameTime(AtherizSettings? settings, bool autoLoad = true) : this(settings, null, null, autoLoad) { }
    public GameTime(AtherizSettings? settings, AsyncTicker? ticker, AsyncThreadPool? pool, bool autoLoad = true)
    {
        _settings = settings ?? AtherizSettings.Global;
        _tickerOverride = ticker;
        _poolOverride = pool;
        if (autoLoad) Load();
    }

    public long Ticks
    {
        get { using (ReadScope()) return _ticks; }
        set { using (WriteScope()) _ticks = value; }
    }

    // ----- persistence -----

    // Single choke point for the three load-reset paths below (missing row,
    // corrupt row, null payload): same lock, same zeroing, one definition.
    private void ResetLocked()
    {
        using (WriteScope()) { _ticks = 0; _alarms.Clear(); }
    }

    public virtual void Save()
    {
        using var db = AtherizDbContextFactory.Create();
        Save(db);
    }
    public virtual void Save(AtherizDbContext db)
    {
        Dictionary<(string, string), List<AlarmEntry>> alarmsSnap;
        long ticksSnap;
        using (ReadScope())
        {
            ticksSnap = _ticks;
            alarmsSnap = _alarms.ToDictionary(kv => kv.Key, kv => kv.Value.ToList());
        }

        var dto = new GameTimePersistDto { Ticks = ticksSnap };
        foreach (var kv in alarmsSnap)
        {
            var key = $"{kv.Key.Item1}|{kv.Key.Item2}";
            dto.Alarms[key] = kv.Value.Select(e => new AlarmDto
            {
                CallerId = e.CallerId,
                Repeat = e.Repeat,
                Data = e.Data is null ? null : e.Data.ToDictionary(kv => kv.Key, kv => kv.Value.Clone())
            }).ToList();
        }
        var json = JsonSerializer.Serialize(dto, JsonOptions.Default);

        DbTransactionHelper.WithGateAndTransaction(db, ctx =>
        {
            DbTransactionHelper.UpsertJson(ctx.GameTime, () => ctx.GameTime.Find(0), () => new GameTimeRow { Id = 0 }, json);
        });
    }

    public void Load()
    {
        using var db = AtherizDbContextFactory.Create();
        Load(db);
    }
    public void Load(AtherizDbContext db) => Load(db, _settings.SavePath);

    internal void Load(AtherizDbContext db, string savePath)
    {
        try
        {
            db.Database.EnsureCreated();
            var row = db.GameTime.AsNoTracking().FirstOrDefault(r => r.Id == 0);
            if (row is null)
            {
                if (TryLoadLegacyFile(db, savePath)) return;
                ResetLocked();
                return;
            }
            GameTimePersistDto? dto;
            try { dto = JsonSerializer.Deserialize<GameTimePersistDto>(row.Data, JsonOptions.Default); }
            catch (Exception ex)
            {
                // Per-row report: corrupt ticks zero out loudly, not silently.
                try { AtherizLogger.LogWarning($"[Load] skipping corrupt gametime row {row.Id}: {ex.GetType().Name}"); } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameTime.Load: {logEx.Message}", LogScope); }
                ResetLocked();
                return;
            }
            if (dto is null)
            {
                ResetLocked();
                return;
            }
            using (WriteScope())
            {
                _ticks = dto.Ticks;
                _alarms.Clear();
                foreach (var kv in dto.Alarms)
                {
                    var parts = kv.Key.Split('|');
                    if (parts.Length != 2) continue;
                    var key = (parts[0], parts[1]);
                    List<AlarmEntry> list = [];
                    foreach (var a in kv.Value)
                    {
                        // validate data is dict or null — already typed
                        list.Add(new AlarmEntry { CallerId = a.CallerId, Repeat = a.Repeat, Data = a.Data });
                    }
                    if (list.Count > 0) _alarms[key] = list;
                }
            }
        }
        catch (Exception ex)
        {
            // Preserve live ticks/alarms: only the pinned missing-row and
            // corrupt-row paths above reset to zero. An unexpected failure
            // here must be loud, not a silent live-state wipe.
            try { AtherizLogger.LogError($"[Load] unexpected gametime load failure; preserving live state: {ex}"); } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameTime.Load: {logEx.Message}", LogScope); }
        }
    }

    private bool TryLoadLegacyFile(AtherizDbContext db, string savePath)
    {
        try
        {
            var path = Path.Combine(savePath, "time");
            if (!File.Exists(path)) return false;
            var json = File.ReadAllText(path);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            long ticks = 0;
            if (root.TryGetProperty("ticks", out var tp) && tp.ValueKind == JsonValueKind.Number) ticks = tp.GetInt64();
            Dictionary<(string, string), List<AlarmEntry>> alarms = [];
            if (root.TryGetProperty("alarms", out var ap) && ap.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in ap.EnumerateObject())
                {
                    // key is Python tuple repr e.g. "('1', '2')" — attempt to parse via simple handling
                    string keyStr = prop.Name;
                    // try to parse as ("hour","minute") with quotes
                    string hour = "?", minute = "?";
                    try
                    {
                        // fallback: if key contains comma, strip parens and quotes
                        var cleaned = keyStr.Trim('(', ')', ' ');
                        var parts = cleaned.Split(',');
                        if (parts.Length == 2)
                        {
                            hour = parts[0].Trim().Trim('\'', '"', ' ');
                            minute = parts[1].Trim().Trim('\'', '"', ' ');
                        }
                        else continue;
                    }
                    catch { continue; }
                    if (prop.Value.ValueKind != JsonValueKind.Array) continue;
                    List<AlarmEntry> list = [];
                    foreach (var elem in prop.Value.EnumerateArray())
                    {
                        if (elem.ValueKind != JsonValueKind.Array) continue;
                        var arr = elem.EnumerateArray().ToArray();
                        if (arr.Length < 3) continue;
                        int id = arr[0].GetInt32();
                        bool repeat = arr[1].ValueKind == JsonValueKind.True;
                        Dictionary<string, JsonElement>? data = null;
                        if (arr[2].ValueKind == JsonValueKind.Object)
                        {
                            data = [];
                            foreach (var dprop in arr[2].EnumerateObject()) data[dprop.Name] = dprop.Value.Clone();
                        }
                        else if (arr[2].ValueKind != JsonValueKind.Null) continue; // skip non-dict
                        list.Add(new AlarmEntry { CallerId = id, Repeat = repeat, Data = data });
                    }
                    if (list.Count > 0) alarms[(hour, minute)] = list;
                }
            }
            using (WriteScope()) { _ticks = ticks; _alarms.Clear(); foreach (var kv in alarms) _alarms[kv.Key] = kv.Value; }
            // Migrate into the caller's context (not a fresh file-path
            // context), so Load(db) callers observe the result in THEIR db.
            try
            {
                Save(db);
            }
            catch { return false; }
            try { File.Delete(path); } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameTime.TryLoadLegacyFile: {logEx.Message}", LogScope); }
            return true;
        }
        catch { return false; }
    }

    // ----- alarm ops -----

    public sealed class AlarmEntry
    {
        public int CallerId { get; set; }
        public bool Repeat { get; set; }
        public Dictionary<string, JsonElement>? Data { get; set; }
    }

    private sealed record AlarmDto
    {
        public int CallerId { get; set; }
        public bool Repeat { get; set; }
        public Dictionary<string, JsonElement>? Data { get; set; }
    }

    private sealed record GameTimePersistDto
    {
        public long Ticks { get; set; }
        public Dictionary<string, List<AlarmDto>> Alarms { get; set; } = new();
    }

    public void AddAlarm(string hour, string minute, GameObject caller, bool repeat = false, Dictionary<string, JsonElement>? data = null)
    {
        if (caller is null) return;
        AddAlarm(hour, minute, caller.Id, repeat, data);
    }

    // Overload for validation test: data as object must throw if not dict/null
    public void AddAlarm(string hour, string minute, GameObject caller, bool repeat, object? data)
    {
        if (caller is null) return;
        if (data is not null && data is not Dictionary<string, JsonElement> && data is not Dictionary<string, object>)
            throw new ArgumentException($"alarm data must be a dict or None, got {data.GetType().Name}");
        Dictionary<string, JsonElement>? dict = null;
        if (data is Dictionary<string, JsonElement> d) dict = d;
        // a populated object dict must persist, not be silently
        // dropped (time.py stores the dict as-is; JSON replaces dill here).
        else if (data is Dictionary<string, object> o)
        {
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(o));
            dict = doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
        }
        AddAlarm(hour, minute, caller.Id, repeat, dict);
    }

    public void AddAlarm(string hour, string minute, int callerId, bool repeat = false, Dictionary<string, JsonElement>? data = null)
    {
        ArgumentNullException.ThrowIfNull(hour);
        ArgumentNullException.ThrowIfNull(minute);
        // Clone elements on the way in: JsonElement borrows its source
        // JsonDocument, so storing the caller's dictionary would dangle once
        // the caller disposes its document. Clone throws here for
        // already-dead input — fail fast at the boundary, not at save time.
        Dictionary<string, JsonElement>? owned = null;
        if (data is not null)
        {
            try { owned = data.ToDictionary(kv => kv.Key, kv => kv.Value.Clone()); }
            catch (ObjectDisposedException ex)
            { throw new ArgumentException("alarm data borrows a disposed JsonDocument", nameof(data), ex); }
        }
        // validate data is dict or null — typed already
        using (WriteScope())
        {
            var key = (hour, minute);
            if (!_alarms.TryGetValue(key, out var list))
            {
                list = [];
                _alarms[key] = list;
            }
            list.Add(new AlarmEntry { CallerId = callerId, Repeat = repeat, Data = owned });
        }
    }

    public void AddAlarm(int hour, int minute, GameObject caller, bool repeat = false, Dictionary<string, JsonElement>? data = null)
        => AddAlarm(hour.ToString(), minute.ToString(), caller, repeat, data);

    public void RemoveAlarmsByCaller(int callerId)
    {
        using (WriteScope())
        {
            // Drop emptied (hour, minute) keys: Load skips empty buckets, so
            // leaving them in memory skews save vs load and grows the map
            // with arbitrary-string keys that re-save as [].
            List<(string, string)>? emptied = null;
            foreach (var kv in _alarms)
            {
                var list = kv.Value;
                for (int i = list.Count - 1; i >= 0; i--)
                    if (list[i].CallerId == callerId) list.RemoveAt(i);
                if (list.Count == 0) (emptied ??= []).Add(kv.Key);
            }
            if (emptied is not null)
                foreach (var key in emptied) _alarms.Remove(key);
        }
    }

    public void RemoveAlarmsByCaller(GameObject caller) => RemoveAlarmsByCaller(caller.Id);

    public void RemoveAlarm(string hour, string minute, int callerId)
    {
        using (WriteScope())
        {
            if (_alarms.TryGetValue((hour, minute), out var list))
            {
                int idx = list.FindIndex(e => e.CallerId == callerId);
                if (idx >= 0) list.RemoveAt(idx);
                if (list.Count == 0) _alarms.Remove((hour, minute));
            }
        }
    }

    public void RemoveAlarm(string hour, string minute, GameObject caller)
    {
        if (caller is null) return;
        RemoveAlarm(hour, minute, caller.Id);
    }

    // Identity-based removal for the tick loop: a re-armed alarm with the same
    // caller id added between collect and remove must survive (the old
    // remove-by-id could delete the new entry — a check-then-act race).
    private void RemoveAlarmEntry(string hour, string minute, AlarmEntry entry)
    {
        using (WriteScope())
        {
            if (_alarms.TryGetValue((hour, minute), out var list))
            {
                int idx = list.IndexOf(entry);
                if (idx >= 0) list.RemoveAt(idx);
                if (list.Count == 0) _alarms.Remove((hour, minute));
            }
        }
    }

    public IReadOnlyDictionary<(string Hour, string Minute), List<AlarmEntry>> SnapshotAlarms()
    {
        // clone each entry (and its payload) per snapshot — callers
        // mutating a snapshot must not corrupt live alarm state.
        using (ReadScope()) return _alarms.ToDictionary(
            kv => kv.Key,
            kv => kv.Value.Select(e => new AlarmEntry
            {
                CallerId = e.CallerId,
                Repeat = e.Repeat,
                Data = e.Data?.ToDictionary(p => p.Key, p => p.Value.Clone()),
            }).ToList());
    }

    // ----- ticker -----

    // Guards check-then-act on Started and remembers the ticker the coro was
    // registered on: concurrent Start() used to double-register OnTick (2x
    // ticks), and Stop() resolving a different ticker orphaned the coro.
    // The interval is cached (validated/clamped) at Start and reused at Stop:
    // both calls used to read live settings, so a mid-run config change
    // orphaned the coro on the old interval's slot while removing a
    // never-registered one on the new interval.
    private readonly Lock _startLock = new();
    private AsyncTicker? _runningTicker;
    private double _runningInterval;
    // Owned fallbacks: created once and reused (never per-start/per-tick),
    // stopped when this instance stops. Singletons/overrides are never owned.
    // B-THR-4 (see also B-NET-7): lock-guarded init so concurrent first starts
    // cannot build two pools/tickers and orphan one (whose threads would leak).
    private readonly Lock _ownedLock = new();
    private AsyncTicker? _ownedTicker;
    private AsyncThreadPool? _ownedPool;
    private AsyncThreadPool OwnedPool() { lock (_ownedLock) return OwnedPoolLocked(); }
    // Runs with _ownedLock already held (OwnedPool takes it via the wrapper).
    // Split out so OwnedTicker does not nest a second take of the
    // non-reentrant lock while building the ticker from its pool.
    private AsyncThreadPool OwnedPoolLocked() => _poolOverride ?? (_ownedPool ??= new());
    private AsyncTicker OwnedTicker() { lock (_ownedLock) return _ownedTicker ??= new(OwnedPoolLocked()); }

    public void Start() => StartCore(_tickerOverride ?? GlobalServices.TryGetTicker() ?? OwnedTicker());
    public void Start(AsyncTicker ticker) => StartCore(ticker);

    private void StartCore(AsyncTicker ticker)
    {
        lock (_startLock)
        {
            if (Started) return;
            double iv = _settings.TimeUpdateSeconds;
            if (double.IsNaN(iv) || double.IsInfinity(iv) || iv <= 0) iv = 1;
            ticker.AddCoro(OnTick, iv);
            _runningTicker = ticker;
            _runningInterval = iv;
            Started = true;
        }
    }

    public void Stop()
    {
        AsyncTicker? ticker;
        double iv;
        lock (_startLock)
        {
            ticker = _tickerOverride ?? _runningTicker ?? GlobalServices.TryGetTicker();
            iv = _runningInterval > 0 ? _runningInterval : _settings.TimeUpdateSeconds;
            _runningTicker = null;
            _runningInterval = 0;
            Started = false;
        }
        ticker?.RemoveCoro(OnTick, iv);
        StopOwnedFallbacks();
        // see Stop(ticker) above — settings path, not ambient.
        try { Save(AtherizDbContextFactory.CreateForSettings(_settings)); } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameTimePersistDto.Stop: {logEx.Message}", LogScope); }
    }
    public void Stop(AsyncTicker ticker)
    {
        // Same lock discipline as Start/Stop: only clear state when stopping
        // the ticker this instance runs on, so concurrent Start(t)/Stop(other)
        // cannot orphan the coro.
        bool ours;
        double iv;
        lock (_startLock)
        {
            ours = _runningTicker is null || ReferenceEquals(_runningTicker, ticker);
            iv = _runningInterval > 0 ? _runningInterval : _settings.TimeUpdateSeconds;
            if (ours) { _runningTicker = null; _runningInterval = 0; Started = false; }
        }
        if (ours) ticker.RemoveCoro(OnTick, iv);
        // owned fallbacks die only with our own run. A foreign
        // Stop (or a concurrent Start/OnTick) must not destroy the live pool
        // out from under this instance.
        if (ours) StopOwnedFallbacks();
        // persist to this instance's settings path, not the ambient
        // Global (DoShutdown may run under explicit settings).
        try { Save(AtherizDbContextFactory.CreateForSettings(_settings)); } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameTimePersistDto.Stop: {logEx.Message}", LogScope); }
    }

    private void StopOwnedFallbacks()
    {
        var t = Interlocked.Exchange(ref _ownedTicker, null);
        if (t is not null) try { t.Stop(); } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameTimePersistDto.StopOwnedFallbacks: {logEx.Message}", LogScope); }
        var p = Interlocked.Exchange(ref _ownedPool, null);
        if (p is not null) try { p.Stop(wait: false); } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameTimePersistDto.StopOwnedFallbacks: {logEx.Message}", LogScope); }
    }

    public bool SunUp()
    {
        return SunUp(GetTime().Hour);
    }

    public bool SunUp(int hour) => hour >= _settings.SunriseHour && hour < _settings.SunsetHour;

    public void OnTick()
    {
        var before = GetTime();
        bool beforeSun = SunUp(before.Hour);
        string beforePhase = before.MoonPhase;

        using (WriteScope()) { _ticks++; }

        var after = GetTime();
        List<((string Hour, string Minute) Key, AlarmEntry Entry)> callers = [];
        using (WriteScope())
        {
            void Collect(string h, string m)
            {
                if (_alarms.TryGetValue((h, m), out var list))
                {
                    foreach (var a in list.ToList()) callers.Add(((h, m), a));
                    // Claim non-repeat entries in the same hold that
                    // collected them: two overlapping OnTicks must not both
                    // dispatch the same one-shot alarm.
                    for (int i = list.Count - 1; i >= 0; i--)
                        if (!list[i].Repeat) list.RemoveAt(i);
                    if (list.Count == 0) _alarms.Remove((h, m));
                }
            }
            // `after` is a fixed snapshot, so both values are loop-invariant.
            var hourStr = after.Hour.ToString();
            var minuteStr = after.Minute.ToString();
            Collect(hourStr, minuteStr);
            Collect("?", minuteStr);
            Collect(hourStr, "?");
            Collect("?", "?");
        }

        if (callers.Count > 0)
        {
            // Reuse the owned pool instead of creating (and leaking) one per tick.
            var pool = _poolOverride ?? GlobalServices.TryGetPool() ?? OwnedPool();
            foreach (var (key, entry) in callers)
            {
                var target = ObjectRegistry.GetSingle(entry.CallerId);
                if (target is not null)
                {
                    // Clone per firing: handing out the LIVE stored dict
                    // lets firing N's mutation become firing N+1's payload
                    // (D2). Clone detaches from any caller document, as at
                    // ingress; a null payload stays null.
                    var capturedData = entry.Data?.ToDictionary(kv => kv.Key, kv => kv.Value.Clone());
                    var capturedAfter = after;
                    // every GameObject exposes AtAlarm, so no reflection is needed.
                    Action act = () => { try { target.AtAlarm(capturedAfter, capturedData); } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameTimePersistDto.OnTick: {logEx.Message}", LogScope); } };
                    if (!pool.AddTask(act, $"alarm:{entry.CallerId}"))
                    {
                        AtherizLogger.LogWarning($"Task queue full; alarm for {target} retrying.");
                        pool.Delay(0.05, act);
                    }
                }
                else
                {
                    // Missing-caller prune: a repeat alarm whose caller id has
                    // no live object can never fire again (ids are never
                    // recycled — see IdGenerator). Python only warns here, so
                    // a dead repeat alarm warns on EVERY tick forever while
                    // leaking its entry. Prune it and warn once instead.
                    AtherizLogger.LogWarning($"obj not found for alarm: {entry.CallerId}; pruning dead alarm.");
                    RemoveAlarmEntry(key.Hour, key.Minute, entry);
                }
            }
        }

        string afterPhase = after.MoonPhase;
        bool afterSun = SunUp(after.Hour);
        // One choke point for the lunar/solar fan-out below: same receiver
        // fallback, same filter predicate, same per-target suppression — only
        // the picker and the message differ per caller.
        void Broadcast(Func<GameObject, bool> recv, Action<GameObject> send)
        {
            foreach (var obj in ObjectRegistry.FilterBy(o => { try { return recv(o); } catch { return o.IsPc && o.IsConnected; } }))
            {
                try { send(obj); } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameTimePersistDto.OnTick: {logEx.Message}", LogScope); }
            }
        }
        if (beforePhase != afterPhase)
        {
            var recv = _settings.LunarReceiverLambda ?? (o => o.IsPc && o.IsConnected);
            string lunarMsg = $"A {afterPhase.ToLower()} moon rises.";
            Broadcast(recv, o => o.AtLunarEvent(lunarMsg));
        }
        if (beforeSun != afterSun)
        {
            string msg = afterSun ? _settings.SunriseMessage : _settings.SunsetMessage;
            var recv = _settings.SolarReceiverLambda ?? (o => o.IsPc && o.IsConnected);
            Broadcast(recv, o => o.AtSolarEvent(msg));
        }
    }

    // ----- time computations -----

    public sealed class GameTimeInfo
    {
        public int Year { get; set; }
        public int Month { get; set; }
        public int Day { get; set; }
        public int Hour { get; set; }
        public int Minute { get; set; }
        public int Second { get; set; }
        public string MoonPhase { get; set; } = "";
        public string Formatted { get; set; } = "";
        public string FormattedShort { get; set; } = "";
        public string Season { get; set; } = "";
        public int WeekOfSeason { get; set; }
        public long Ticks { get; set; }
    }

    public sealed class TimeSpanInfo
    {
        public int Years { get; set; }
        public int Months { get; set; }
        public int Weeks { get; set; }
        public int Days { get; set; }
        public int Hours { get; set; }
        public double Minutes { get; set; }
        public string Desc { get; set; } = "";
    }

    public GameTimeInfo GetTime()
    {
        long current;
        using (ReadScope()) { current = _ticks; }

        double tickMinutes = _settings.TickMinutes;
        if (double.IsNaN(tickMinutes) || double.IsInfinity(tickMinutes) || tickMinutes <= 0) tickMinutes = 1;
        double tickDurationSeconds = tickMinutes * _settings.SecondsPerMinute;
        double totalSeconds = current * tickDurationSeconds;
        // negative ticks (C# (long)(a/b) rounds toward zero).
        long totalDays = (long)Math.Floor(totalSeconds / _settings.SecondsPerDay);

        double remainingSecondsInDay = totalSeconds % _settings.SecondsPerDay;
        if (remainingSecondsInDay < 0) remainingSecondsInDay += _settings.SecondsPerDay;
        int calcHour = (int)(remainingSecondsInDay / _settings.SecondsPerHour);
        double remainingInHour = remainingSecondsInDay % _settings.SecondsPerHour;
        int calcMinute = (int)(remainingInHour / _settings.SecondsPerMinute);
        int calcSecond = (int)(remainingInHour % _settings.SecondsPerMinute);

        long yearOffset = totalDays >= 0 ? totalDays / _settings.DaysPerYear : -((-totalDays + _settings.DaysPerYear - 1) / _settings.DaysPerYear);
        long dayOfYear = totalDays - yearOffset * _settings.DaysPerYear;
        long calcMonth = dayOfYear / _settings.DaysPerMonth;
        long calcDay = dayOfYear % _settings.DaysPerMonth;
        int lunarCycleDays = _settings.LunarCycleDays <= 0 ? 1 : _settings.LunarCycleDays;
        long dayInLunar = totalDays % lunarCycleDays;
        if (dayInLunar < 0) dayInLunar += lunarCycleDays;
        string moonPhase = dayInLunar switch
        {
            0 => "new",
            >= 1 and <= 6 => "waxing crescent",
            7 => "first quarter",
            >= 8 and <= 14 => "waxing gibbous",
            15 => "full",
            >= 16 and <= 21 => "waning gibbous",
            22 => "third quarter",
            _ => "waning crescent",
        };

        int finalYear = _settings.StartYear + (int)yearOffset;
        int finalMonth = (int)calcMonth + 1;
        int finalDay = (int)calcDay + 1;

        string season;
        long dayInSeason = 0;
        // Season boundaries derive from MonthsPerYear: each season starts at
        // a twelfth-fraction of the year, so custom calendars get
        // proportional seasons. For the default 12-month calendar the
        // boundaries land exactly on months 3/6/9/12 as before.
        long daysPerYear = _settings.DaysPerYear;
        long springStart = daysPerYear * 2 / 12;
        long summerStart = daysPerYear * 5 / 12;
        long autumnStart = daysPerYear * 8 / 12;
        long winterStart = daysPerYear * 11 / 12;
        if (dayOfYear >= springStart && dayOfYear < summerStart)
        {
            season = "spring";
            dayInSeason = dayOfYear - springStart;
        }
        else if (dayOfYear >= summerStart && dayOfYear < autumnStart)
        {
            season = "summer";
            dayInSeason = dayOfYear - summerStart;
        }
        else if (dayOfYear >= autumnStart && dayOfYear < winterStart)
        {
            season = "autumn";
            dayInSeason = dayOfYear - autumnStart;
        }
        else
        {
            season = "winter";
            dayInSeason = dayOfYear >= winterStart
                ? dayOfYear - winterStart
                : (daysPerYear - winterStart) + dayOfYear;
        }

        int daysPerWeek = _settings.DaysPerWeek <= 0 ? 1 : _settings.DaysPerWeek;
        int weekOfSeason = (int)(dayInSeason / daysPerWeek) + 1;

        string OrdinalDay(int d)
        {
            string suffix = "th";
            // Teen check is on the last two digits (111th, not 111st).
            if (d % 100 < 11 || d % 100 > 13)
            {
                int last = d % 10;
                if (last == 1) suffix = "st";
                else if (last == 2) suffix = "nd";
                else if (last == 3) suffix = "rd";
            }
            return $"{d}{suffix}";
        }

        string formattedTime = $"{calcHour:00}:{calcMinute:00}:{calcSecond:00}";
        string monthName = Enum.IsDefined(typeof(Month), finalMonth) ? ((Month)finalMonth).ToString() : finalMonth.ToString();
        // Month enum mirrors settings.Month — use ToString for name
        string formattedDateTime = $"{formattedTime}, {OrdinalDay(finalDay)} of {monthName}, year {finalYear}\nWeek {weekOfSeason} of {season}\nMoon phase: {moonPhase}";
        string formattedShort = $"{formattedTime}, {OrdinalDay(finalDay)} of {monthName}, year {finalYear}";

        return new GameTimeInfo
        {
            Year = finalYear,
            Month = finalMonth,
            Day = finalDay,
            Hour = calcHour,
            Minute = calcMinute,
            Second = calcSecond,
            MoonPhase = moonPhase,
            Formatted = formattedDateTime,
            FormattedShort = formattedShort,
            Season = season,
            WeekOfSeason = weekOfSeason,
            Ticks = current,
        };
    }

    // Game-calendar month names (moved here from Privilege.cs — F016 — its only consumer is GetTime below).
    public enum Month { Ianuarius = 1, Februarius = 2, Martius = 3, Aprilis = 4, Maius = 5, Iunius = 6, Iulius = 7, Augustus = 8, September = 9, October = 10, November = 11, December = 12 }

    public TimeSpanInfo GetTimespan(long ticks)
    {
        if (ticks == 0)
            return new TimeSpanInfo { Years = 0, Months = 0, Weeks = 0, Days = 0, Hours = 0, Minutes = 0, Desc = "now" };

        string lastWord = "ago";
        if (ticks < 0) { lastWord = "in the future"; ticks = -ticks; }

        // EXACT, not double — a fractional TickMinutes like 0.1 makes
        // MinutesPerHour/TickMinutes non-representable in binary (60/0.1 =
        // 599.999...), silently shifting every (int) truncation by one.
        // decimal parsed from the shortest round-trip string is exact for
        // decimal fractions, mirroring Fraction(str(...)) — note G17 would
        // give the full binary expansion ("0.10000000000000001"); the
        // default G15 shortest form ("0.1") is Python str()'s equivalent.
        // Doubles re-enter only at the final minutes formatting, exactly
        // like float() in Python.
        // NaN and Infinity have no decimal representation: Parse would
        // throw FormatException before the clamp below ever runs. Screen
        // them as doubles first (GetTime's clamp at :590 already does).
        double tickRaw = _settings.TickMinutes;
        decimal tickMinutes = (double.IsNaN(tickRaw) || double.IsInfinity(tickRaw) || tickRaw <= 0) ? 1
            : decimal.Parse(tickRaw.ToString(System.Globalization.CultureInfo.InvariantCulture), System.Globalization.CultureInfo.InvariantCulture);
        if (tickMinutes <= 0) tickMinutes = 1;
        decimal tph = _settings.MinutesPerHour / tickMinutes;
        decimal tpd = tph * _settings.HoursPerDay;
        decimal tpw = tpd * _settings.DaysPerWeek;
        decimal tpmo = tpd * _settings.DaysPerMonth;
        decimal tpy = tpmo * _settings.MonthsPerYear;
        decimal dleftover = ticks;

        string formatted = "";
        int y = 0, m = 0, w = 0, d = 0, h = 0;

        // One choke point for the five unit blocks below: same decimal
        // division/modulo, same ", " join, same singular/plural suffix.
        void AppendUnit(decimal unit, ref int slot, string one, string many)
        {
            if (unit <= 0) return;
            if (dleftover >= unit)
            {
                if (formatted != "") formatted += ", ";
                slot = (int)(dleftover / unit);
                formatted += slot > 1 ? $"{slot} {many}" : one;
                dleftover %= slot * unit;
            }
        }
        AppendUnit(tpy, ref y, "1 year", "years");
        AppendUnit(tpmo, ref m, "1 month", "months");
        AppendUnit(tpw, ref w, "1 week", "weeks");
        AppendUnit(tpd, ref d, "1 day", "days");
        AppendUnit(tph, ref h, "1 hour", "hours");
        if (dleftover > 0)
        {
            if (formatted != "") formatted += ", ";
            double leftoverMinutes = (double)(dleftover * tickMinutes);
            string minsText = $"{leftoverMinutes:0}";
            formatted += minsText == "1" ? "1 minute" : $"{minsText} minutes";
        }
        int comma = formatted.LastIndexOf(',');
        string desc;
        if (comma > 0) desc = $"{formatted.Substring(0, comma)} and{formatted.Substring(comma + 1)} {lastWord}";
        else desc = $"{formatted} {lastWord}";

        return new TimeSpanInfo
        {
            Years = y, Months = m, Weeks = w, Days = d, Hours = h,
            Minutes = (double)(dleftover * tickMinutes),
            Desc = desc
        };
    }

    public Dictionary<string, object> GetTimeDict()
    {
        var t = GetTime();
        return new Dictionary<string, object>
        {
            ["year"] = t.Year, ["month"] = t.Month, ["day"] = t.Day,
            ["hour"] = t.Hour, ["minute"] = t.Minute, ["second"] = t.Second,
            ["moon_phase"] = t.MoonPhase, ["formatted"] = t.Formatted,
            ["formatted_short"] = t.FormattedShort, ["season"] = t.Season,
            ["week_of_season"] = t.WeekOfSeason, ["ticks"] = t.Ticks,
        };
    }
}

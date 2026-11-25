using System.Collections.Frozen;
using Microsoft.Extensions.Logging;

namespace Atheriz.Core;

public static class AtherizLogger
{
    public const string DefaultCategory = "atheriz";
    private const string Formatter = "{Level}: {Category}: {Message}";
    private static readonly Lock _lock = new();
    // Dedicated file lock (F009): AppendToFile writes through the cached stream
    // (length-check + rotate + flushed append); without a lock
    // concurrent ticks interleave lines and can corrupt server.log. Kept separate from
    // _lock so file IO never blocks logger-factory access.
    private static readonly Lock _fileLock = new();
    private static ILoggerFactory? _factory;
    // True when the live factory is ours (sink provider owns echo + file):
    // a foreign factory from Configure() only records, so Write() still
    // echoes + appends after logging there.
    private static bool _ownsFactory;
    // Volatile: read lock-free on the logging hot path, written under
    // _lock in ApplySettings — a plain field allows indefinite stale
    // filtering on weak-memory hardware.
    private static volatile LogLevel _level = LogLevel.Information;
    // Built once (frozen, case-insensitive): ApplySettings runs on settings
    // change, but there is no reason to allocate the 5-entry map per call.
    // The lock takes in ApplySettings stay split (separate _lock, _fileLock,
    // and SetupLogger holds): coalescing them would self-deadlock on the
    // non-reentrant lock.
    private static readonly FrozenDictionary<string, LogLevel> LevelMap =
        new Dictionary<string, LogLevel>(StringComparer.OrdinalIgnoreCase)
        {
            ["debug"] = LogLevel.Debug,
            ["info"] = LogLevel.Information,
            ["warning"] = LogLevel.Warning,
            ["error"] = LogLevel.Error,
            ["critical"] = LogLevel.Critical,
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    private static LogLevel _appliedLevel = LogLevel.Information; // minimum level the live factory was built with
    // Volatile: published under _lock in ApplySettings and read lock-free by
    // level checks and SnapshotSettings, so the lock alone gives readers
    // no visibility edge; volatility covers the cross-lock publish. The file
    // target has its own _fileLock-guarded pair below.
    private static volatile string _savePath = "save";
    // Resolved absolute server.log target, installed by ApplySettings and read
    // by AppendToFile. Null means file logging is disabled for this generation
    // (relative save path outside a game folder, or an unresolvable path).
    // Guarded by _fileLock: ApplySettings publishes there after releasing
    // _lock, and every file-side reader holds _fileLock, so the pair stays
    // consistent without nesting the non-reentrant locks.
    private static string? _logFile;
    private static string? _logDir;
    // One flushed append stream per resolved target: opening and closing a
    // FileStream plus a FileInfo length probe for every record dominated the
    // logging hot path. Rotation is driven by the stream length, and a stale
    // handle (settings change, directory deletion, external removal) reopens
    // on the next record. Guarded by _fileLock.
    private static FileStream? _logStream;
    private static string? _activeLogFile;
    // the write-only latch is gone — every write attempts
    // the append (a transient failure never mutes later writes). Last failure
    // ticks are recorded lock-free for backoff/diagnostics; a healed directory
    // writes on the very next call (no cooldown skip).
    private static long _lastFileFailureTicks;
    public const long MaxFileBytes = 5 * 1024 * 1024;
    public const int MaxFiles = 5;

    static AtherizLogger()
    {
        ApplySettings();
        SetupLogger();
    }

    // Atomic pair snapshot: path and level publish together, so a
    // reader observes one generation exactly — never a mixed pair.
    internal static (string SavePath, LogLevel Level) SnapshotSettings()
    {
        lock (_lock) return (_savePath, _level);
    }

    // LEVEL CONTRACT: debug/info/warning/error/critical map case-insensitively; anything else
    // falls back to Information here, but AtherizSettingsValidator rejects unknown LogLevel
    // strings at config load — so an unknown level can only arrive via direct assignment.
    public static void ApplySettings(AtherizSettings? settings = null)
    {
        var s = settings ?? AtherizSettings.Global;
        // Publish path and level in ONE hold: the old split holds let a
        // concurrent ApplySettings interleave a mixed path/level generation.
        // The factory refresh stays outside (SetupLogger takes the
        // non-reentrant _lock itself — holding it across would self-deadlock).
        var path = s.SavePath ?? "save";
        var level = LevelMap.TryGetValue(s.LogLevel ?? "info", out var lv) ? lv : LogLevel.Information;
        lock (_lock)
        {
            _savePath = path;
            _level = level;
            // Factory-refresh: the console provider (and minimum level) freeze at first
            // construction, so a changed level rebuilds the factory instead of silently
            // sticking. Write() also re-checks _level per call, so in-flight writers stay correct.
            if (_factory is not null && _appliedLevel != _level)
            {
                try { _factory.Dispose(); } catch { }
                _factory = null;
            }
        }
        // Resolve the absolute file target outside both locks (GetFullPath and
        // IsInGameFolder touch the filesystem and cwd), then publish under the
        // file lock so AppendToFile observes one generation. A changed target
        // closes the cached stream; the next record reopens against the new
        // directory. Never nest _lock inside _fileLock or vice versa.
        var (resolvedFile, resolvedDir) = ResolveLogTarget(path);
        lock (_fileLock)
        {
            if (!string.Equals(_logFile, resolvedFile, StringComparison.Ordinal))
            {
                CloseStreamLocked();
                _logFile = resolvedFile;
                _logDir = resolvedDir;
            }
        }
        if (_factory is null) SetupLogger();
        lock (_lock) { _appliedLevel = _level; }
    }

    private static void SetupLogger()
    {
        lock (_lock) SetupLoggerLocked();
    }

    // Runs with _lock already held (GetLogger holds it; SetupLogger takes it
    // via the wrapper above). Split out so GetLogger's setup path does not
    // nest a second take of the non-reentrant lock.
    private static void SetupLoggerLocked()
    {
        if (_factory is not null) return;
        try
        {
            _factory = LoggerFactory.Create(b =>
            {
                b.SetMinimumLevel(_level);
                // Single-echo: Write() logs here exactly once. The sink owns
                // echo + file (which CaptureAtherizLog routes via
                // Console.Error), so no provider here would print twice and
                // zero providers would disable IsEnabled entirely.
                b.AddProvider(new AtherizSinkProvider());
            });
            _ownsFactory = true;
        }
        catch
        {
            _factory = null;
        }
    }

    public static void Configure(ILoggerFactory factory)
    {
        lock (_lock) { _factory = factory; _ownsFactory = false; }
    }

    public static ILogger GetLogger(string category)
    {
        lock (_lock)
        {
            if (_factory is not null) return _factory.CreateLogger(category);
            // fallback to default factory if not configured
            SetupLoggerLocked();
            if (_factory is not null) return _factory.CreateLogger(category);
            return new FallbackLogger(category);
        }
    }

    // The factory's sink: level-gated echo + file append in one place, so
    // Write() below is a single Log() call instead of log-then-echo.
    private sealed class AtherizSinkProvider : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new SinkLogger(categoryName);
        public void Dispose() { }
        private sealed class SinkLogger : ILogger
        {
            private readonly string _cat;
            public SinkLogger(string cat) => _cat = cat;
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None && logLevel >= _level;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (!IsEnabled(logLevel)) return;
                EchoAndAppend(logLevel, _cat, formatter(state, exception), exception);
            }
        }
    }

    private sealed class FallbackLogger : ILogger
    {
        private readonly string _cat;
        public FallbackLogger(string cat) => _cat = cat;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= _level;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var msg = formatter(state, exception);
            var line = FormatLine(logLevel, _cat, msg, exception);
            try { Console.Error.WriteLine(line); } catch { }
            try { AppendToFile(logLevel, _cat, msg, exception); } catch { }
        }
    }

    // Absolute server.log target for one raw save path. Rooted paths resolve
    // directly; relative paths only log inside a game folder (the engine
    // checkout itself is not a game, so setup/test logs with the default
    // relative path stay console-only). Anything unresolvable disables the
    // file target instead of throwing out of settings installation.
    private static (string? File, string? Dir) ResolveLogTarget(string savePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(savePath)) return (null, null);
            if (Path.IsPathRooted(savePath))
            {
                var dir = Path.GetFullPath(savePath);
                return (Path.Combine(dir, "server.log"), dir);
            }
            if (!Utils.GameUtils.IsInGameFolder()) return (null, null);
            var rooted = Path.GetFullPath(savePath);
            return (Path.Combine(rooted, "server.log"), rooted);
        }
        catch
        {
            return (null, null);
        }
    }

    private static FileStream OpenAppendLocked(string file)
        => new(file, FileMode.Append, FileAccess.Write, FileShare.Read, 4096, FileOptions.SequentialScan);

    // Runs with _fileLock already held. Disposing never throws out of logging.
    private static void CloseStreamLocked()
    {
        var stream = _logStream;
        _logStream = null;
        _activeLogFile = null;
        if (stream is not null)
        {
            try { stream.Dispose(); } catch { }
        }
    }

    private static void AppendToFile(LogLevel level, string category, string message, Exception? ex)
    {
        // F009: one flushed append stream per target, serialized here so
        // concurrent writers cannot interleave lines or rotate mid-append.
        lock (_fileLock)
        {
        try
        {
            var file = _logFile;
            var dir = _logDir;
            if (file is null || dir is null) return;
            // Single encode: this byte array feeds the rotation size check
            // and the write below (no separate GetByteCount pass).
            var payload = System.Text.Encoding.UTF8.GetBytes(
                FormatLine(level, category, message, ex, $"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} ") + Environment.NewLine);
            try
            {
                if (_logStream is null || !string.Equals(_activeLogFile, file, StringComparison.Ordinal))
                {
                    CloseStreamLocked();
                    try { Directory.CreateDirectory(dir); }
                    catch
                    {
                        Volatile.Write(ref _lastFileFailureTicks, DateTime.UtcNow.Ticks);
                        return;
                    }
                    try
                    {
                        _logStream = OpenAppendLocked(file);
                        _activeLogFile = file;
                    }
                    catch
                    {
                        CloseStreamLocked();
                        Volatile.Write(ref _lastFileFailureTicks, DateTime.UtcNow.Ticks);
                        return;
                    }
                }
                else if (!File.Exists(file))
                {
                    // The handle outlived its path: the directory was deleted
                    // (and possibly recreated) or the file was removed while
                    // the stream stayed open. Writes to the old handle would
                    // land in an unlinked inode, so reopen against the live
                    // path; a blocking file still fails loudly below.
                    CloseStreamLocked();
                    try { Directory.CreateDirectory(dir); }
                    catch
                    {
                        Volatile.Write(ref _lastFileFailureTicks, DateTime.UtcNow.Ticks);
                        return;
                    }
                    try
                    {
                        _logStream = OpenAppendLocked(file);
                        _activeLogFile = file;
                    }
                    catch
                    {
                        CloseStreamLocked();
                        Volatile.Write(ref _lastFileFailureTicks, DateTime.UtcNow.Ticks);
                        return;
                    }
                }
                // Size check before append, driven by the open stream length
                // instead of a per-record FileInfo probe.
                long length;
                try
                {
                    length = _logStream!.Length;
                }
                catch
                {
                    CloseStreamLocked();
                    try { Directory.CreateDirectory(dir); }
                    catch
                    {
                        Volatile.Write(ref _lastFileFailureTicks, DateTime.UtcNow.Ticks);
                        return;
                    }
                    try
                    {
                        _logStream = OpenAppendLocked(file);
                        _activeLogFile = file;
                        length = _logStream.Length;
                    }
                    catch
                    {
                        CloseStreamLocked();
                        Volatile.Write(ref _lastFileFailureTicks, DateTime.UtcNow.Ticks);
                        return;
                    }
                }
                if (length + payload.Length > MaxFileBytes)
                {
                    CloseStreamLocked();
                    RotateLocked(file);
                    try { Directory.CreateDirectory(dir); }
                    catch
                    {
                        Volatile.Write(ref _lastFileFailureTicks, DateTime.UtcNow.Ticks);
                        return;
                    }
                    try
                    {
                        _logStream = OpenAppendLocked(file);
                        _activeLogFile = file;
                    }
                    catch
                    {
                        CloseStreamLocked();
                        Volatile.Write(ref _lastFileFailureTicks, DateTime.UtcNow.Ticks);
                        return;
                    }
                }
                _logStream!.Write(payload, 0, payload.Length);
                _logStream.Flush();
                Volatile.Write(ref _lastFileFailureTicks, 0);
            }
            catch
            {
                // A failed write may mean a directory deleted at runtime:
                // drop the cached handle so the next call recreates the
                // directory and reopens (a healed directory writes on the
                // very next call, no cooldown skip).
                CloseStreamLocked();
                Volatile.Write(ref _lastFileFailureTicks, DateTime.UtcNow.Ticks);
            }
        }
        catch { }
        }
    }

    public static void Rotate(string file)
    {
        // F009: same file lock as AppendToFile — rotation never races
        // appends. A rotation of the live target drops the cached handle so
        // the next record opens the fresh file instead of the renamed one.
        lock (_fileLock)
        {
            if (_logStream is not null && string.Equals(_activeLogFile, file, StringComparison.Ordinal))
                CloseStreamLocked();
            RotateLocked(file);
        }
    }

    // Runs with _fileLock already held (Rotate takes it via the wrapper).
    private static void RotateLocked(string file)
    {
        try
        {
            // 5 files: server.log -> server.log.1 .. server.log.5 (like RotatingFileHandler 5M*5)
            var dir = Path.GetDirectoryName(file) ?? ".";
            var baseName = Path.GetFileName(file);
            // delete oldest .5
            var oldest = Path.Combine(dir, $"{baseName}.{MaxFiles}");
            try { if (File.Exists(oldest)) File.Delete(oldest); } catch { }
            for (int i = MaxFiles - 1; i >= 1; i--)
            {
                var src = Path.Combine(dir, $"{baseName}.{i}");
                var dst = Path.Combine(dir, $"{baseName}.{i + 1}");
                try { if (File.Exists(src)) File.Move(src, dst, overwrite: true); } catch { }
            }
            var first = Path.Combine(dir, $"{baseName}.1");
            try { if (File.Exists(file)) File.Move(file, first, overwrite: true); } catch { }
        }
        catch { }
    }

    private static string FormatLine(LogLevel level, string category, string message, Exception? ex, string? timestamp = null)
    {
        var line = $"{timestamp}{level.ToString().ToUpperInvariant()}: {category}: {message}";
        if (ex is not null) line += $"\n{ex}";
        return line;
    }

    private static void Write(LogLevel level, string category, string message, Exception? ex = null)
    {
        // filtered levels are dropped — operators silencing via
        // logger.py, where a below-level debug never reaches any handler.)
        if (level < _level) return;
        ILogger? logger = null;
        bool own;
        // Per-category logger: the sink stamps the creation category on
        // every line, so routing through one default-category logger would
        // mute the caller's category (e.g. Node context lines). The factory
        // caches logger instances per name, so this is a lookup, not a build.
        lock (_lock) { own = _ownsFactory; if (_factory is not null) logger = _factory.CreateLogger(category); }
        if (logger is not null)
        {
            try
            {
                logger.Log(level, 0, message, ex, (s, e) => e is not null ? $"{s}\n{e}" : s);
                // Our sink already echoed + appended; a foreign factory only
                // records, so echo + append for that path below.
                if (own) return;
            }
            catch { }
        }
        EchoAndAppend(level, category, message, ex);
    }

    // Shared echo-and-append tail for both Write branches above: format once,
    // echo to Console.Error, append to the file. Per-sink bytes are identical
    // in both branches (the logger branch additionally records via ILogger).
    private static void EchoAndAppend(LogLevel level, string category, string message, Exception? ex)
    {
        var line = FormatLine(level, category, message, ex);
        try { Console.Error.WriteLine(line); } catch { }
        try { AppendToFile(level, category, message, ex); } catch { }
    }

    public static void LogInformation(string message, string category = DefaultCategory) => Write(LogLevel.Information, category, message);
    public static void LogWarning(string message, string category = DefaultCategory) => Write(LogLevel.Warning, category, message);
    public static void LogError(string message, string category = DefaultCategory) => Write(LogLevel.Error, category, message);
    public static void LogError(string message, Exception ex, string category = DefaultCategory) => Write(LogLevel.Error, category, message, ex);
    public static void LogDebug(string message, string category = DefaultCategory) => Write(LogLevel.Debug, category, message);
    public static void LogCritical(string message, string category = DefaultCategory) => Write(LogLevel.Critical, category, message);

    // Tree-wide fallback idiom for save/shutdown paths: logging must never
    // throw out of these. One body (LogRobust); the two historical names stay
    // as one-line forwards — external game code calls them.
    public static void LogRobust(LogLevel level, string message)
    {
        try
        {
            switch (level)
            {
                case LogLevel.Error: LogError(message); break;
                case LogLevel.Warning: LogWarning(message); break;
                default: LogInformation(message); break;
            }
        }
        catch { try { Console.Error.WriteLine(message); } catch { } }
    }
    public static void LogErrorRobust(string message) => LogRobust(LogLevel.Error, message);
    public static void LogInformationRobust(string message) => LogRobust(LogLevel.Information, message);

    // Compat overloads mirroring ILogger
    public static void Info(string msg) => LogInformation(msg);
    public static void Warning(string msg) => LogWarning(msg);
    public static void Error(string msg) => LogError(msg);
}

using System.Globalization;
using System.Net.NetworkInformation;

namespace Atheriz.Server.Infrastructure;

/// <summary>
/// Uses atomic <c>FileStream(FileMode.CreateNew)</c> mirroring <c>open(pid_file, "x")</c> / <c>os.open O_EXCL</c>,
/// and <c>UnixFileMode 0o600</c> via <c>File.SetUnixFileMode</c> where platform supports.
/// </summary>
public sealed class PidFile : IDisposable
{
    public string PidPath { get; }
    private readonly PidClaim _ownClaim;
    private bool _acquired;
    private bool _disposed;

    // Tolerance when comparing a claim's recorded time with the process's
    // own start time: the writer may have used wall clock where the reader
    // reads the start time (or vice versa), so a small skew must not turn a
    // live server into a stale claim.
    private static readonly TimeSpan ClaimTimeTolerance = TimeSpan.FromSeconds(2);

    private PidFile(string pidPath, bool acquired, PidClaim ownClaim)
    {
        PidPath = pidPath;
        _acquired = acquired;
        _ownClaim = ownClaim;
    }

    /// <summary>
    /// Whether <paramref name="pid"/> is one of this engine's server processes.
    /// A bare <c>Contains("dotnet")</c> name match is NOT enough: it also matches the
    /// test host (which loads <c>Atheriz.Server.dll</c>). For dotnet-hosted processes we
    /// additionally require the command line to mention Atheriz, so `stop` can never
    /// terminate an unverified process on pid reuse.
    /// Game servers run as typed hosts (<c>&lt;Game&gt;.Host.dll</c>), so that shape
    /// is trusted too.
    /// Also guards zombie via HasExited (nearest C# equiv).
    /// </summary>
    public static bool IsServerProcess(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            try
            {
                if (proc.HasExited) return false; // mirrors psutil.STATUS_ZOMBIE
            }
            catch { }
            // Only this engine's processes are ever servers, so only its
            // shapes are trusted: single-file publishes (exact module
            // filename below) and processes whose command line names the
            // server assembly (dotnet host, renamed binaries). A bare
            // filename prefix (atherizfake, atheriz-backup) is NOT trusted:
            // a stale pid reused by an unrelated process would otherwise pass
            // the stop gates straight to SIGTERM/SIGKILL.
            // Main-module filename check (helps when process name truncated).
            try
            {
                var mod = proc.MainModule?.FileName ?? "";
                var fileName = Path.GetFileName(mod).ToLowerInvariant();
                // Strip a Windows extension before comparing: the publish
                // output is extensionless on Linux, `.exe` on Windows.
                var stem = fileName.EndsWith(".exe", StringComparison.Ordinal)
                    ? fileName[..^4]
                    : fileName;
                if (stem is "atheriz.server" or "atheriz")
                    return true;
                // Single-file host publishes (<Game>.Host[.exe]); the dot rules out myhost.
                if (stem.Length > ".host".Length && stem.EndsWith(".host", StringComparison.Ordinal))
                    return true;
                // Any other shape passes only with command-line evidence
                // naming the server assembly itself — the same strictness the
                // dotnet branch always applied. A bare "Atheriz" substring is
                // NOT enough: the test host loads Atheriz.Server.dll but its
                // command line names the test assembly, so `stop` can never
                // terminate a test run on pid reuse.
                return HasServerCmdline(pid, stem);
            }
        catch { }
        return false;
        }
        catch (ArgumentException)
        {
            // pid not found — mirrors psutil.pid_exists false
            return false;
        }
        catch (InvalidOperationException) { return false; }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// Checks the process command line for the server or typed game host assembly.
    /// On Windows and macOS only the .NET host needs a command-line lookup.
    /// </summary>
    private static bool HasServerCmdline(int pid, string executableName)
    {
        try
        {
            if (OperatingSystem.IsLinux())
                return NamesServerAssembly(File.ReadAllText($"/proc/{pid}/cmdline"));
            if (executableName != "dotnet") return false;
            var processId = pid.ToString(CultureInfo.InvariantCulture);
            if (OperatingSystem.IsMacOS())
                return RunTool("/bin/ps", ["-ww", "-p", processId, "-o", "command="]).Any(NamesServerAssembly);
            if (OperatingSystem.IsWindows())
                return RunWindowsPowerShell(
                    $"(Get-CimInstance -ClassName Win32_Process -Filter 'ProcessId = {processId}' -ErrorAction Stop).CommandLine")
                    .Any(NamesServerAssembly);
            return false;
        }
        catch { return false; }
    }

    private static bool NamesServerAssembly(string commandLine) =>
        commandLine.Contains("Atheriz.Server.dll", StringComparison.OrdinalIgnoreCase)
        || commandLine.Contains(".Host.dll", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Check if any TCP listener is on port — approximates <c>atheriz/atheriz.py:782-800 _process_listening_by_port</c> + <c>psutil.net_connections</c>.
    /// Uses <c>IPGlobalProperties.GetActiveTcpListeners</c> (process-agnostic) as fallback.
    /// If port is not listening at all, we consider it safe to overwrite stale PID.
    /// Public: single home for the port-listening check (StopHandler used to dup it).
    /// </summary>
    public static bool IsPortListening(int port)
    {
        try
        {
            var props = IPGlobalProperties.GetIPGlobalProperties();
            var listeners = props.GetActiveTcpListeners();
            foreach (var ep in listeners)
                if (ep.Port == port) return true;
        }
        catch { }
        return false;
    }

    /// <summary>
    /// shared /proc/net/tcp* LISTEN-inode parser for the single-pid
    /// verifier below. Returns the inodes of sockets in LISTEN state on
    /// <paramref name="port"/>. <paramref name="tablesRead"/> reports
    /// whether the tables were readable at all: false on non-Linux
    /// (no /proc/net/tcp) or on read errors, so callers can fail closed
    /// instead of degrading into a global check.
    /// </summary>
    private static HashSet<string> GetListeningInodes(int port, out bool tablesRead)
    {
        HashSet<string> targetInodes = [];
        tablesRead = false;
        foreach (var netFile in new[] {"/proc/net/tcp", "/proc/net/tcp6"})
        {
            if (!File.Exists(netFile)) continue;
            tablesRead = true;
            var lines = File.ReadAllLines(netFile);
            foreach (var line in lines.Skip(1))
            {
                var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 10) continue;
                var local = parts[1]; // 0100007F:0035
                var st = parts[3];
                if (st != "0A") continue; // LISTEN
                var portHex = local.Split(':').LastOrDefault();
                if (portHex is null) continue;
                if (int.TryParse(portHex, System.Globalization.NumberStyles.HexNumber, null, out var pnum) && pnum == port)
                {
                    var inode = parts[9];
                    targetInodes.Add(inode);
                }
            }
        }
        return targetInodes;
    }

    /// <summary>
    /// PIDs holding a LISTEN socket on <paramref name="port"/>. Discovery
    /// is per-OS (Linux /proc scan, macOS lsof, Windows TCP connection table) and every
    /// path fails closed: empty means "unidentified" — unreadable tables,
    /// missing helper, or nothing listening — never "nobody listening".
    /// Callers must not treat empty as permission to signal blindly.
    /// </summary>
    public static List<int> FindPidsListeningOnPort(int port)
    {
        try
        {
            if (OperatingSystem.IsLinux()) return FindPidsLinux(port);
            if (OperatingSystem.IsMacOS()) return FindPidsLsof(port);
            if (OperatingSystem.IsWindows()) return FindPidsWindows(port);
        }
        catch { }
        return [];
    }

    private static List<int> FindPidsLinux(int port)
    {
        SortedSet<int> found = [];
        try
        {
            var targetInodes = GetListeningInodes(port, out bool tablesRead);
            if (!tablesRead || targetInodes.Count == 0) return [];
            foreach (var procDir in Directory.GetDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(procDir), out var pid)) continue;
                var fdDir = Path.Combine(procDir, "fd");
                if (!Directory.Exists(fdDir)) continue;
                string[] fds;
                try { fds = Directory.GetFiles(fdDir); }
                catch { continue; }
                foreach (var fd in fds)
                {
                    string link;
                    try { link = File.ResolveLinkTarget(fd, true)?.ToString() ?? ""; }
                    catch { continue; }
                    foreach (var ino in targetInodes)
                    {
                        if (link.Contains($"socket:[{ino}]", StringComparison.Ordinal)) { found.Add(pid); break; }
                    }
                    if (found.Contains(pid)) break;
                }
            }
        }
        catch { }
        return [.. found];
    }

    private static List<int> FindPidsLsof(int port)
    {
        SortedSet<int> found = [];
        var portNumber = port.ToString(CultureInfo.InvariantCulture);
        foreach (var line in RunTool("/usr/sbin/lsof", [$"-iTCP:{portNumber}", "-sTCP:LISTEN", "-Pn", "-Fp"]))
        {
            if (line.StartsWith('p') && int.TryParse(line.AsSpan(1), CultureInfo.InvariantCulture, out var pid) && pid > 0)
                found.Add(pid);
        }
        return [.. found];
    }

    private static List<int> FindPidsWindows(int port)
    {
        SortedSet<int> found = [];
        var portNumber = port.ToString(CultureInfo.InvariantCulture);
        foreach (var line in RunWindowsPowerShell(
                     $"(Get-NetTCPConnection -State Listen -LocalPort {portNumber} -ErrorAction SilentlyContinue).OwningProcess"))
        {
            if (int.TryParse(line, CultureInfo.InvariantCulture, out var pid) && pid > 0)
                found.Add(pid);
        }
        return [.. found];
    }

    private static string[] RunWindowsPowerShell(string command) =>
        RunTool(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", command]);

    /// <summary>
    /// Run a helper tool with no shell, capturing stdout lines. Any failure
    /// (missing binary, timeout, bad exit) yields no lines so discovery
    /// degrades to unidentified.
    /// </summary>
    private static string[] RunTool(string executable, string[] arguments)
    {
        try
        {
            var startInfo = new ProcessStartInfo(executable, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var process = Process.Start(startInfo);
            if (process is null) return [];
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                Task.WhenAll(process.WaitForExitAsync(timeout.Token), output, errors).GetAwaiter().GetResult();
                return process.ExitCode == 0
                    ? output.GetAwaiter().GetResult().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    : [];
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return [];
            }
        }
        catch { return []; }
    }

    /// <summary>
    /// Verify that the PID owns a listening socket on this port.
    /// Missing process or socket data leaves the PID unverified.
    /// </summary>
    public static bool IsProcessListeningOnPort(int pid, int port)
    {
        if (!OperatingSystem.IsLinux())
            return FindPidsListeningOnPort(port).Contains(pid);

        // On Linux the requested PID's descriptors are enough.
        try
        {
            var targetInodes = GetListeningInodes(port, out bool tablesRead);
            if (!tablesRead) return false;
            if (targetInodes.Count == 0) return false;
            var fdDir = $"/proc/{pid}/fd";
            if (!Directory.Exists(fdDir)) return false;
            foreach (var fd in Directory.GetFiles(fdDir))
            {
                try
                {
                    var link = File.ResolveLinkTarget(fd, true)?.ToString() ?? "";
                    foreach (var ino in targetInodes)
                        if (link.Contains($"socket:[{ino}]")) return true;
                }
                catch { }
            }
            return false;
        }
        catch { return false; }
    }


    /// <summary>
    /// The server.pid governing this game: always <c>{savePath}/server.pid</c>.
    /// Pinned to the target game : no listener-/proc/cwd probing and
    /// no directory-tree walk — those could return a FOREIGN game's pid file
    /// (nested checkouts, attacker-planted files) and signal the wrong world.
    /// Callers wanting discovery must do it explicitly, never implicitly here.
    /// </summary>
    public static string LocateServerPidFile(string savePath)
    {
        return Path.Combine(savePath, "server.pid");
    }

    /// <summary>
    /// Compatibility forwarder: <paramref name="port"/> was never read (the
    /// file is always <c>{savePath}/server.pid</c>). Kept so existing callers
    /// compile with zero behavior delta.
    /// </summary>
    public static string LocateServerPidFile(int port, string savePath)
    {
        _ = port;
        return LocateServerPidFile(savePath);
    }

    /// <summary>
    /// The claim to write for <paramref name="pid"/>: the process's own start
    /// time when it can be read, else the current wall clock. Either way a
    /// pid reused later starts after the recorded time, so a reader can tell
    /// the file no longer names the process that wrote it. The start time is
    /// preferred because the same process reads it back exactly.
    /// </summary>
    internal static PidClaim NewClaim(int pid)
    {
        return new(pid, ProcessStartUtc(pid) ?? DateTime.UtcNow);
    }

    /// <summary>
    /// Serialized claim: the pid on the first line (keeps <c>head -n1</c> and
    /// bare-pid readers working) and the claim time on the second.
    /// </summary>
    internal static string FormatClaim(PidClaim claim)
    {
        if (claim.WrittenUtc is not DateTime written)
            return claim.Pid.ToString(CultureInfo.InvariantCulture);
        return $"{claim.Pid.ToString(CultureInfo.InvariantCulture)}\n{written.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)}";
    }

    // The process's own start time in UTC, or null when it cannot be read
    // (permissions on some platforms, short-lived process).
    private static DateTime? ProcessStartUtc(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            var start = process.StartTime;
            return start.Kind == DateTimeKind.Utc ? start : start.ToUniversalTime();
        }
        catch { return null; }
    }

    /// <summary>
    /// Whether <paramref name="claim"/> still names a live server: the pid is
    /// one of this engine's processes AND its own start time is not after the
    /// recorded claim time (a recycled pid starts later). A legacy claim
    /// carries no time and is checked on process shape alone; an unreadable
    /// start time fails closed the same way, so a live server is never
    /// reported stale merely because its start time could not be read.
    /// </summary>
    internal static bool ClaimNamesLiveServer(PidClaim claim)
    {
        if (!IsServerProcess(claim.Pid)) return false;
        return ClaimTimeCouldBelongToProcess(claim);
    }

    /// <summary>
    /// Whether the recorded claim time is consistent with
    /// <paramref name="claim"/>'s pid: a process whose own start time is
    /// before the claim (plus a small tolerance for clock read differences)
    /// could be the one that wrote it, so a pid recycled later — its start
    /// time after the claim — is ruled out. A claim with no time, or a pid
    /// whose start time cannot be read, cannot be ruled out and passes: an
    /// unreadable start time must never make a live server look stale.
    /// </summary>
    internal static bool ClaimTimeCouldBelongToProcess(PidClaim claim)
    {
        if (claim.WrittenUtc is not DateTime written) return true;
        if (ProcessStartUtc(claim.Pid) is not DateTime start) return true;
        return start <= written + ClaimTimeTolerance;
    }

    /// <summary>
    /// Live pid + fresh file = a concurrent starter still booting (the daemon
    /// parent holds the parent pid until it exits; the child re-claims right
    /// after). Wait bounded for the claim to go stale (file replaced with a
    /// different claim, or the pid no longer names a live server); true means
    /// the caller should re-read and proceed, false means a genuinely running
    /// server that must be refused. An old file naming a live pid never waits
    /// — that server is already running.
    /// </summary>
    private static bool FreshLiveClaimWentStale(string pidPath, PidClaim oldClaim)
    {
        try
        {
            if ((DateTime.UtcNow - File.GetLastWriteTimeUtc(pidPath)).TotalSeconds >= 2.0)
                return false;
        }
        catch { return false; }
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
        // Bounded poll without Thread.Sleep (banned in production): a fresh
        // ManualResetEventSlim waited with timeout is the accepted idle here.
        using var beat = new ManualResetEventSlim(false);
        while (DateTime.UtcNow < deadline)
        {
            beat.Wait(100);
            if (TryReadClaim(pidPath) != oldClaim) return true;
            if (!ClaimNamesLiveServer(oldClaim)) return true;
        }
        return false;
    }

    /// <summary>
    /// Attempts to atomically acquire the PID file at <c>{savePath}/server.pid</c>.
    /// Mirrors <c>atheriz/atheriz.py:486-555 start_server</c> PID race:
    ///   - if file exists: read old_pid, if IsServerProcess → fail ("already running")
    ///   - else remove stale and try CreateNew
    ///   - on FileExistsError re-read and verify again (up to 3 attempts)
    /// Also matches <c>spawn_daemon:1165-1235</c> concurrent spawn handling (no age
    /// gate: a live rival returns "already running" before the stale path).
    /// Returns true if acquired; caller must Dispose/Release.
    /// </summary>
    // Single source for the "already running" refusal: both stale/live
    // refusal sites below format this constant, and Program.cs keeps no
    // prose copy (a comment copy once let a grep-pin pass while the live
    // message lived here).
    internal const string AlreadyRunningMessagePrefix = "Server is already running with PID:";
    public const string WipeLockFileName = ".wipe-lock";
    // Freshness bound for a wipe lock: wipes complete in seconds, so an
    // older file is a crashed wiper, not a live one.
    public static readonly TimeSpan WipeLockFreshFor = TimeSpan.FromMinutes(5);

    public static string WipeLockPath(string savePath) => Path.Combine(savePath, WipeLockFileName);

    // True when a fresh wipe lock is held: reset and new
    // --overwrite hold this across their irreversible deletes so a starter
    // claiming pid/DB in the recheck-to-delete gap is refused instead of
    // shredded.
    public static bool IsWipeLocked(string savePath)
    {
        try
        {
            var info = new FileInfo(WipeLockPath(savePath));
            if (!info.Exists) return false;
            return DateTimeOffset.UtcNow - info.LastWriteTimeUtc < WipeLockFreshFor;
        }
        catch { return false; }
    }

    // Exclusive wipe hold, or null when another wipe is live. The handle
    // must stay open until the wipe + setup complete; a crashed holder
    // stops refreshing nothing (mtime only) and ages out via IsWipeLocked.
    public static FileStream? TryAcquireWipeLock(string savePath)
    {
        try
        {
            // Never plant a relative save folder outside a game folder: the
            // engine checkout itself is not a game, and `reset` from there
            // would otherwise leave ./save/.wipe-lock behind.
            try { Atheriz.Core.Utils.PathGuards.GuardSavePath(savePath); } catch { return null; }
            if (IsWipeLocked(savePath)) return null;
            Directory.CreateDirectory(savePath);
            // OpenOrCreate (never truncate): exclusion comes from FileShare.None,
            // freshness from mtime — a stale crashed-wipe file is simply old.
            return new FileStream(WipeLockPath(savePath), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch { return null; }
    }

    // Clean release of a wipe hold: disposes the handle AND
    // deletes the lock file so the replacement start right after setup is
    // not refused. Only crashes leave the file behind (stale-aged), and
    // abort paths deliberately keep it (fail closed for five minutes).
    public static void ReleaseWipeLock(FileStream? handle, string savePath)
    {
        try { handle?.Dispose(); } catch { }
        try { File.Delete(WipeLockPath(savePath)); } catch { }
    }
    public static bool TryAcquire(string savePath, out PidFile? pidFile, out string? reason, int webserverPort = 9999)
    {
        pidFile = null;
        reason = null;

        // Guard — atheriz/atheriz.py:508-512 + PathGuards (Core; Server wrapper deleted as redundant)
        Atheriz.Core.Utils.PathGuards.GuardSavePath(savePath);
        Atheriz.Core.Utils.PathGuards.EnsureSaveDirectory(savePath);

        // Wipe mutual exclusion: a reset/new --overwrite wiper
        // holds this from its liveness re-check through setup; starting
        // into it would shred a live database mid-write.
        if (IsWipeLocked(savePath))
        {
            reason = "A wipe is in progress for this world; refusing to start into it.";
            return false;
        }

        var pidPath = Path.Combine(savePath, "server.pid");

        int currentPid = Environment.ProcessId; // atheriz.py:507 pid = os.getpid()
        var ownClaim = NewClaim(currentPid);

        // Atomic create attempts — atheriz.py:517-554 (3 retries). The stale
        // check runs inside the loop so a fresh live claim that goes stale
        // mid-wait is re-read instead of refused.
        //
        // Shared stale-file verdict for the pre-create check and the
        // FileExists retry path below: live rival → refusal text; a fresh
        // live claim that went stale mid-flight → retry; otherwise proceed.
        // The port guard runs unconditionally — a corrupt/unparseable pid
        // file must not bypass it merely because TryReadPid returned null
        // (split-brain guard: never delete-and-retry into a bound port).
        // The delete steps stay at the call sites — they genuinely differ
        // (announced + terminal failure vs silent swallow + retry).
        (string? refusal, bool staleRetry, PidClaim? staleClaim) StaleVerdict()
        {
            PidClaim? oldClaim = TryReadClaim(pidPath);
            if (oldClaim is PidClaim claim && ClaimNamesLiveServer(claim))
            {
                if (FreshLiveClaimWentStale(pidPath, claim)) return (null, true, null);
                return ($"{AlreadyRunningMessagePrefix} {claim.Pid}", false, null);
            }
            if (IsPortListening(webserverPort))
                return ($"Port {webserverPort} still listening; refusing to overwrite PID file for an unverified process.", false, null);
            return (null, false, oldClaim);
        }
        for (int attempt = 0; attempt < 3; attempt++)
        {
            // First stale check — atheriz.py:486-496
            if (File.Exists(pidPath))
            {
                // Verdict shared with the FileExists retry path (live rival /
                // bound port refused inside StaleVerdict).
                var (refusal, staleRetry, staleClaim) = StaleVerdict();
                if (staleRetry) continue;
                if (refusal is not null) { reason = refusal; return false; }

                // Remove stale — atheriz.py:495. (No age/starting branch: the
                // live-PID check above already returned for a server process, so
                // any "just created" file reaching here is stale by definition.)
                // Verified against the inspected claim: a rival that claimed
                // between the verdict and this delete keeps its file and we
                // retry instead of deleting the winner.
                if (!TryRemoveStaleClaim(pidPath, staleClaim))
                {
                    // A rival claimed meanwhile when the file no longer holds
                    // the inspected claim: retry and re-read. Otherwise the
                    // removal itself failed — abort as before.
                    if (TryReadClaim(pidPath) != staleClaim) continue;
                    reason = "Failed to remove stale PID file.";
                    return false;
                }
                AtherizLogger.LogInformation("Removing stale PID file.");
            }

            try
            {
                // Mirrors open(pid_file, "x") + os.open O_EXCL 0o600
                using var fs = new FileStream(pidPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                var pidBytes = System.Text.Encoding.UTF8.GetBytes(FormatClaim(ownClaim));
                fs.Write(pidBytes, 0, pidBytes.Length);
                // Durable before anyone reads it: a crash between write and
                // flush can leave an empty pid file that later parses as invalid.
                fs.Flush(true);
                // UnixFileMode 0o600 — atheriz.py relies on os.open 0o600; we set via FsUtil per AGENTS POSIX best-effort

                FsUtil.TryChmod0600(pidPath);
                pidFile = new PidFile(pidPath, true, ownClaim);
                return true;
            }
            catch (IOException ex) when ((ex.HResult & 0xFFFF) == 80 || File.Exists(pidPath))
            {
                // FileExists — atheriz.py:520 except FileExistsError
                // Same verdict as the first stale check (live rival / bound
                // port refused inside StaleVerdict); only the delete-and-
                // retry tail below differs.
                var (refusal2, staleRetry2, staleClaim2) = StaleVerdict();
                if (staleRetry2) continue;
                if (refusal2 is not null) { reason = refusal2; return false; }

                // No age gate: a live rival PID returned "already running"
                // above, so anything reaching here is stale by definition —
                // remove only when it still holds the inspected claim (a
                // rival winner keeps its file) and retry.
                TryRemoveStaleClaim(pidPath, staleClaim2);
                if (attempt == 2)
                {
                    reason = "Failed to acquire PID file after retries";
                    return false;
                }
                // retry — atheriz.py:530-554 second attempt
                continue;
            }
            catch (Exception ex)
            {
                reason = $"Failed to acquire PID file: {ex.Message}";
                return false;
            }
        }

        reason = "Failed to acquire PID file after retries";
        return false;
    }

    // Shared pid-file read for the CLI liveness probes (create/reset/
    // restart/stop + the game-folder guard): line 1 is the pid, and when a
    // second line is present it must parse as the claim time — anything else
    // is an invalid claim. A corrupt file must not fall back to the legacy
    // one-line reading, which would silently drop the identity check. A
    // legacy one-line file yields a claim with no time.
    internal static PidClaim? TryReadClaim(string pidPath)
    {
        try
        {
            var lines = File.ReadAllLines(pidPath, System.Text.Encoding.UTF8);
            if (lines.Length == 0) return null;
            if (!int.TryParse(lines[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid))
                return null;
            if (lines.Length < 2) return new(pid, null);
            if (!DateTime.TryParse(lines[1].Trim(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var written))
                return null;
            return new(pid, written.ToUniversalTime());
        }
        catch { return null; }
    }

    // Compatibility wrapper over the single claim read (callers that only
    // need the number keep working; a TryParse failure is a dead claim).
    internal static int? TryReadPid(string pidPath)
    {
        return TryReadClaim(pidPath)?.Pid;
    }

    // Live-claim probe: the file parses AND the claim still names a verified
    // server process. Stale/dead/unparsed/foreign/recycled pids report false
    // (never throw).
    internal static bool IsLiveClaim(string pidPath, out int pid)
    {
        var claim = TryReadClaim(pidPath);
        if (claim is PidClaim c && ClaimNamesLiveServer(c)) { pid = c.Pid; return true; }
        pid = claim?.Pid ?? -1;
        return false;
    }

    /// <summary>
    /// Release the PID file — mirrors <c>atheriz/atheriz.py:679 pid_file.unlink()</c> on shutdown.
    /// Owner-verified: only deletes when the file still contains our own claim, so a stale
    /// <c>PidFile</c> can never delete a live successor's pid file on pid reuse.
    /// No finalizer: finalization during a long <c>RunAsync</c> could delete the live pid.
    /// </summary>
    public void Release()
    {
        if (_disposed) return;
        if (!_acquired) return;
        // Same exists-and-equals-owner delete check as ReleaseIfOwner below.
        ReleaseIfOwner(PidPath, _ownClaim);
        _acquired = false;
    }

    /// <summary>
    /// Owner-verified delete for CLI paths that never acquired the file
    /// (e.g. <c>stop</c> acting on another process's pid file): deletes only
    /// when the file still contains <paramref name="expectedPid"/>, so a stale
    /// stop handle can never remove a live successor's pid file across the
    /// read/kill/delete window (pid reuse).
    /// </summary>
    public static bool ReleaseIfOwner(string pidPath, int expectedPid)
        => ReleaseIfOwner(pidPath, expectedPid, expectedWrittenUtc: null);

    /// <summary>
    /// Owner-verified delete by full claim identity: deletes only when the
    /// file still holds exactly <paramref name="expected"/> — pid and claim
    /// time — so a successor that reused the pid and rewrote the file keeps
    /// its claim.
    /// </summary>
    internal static bool ReleaseIfOwner(string pidPath, PidClaim expected)
        => ReleaseIfOwner(pidPath, expected.Pid, expected.WrittenUtc);

    private static bool ReleaseIfOwner(string pidPath, int expectedPid, DateTime? expectedWrittenUtc)
    {
        // Atomic-claim delete: Exists + read + Delete are three separate
        // syscalls — a successor claiming between the read and the delete
        // loses its live file. Instead atomically rename the file aside
        // first: a successor racing us creates a FRESH pidPath the moment we
        // move it, so deleting our renamed copy can never touch the live
        // claim. A non-matching file is moved back unless a successor
        // already claimed (then ours was stale — drop it).
        string sidecar = $"{pidPath}.releasing-{Environment.ProcessId}";
        try
        {
            if (!File.Exists(pidPath)) return false;
            try { File.Move(pidPath, sidecar); }
            catch { return false; }
        }
        catch { return false; }
        try
        {
            var current = TryReadClaim(sidecar);
            bool isOurs = current is PidClaim claim
                && claim.Pid == expectedPid
                && (expectedWrittenUtc is null || claim.WrittenUtc == expectedWrittenUtc);
            if (isOurs)
            {
                try { File.Delete(sidecar); } catch { }
                return true;
            }
            try { File.Move(sidecar, pidPath); }
            catch
            {
                // A successor claimed pidPath meanwhile: our copy is stale.
                try { File.Delete(sidecar); } catch { }
            }
            return false;
        }
        catch
        {
            try
            {
                if (File.Exists(sidecar) && !File.Exists(pidPath)) File.Move(sidecar, pidPath);
                else if (File.Exists(sidecar)) File.Delete(sidecar);
            }
            catch { }
            return false;
        }
    }

    /// <summary>
    /// Verified stale removal for the acquire path: deletes <paramref name="pidPath"/>
    /// only when it still holds exactly <paramref name="expected"/> — the stale
    /// claim the verdict was made on. A rival that claimed between the verdict
    /// and this delete keeps its file (this returns false so the caller retries
    /// and re-reads), instead of losing its fresh claim to a blind delete that
    /// lets two starters proceed against one save directory.
    /// </summary>
    internal static bool TryRemoveStaleClaim(string pidPath, PidClaim? expected)
    {
        // Unique sidecar per call: same-process racers must not share one.
        string sidecar = $"{pidPath}.removing-{Environment.ProcessId}-{Guid.NewGuid():N}";
        try
        {
            if (!File.Exists(pidPath)) return true;
            try { File.Move(pidPath, sidecar); }
            catch { return false; }
        }
        catch { return false; }
        try
        {
            if (TryReadClaim(sidecar) == expected)
            {
                try { File.Delete(sidecar); } catch { }
                return true;
            }
            try { File.Move(sidecar, pidPath); }
            catch
            {
                // A rival claimed pidPath meanwhile: our moved copy is stale.
                try { File.Delete(sidecar); } catch { }
            }
            return false;
        }
        catch
        {
            try
            {
                if (File.Exists(sidecar) && !File.Exists(pidPath)) File.Move(sidecar, pidPath);
                else if (File.Exists(sidecar)) File.Delete(sidecar);
            }
            catch { }
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Release();
        GC.SuppressFinalize(this);
    }
}

using Atheriz.Core.Plugins;

namespace Atheriz.Server.Gateway;

internal sealed partial class Gateway(AtherizSettings settings)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<long, Player> _players = [];
    private readonly Dictionary<long, TaskCompletionSource<bool>> _checks = [];
    private readonly HashSet<long> _closed = [];
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private WorkerProcess? _active;
    private bool _paused = true;
    private bool _lost;
    private bool _holdCloses;
    private long _nextId;
    private long _attempt;
    private long _heldBytes;
    private int _requests;
    private TaskCompletionSource? _requestsDone;
    private CancellationTokenSource _streams = new();
    private readonly int _peerLimit = (int)Math.Max(262144L, Math.Max(settings.WebsocketMaxMessageSize, 3L * settings.TelnetMaxLine));
    internal bool Ready { get { lock (_gate) return !_paused && _active is not null; } }

    private void Exited(WorkerProcess worker)
    {
        lock (_gate)
        {
            if (_active != worker) return;
            _paused = _lost = true;
            foreach (var player in _players.Values) player.Finish();
            foreach (var check in _checks.Values) check.TrySetResult(false);
            Console.Error.WriteLine("Gateway lost its active game worker.");
        }
    }

    private void Deliver(WorkerProcess worker, Frame frame)
    {
        lock (_gate)
        {
            if (worker != _active) return;
            if (frame.Kind == Kind.Restart)
            {
                _ = Task.Run(() => RequestAsync(frame.Read<int>()));
                return;
            }
            if (frame.Kind is Kind.Accepted or Kind.Rejected)
            {
                if (_checks.TryGetValue(frame.Id, out var check)) check.TrySetResult(frame.Kind == Kind.Accepted);
                return;
            }
            if (!_players.TryGetValue(frame.Id, out var player)) return;
            if (frame.Kind == Kind.Drained)
            {
                player.Waiting = false;
                if (!_paused) ReleaseBatch(player, worker);
            }
            else player.Output(frame);
        }
    }

    private async Task RequestAsync(int player)
    {
        var timer = Stopwatch.StartNew();
        string? error = await RestartAsync(message => Report(message));
        Report(error is null
            ? $"Server reloaded in {timer.Elapsed.TotalSeconds:F2} seconds."
            : $"Restart failed: {error}", player);
    }

    // Only in-game requests report progress. Resolve the active worker again
    // after the handoff so the restored sessions receive the final result.
    private void Report(string message, int player = 0)
    {
        lock (_gate)
            _active?.Link.TrySend(new(Kind.Result, player, Encoding.UTF8.GetBytes(message)));
    }

    private void Input(Frame frame)
    {
        lock (_gate)
        {
            if (!_players.TryGetValue(frame.Id, out var player)) return;
            if (!_paused && !player.Waiting && _active is { } worker)
            {
                if (!worker.Link.TrySend(frame)) player.Finish();
                return;
            }
            int bytes = frame.Data.Length;
            if (player.Held.Count >= Math.Min(32, settings.ConnectionInputQueueLimit) ||
                player.Bytes + bytes > _peerLimit || _heldBytes + bytes > Math.Max(_peerLimit, 16 * 1024 * 1024))
            {
                player.Finish();
                return;
            }
            player.Held.Enqueue(frame);
            player.Bytes += bytes;
            _heldBytes += bytes;
        }
    }

    private void ReleaseBatch(Player player, WorkerProcess worker)
    {
        if (player.Held.Count == 0 || player.Waiting) return;
        int count = Math.Min(8, Math.Max(1, settings.ConnectionInputQueueLimit - 1));
        while (count-- > 0 && player.Held.TryDequeue(out var input))
        {
            player.Bytes -= input.Data.Length;
            _heldBytes -= input.Data.Length;
            if (!worker.Link.TrySend(input)) { player.Finish(); return; }
        }
        player.Waiting = true;
        if (!worker.Link.TrySend(new(Kind.Barrier, player.Id))) player.Finish();
    }

    private void Remove(Player player)
    {
        lock (_gate)
        {
            if (!_players.Remove(player.Id)) return;
            _heldBytes -= player.Bytes;
            if (_holdCloses) _closed.Add(player.Id);
            else _active?.Link.TrySend(new(Kind.Close, player.Id));
            player.Finish();
        }
    }

    private void EndPause(WorkerProcess worker, Kind marker)
    {
        lock (_gate)
        {
            foreach (long id in _closed) worker.Link.Send(new(Kind.Close, id));
            _closed.Clear();
            _holdCloses = false;
            worker.Link.Send(new(marker, _attempt));
        }
    }

    private void Forward(WorkerProcess worker)
    {
        lock (_gate)
        {
            if (_lost || _active != worker) throw new IOException("Game worker disconnected.");
            foreach (var player in _players.Values) ReleaseBatch(player, worker);
            _paused = false;
        }
    }

    internal async Task StartAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var worker = new WorkerProcess(Deliver, Exited);
        _active = worker;
        await worker.VerifyAsync(settings, deadline.Token);
        await ActivateAsync(worker, [], deadline.Token);
    }

    private async Task ActivateAsync(WorkerProcess worker, List<Frame> sessions, CancellationToken token)
    {
        lock (_gate) _active = worker;
        worker.Link.Send(new(Kind.Activate, _attempt));
        foreach (var session in sessions) worker.Link.Send(session);
        EndPause(worker, Kind.EndRestore);
        var ready = await worker.ReadAsync(token);
        if (ready.Kind != Kind.Ready) throw new InvalidDataException("Game startup failed.");
        worker.Address = ready.Read<string>();
        Forward(worker);
        Console.WriteLine($"Gateway {Environment.ProcessId} serving worker {worker.Id}, {sessions.Count} session(s).");
    }

    private async Task<WorkerProcess> BuildReplacementAsync(Action<string>? progress)
    {
        string name = Path.GetFileName(WorkerProcess.Entry);
        string? project = PluginBuilder.FindGameHostProjects(settings).FirstOrDefault(path =>
            Path.GetFileNameWithoutExtension(path) + ".dll" == name);
        if (name == "Atheriz.Server.dll" && EngineBuilder.TryResolveEngineRoot(out var root) &&
            root is not null && File.Exists(Path.Combine(root, EngineBuilder.ServerCsprojRel)))
            project = Path.Combine(root, EngineBuilder.ServerCsprojRel);

        // An active CLI or foreground host can lock the original bin directory on Windows.
        // Build the owning project once into a new directory, including its references.
        string? stage = OperatingSystem.IsWindows() && project is not null
            ? Directory.CreateTempSubdirectory("atheriz-").FullName : null;
        try
        {
            Task<bool> Build(string path, CancellationToken token)
            {
                progress?.Invoke($"Building {Path.GetFileName(path)}...");
                return PluginBuilder.BuildAsync(path, token, null, stage);
            }
            var build = await BuildCoordinator.EnsureAllBuiltAsync(settings, engineBuild: Build, gameBuild: Build, progress: progress);
            if (!build.Ok) throw new InvalidOperationException(build.Summary);
            progress?.Invoke(build.Summary);
            // The game's staleness check omits engine dependencies. Let MSBuild
            // update the typed executable on an engine-only change as well.
            if (project is not null && (stage is not null || name != "Atheriz.Server.dll") &&
                !await Build(project, CancellationToken.None))
                throw new InvalidOperationException($"Could not rebuild {Path.GetFileName(project)}.");
            progress?.Invoke("Starting the replacement server...");
            return new WorkerProcess(Deliver, Exited, stage is null ? null : Path.Combine(stage, name));
        }
        catch
        {
            if (stage is not null) Directory.Delete(stage, recursive: true);
            throw;
        }
    }

    internal async Task<string?> RestartAsync(Action<string>? progress = null)
    {
        if (!await _lifecycle.WaitAsync(0)) return "Restart already in progress.";
        WorkerProcess? candidate = null;
        WorkerProcess? reserved = null;
        bool paused = false, committed = false;
        var watch = Stopwatch.StartNew();
        try
        {
            if (!Ready || _active is not { } old) return "Game worker unavailable.";
            _attempt++;
            old.Link.Send(new(Kind.Reserve, _attempt));
            using var reservation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            reserved = old;
            Frame response;
            do { response = await old.ReadAsync(reservation.Token); } while (response.Id != _attempt);
            if (response.Kind == Kind.Refused) return response.Read<string>();
            if (response.Kind != Kind.Reserved) throw new InvalidDataException("Invalid restart reservation.");
            candidate = await BuildReplacementAsync(progress);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await candidate.VerifyAsync(settings, deadline.Token);
            Console.WriteLine($"Gateway prepared worker {candidate.Id} in {watch.ElapsedMilliseconds} ms.");
            watch.Restart();
            deadline.CancelAfter(TimeSpan.FromSeconds(90));
            Task requests;
            lock (_gate)
            {
                if (!Ready || _checks.Count != 0 || _players.Values.Any(p => p.Waiting))
                    return "Player admission or input drain in progress.";
                paused = _paused = _holdCloses = true;
                requests = _requests == 0 ? Task.CompletedTask :
                    (_requestsDone = new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
            await _streams.CancelAsync();
            _streams.Dispose();
            _streams = new();
            await requests.WaitAsync(TimeSpan.FromSeconds(10), deadline.Token);
            progress?.Invoke("Saving the world and transferring sessions...");
            old.Link.Send(new(Kind.Pause, _attempt));
            List<Frame> sessions = [];
            HashSet<long> seen = [];
            while (true)
            {
                var frame = await old.ReadAsync(deadline.Token);
                if (frame.Kind == Kind.Snapshot && seen.Add(frame.Id))
                {
                    sessions.Add(frame);
                    continue;
                }
                if (frame.Id != _attempt) throw new InvalidDataException("Stale restart response.");
                if (frame.Kind == Kind.Refused) throw new InvalidOperationException(frame.Read<string>());
                if (frame.Kind != Kind.Prepared || frame.Read<int>() != sessions.Count)
                    throw new InvalidDataException("Incomplete session list.");
                break;
            }
            lock (_gate)
            {
                if (!seen.SetEquals(_players.Keys.Concat(_closed))) throw new InvalidDataException("Connection list changed.");
                committed = true;
                _active = null;
            }
            try { await old.ExitAsync(Kind.Commit, deadline.Token); }
            finally { old.Dispose(); }
            await ActivateAsync(candidate, sessions, deadline.Token);
            candidate = null;
            Console.WriteLine($"Gateway resumed after {watch.ElapsedMilliseconds} ms.");
            return null;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Gateway restart failed: {ex}");
            if (paused && !committed && _active is { } original)
            {
                try
                {
                    EndPause(original, Kind.Resume);
                    using var expiry = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    while (true)
                    {
                        var reply = await original.ReadAsync(expiry.Token);
                        if (reply.Kind == Kind.Resumed && reply.Id == _attempt) break;
                    }
                    Forward(original);
                    return ex.Message;
                }
                catch (Exception resumeError) { Console.Error.WriteLine(resumeError); }
            }
            if (paused)
            {
                lock (_gate)
                {
                    if (_active == candidate) _active = null;
                    foreach (var client in _players.Values) client.Finish();
                }
            }
            return ex.Message;
        }
        finally
        {
            if (!committed) reserved?.Link.TrySend(new(Kind.Release, _attempt));
            candidate?.Dispose();
            _lifecycle.Release();
        }
    }

    internal async Task StopAsync()
    {
        await _lifecycle.WaitAsync();
        WorkerProcess? old;
        lock (_gate)
        {
            _paused = true;
            old = _active;
            _active = null;
            foreach (var client in _players.Values) client.Finish();
        }
        if (old is null) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { await old.ExitAsync(Kind.Stop, timeout.Token); }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); }
        finally { old.Dispose(); }
    }
}

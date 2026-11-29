using System.Diagnostics;
using Atheriz.Core.Utils;

namespace Atheriz.Core.Concurrency;

/// <summary>
/// Bounded worker pool mirroring <c>atheriz/globals/asyncthreadpool.py:69</c> AsyncThreadPool.
/// </summary>
public class AsyncThreadPool : IDisposable
{
    public const double ReliefSpawnCooldownSeconds = 1.0;

    private readonly int _maxThreads;
    private readonly int _reliefLimit;
    private readonly TimeSpan _watchdogThreshold;

    // The queue monitor wakes workers for new work and shutdown. When both locks
    // are needed, take the worker lock first. Stop writes _stopped under both.
    private readonly Queue<WorkItem> _queue = new();
    private readonly object _queueLock = new();
    private int _queueLimit;
    private bool _stopped;
    private double _lastFullLogSeconds = double.NegativeInfinity;

    private readonly List<Thread> _fixedThreads = [];
    private readonly List<Thread> _reliefThreads = [];
    private readonly Lock _lock = new();
    private int _busy;
    private long _lastReliefSpawnTicks;
    private readonly Dictionary<long, (string Name, double StartedSeconds)> _currentTasks = [];
    private double? _saturatedSince;
    private double _lastStarvationLog;
    private Timer? _watchdogTimer;
    private int _watchdogRunning; // Interlocked guard: Timer ticks must not overlap a slow tick
    private bool _disposed;

    private readonly record struct WorkItem(Delegate Callback, string Name)
    {
        public Task Run()
        {
            if (Callback is Func<Task> asyncFunc) return asyncFunc();
            ((Action)Callback)();
            return Task.CompletedTask;
        }
    }

    public AsyncThreadPool(
        int? maxThreads = null,
        int? queueLimit = null,
        int? reliefLimit = null,
        TimeSpan? watchdogSeconds = null,
        TimeSpan? watchdogInterval = null)
    {
        _maxThreads = Math.Max(1, maxThreads ?? Environment.ProcessorCount);
        _queueLimit = queueLimit ?? 10000;
        _reliefLimit = reliefLimit ?? Environment.ProcessorCount;
        _watchdogThreshold = watchdogSeconds ?? TimeSpan.FromSeconds(30);
        var interval = watchdogInterval ?? TimeSpan.FromSeconds(5);

        // threads[1:] are the fixed workers, so maxThreads counts the async
        // slot plus (maxThreads-1) workers.
        int fixedCount = Math.Max(1, _maxThreads - 1);
        for (int i = 0; i < fixedCount; i++)
        {
            var t = new Thread(WorkLoop) { IsBackground = true, Name = $"AtherizWorker-{i}" };
            t.Start();
            _fixedThreads.Add(t);
        }
        // Watchdog runs on a Timer, not a dedicated thread: the Timer IS the
        // interval, so no slice-sleep loop and no extra thread per pool.
        _watchdogTimer = new Timer(WatchdogTick, null, interval, interval);
    }

    // Relief idle bound: a relief worker with no work exits after this long.
    private static readonly TimeSpan ReliefIdleTimeout = TimeSpan.FromMilliseconds(500);

    public int MaxThreads => _maxThreads;
    public int Busy { get { lock (_lock) return _busy; } }
    public int QueueCount { get { lock (_queueLock) return _queue.Count; } }
    public int QueueLimit
    {
        get { lock (_queueLock) return _queueLimit; }
        set { lock (_queueLock) { _queueLimit = value; } }
    }
    public int ReliefCount { get { lock (_lock) return _reliefThreads.Count; } }
    public IReadOnlyList<Thread> FixedThreads { get { lock (_lock) return [.. _fixedThreads]; } }
    public IReadOnlyList<Thread> ReliefThreads { get { lock (_lock) return [.. _reliefThreads]; } }
    public bool IsStopped { get { lock (_lock) return _stopped; } }

    private bool TryTakeWork(bool relief, out WorkItem item)
    {
        lock (_queueLock)
        {
            while (!_queue.TryDequeue(out item))
            {
                if (_stopped) return false;
                if (relief)
                {
                    Monitor.Wait(_queueLock, ReliefIdleTimeout);
                    return _queue.TryDequeue(out item);
                }
                Monitor.Wait(_queueLock);
            }
            return true;
        }
    }

    private void WorkLoop(object? arg)
    {
        bool relief = arg is true;
        long id = Environment.CurrentManagedThreadId;
        try
        {
            while (TryTakeWork(relief, out var item))
            {
                lock (_lock)
                {
                    _busy++;
                    _currentTasks[id] = (item.Name, GameClock.MonotonicSeconds());
                }
                try { RunInternal(item); }
                finally
                {
                    lock (_lock)
                    {
                        _busy--;
                        _currentTasks.Remove(id);
                    }
                }
            }
        }
        finally
        {
            if (relief)
            {
                lock (_lock) _reliefThreads.Remove(Thread.CurrentThread);
            }
        }
    }

    // Bound on the inline wait for an incomplete async operation.
    // A hung task must not pin a fixed worker forever; on timeout the slot
    // is released and the operation continues detached on the CLR pool with
    // a fault-logging continuation attached.
    private const int WorkItemInlineWaitSeconds = 30;

    private static void RunInternal(WorkItem item)
    {
        // Count an incomplete async callback as busy until it completes or its wait expires.
        try
        {
            var task = item.Run();
            if (!task.IsCompleted)
            {
                bool done;
                try { done = task.Wait(TimeSpan.FromSeconds(WorkItemInlineWaitSeconds)); }
                catch { done = true; }
                if (!done)
                {
                    // hung async op — release the worker slot instead
                    // of pinning it unboundedly; keep fault visibility via a
                    // detached continuation.
                    try
                    {
                        task.ContinueWith(t =>
                        {
                            if (t.IsFaulted && t.Exception is not null) try { AtherizLogger.LogError(t.Exception.ToString()); } catch { Console.Error.WriteLine(t.Exception.ToString()); }
                        }, TaskScheduler.Default);
                    }
                    catch { }
                    try { AtherizLogger.LogError($"Work item exceeded {WorkItemInlineWaitSeconds}s without completing; worker slot released."); } catch { }
                    return;
                }
                if (task.IsFaulted && task.Exception is not null) try { AtherizLogger.LogError(task.Exception.ToString()); } catch { Console.Error.WriteLine(task.Exception.ToString()); }
            }
            else if (task.IsFaulted && task.Exception is not null)
            {
                try { AtherizLogger.LogError(task.Exception.ToString()); } catch { Console.Error.WriteLine(task.Exception.ToString()); }
            }
        }
        catch (Exception ex) { try { AtherizLogger.LogError(ex.ToString()); } catch { Console.Error.WriteLine(ex.ToString()); } }
    }

    /// <summary>Spawns a relief worker if the pool is saturated and cooldown elapsed. Public so hosts can prod relief.</summary>
    public void MaybeSpawnReliefWorker()
    {
        lock (_lock)
        {
            lock (_queueLock)
            {
                if (_queue.Count == 0) return;
            }
            StartReliefIfNeeded();
        }
    }

    // Caller holds _lock and has observed queued work.
    private void StartReliefIfNeeded()
    {
        int count = _reliefThreads.Count;
        if (_stopped || count >= _reliefLimit || _busy < _fixedThreads.Count + count) return;

        long now = Stopwatch.GetTimestamp();
        if (_lastReliefSpawnTicks != 0 &&
            Stopwatch.GetElapsedTime(_lastReliefSpawnTicks, now).TotalSeconds < ReliefSpawnCooldownSeconds)
            return;

        try
        {
            _reliefThreads.EnsureCapacity(count + 1);
            var thread = new Thread(WorkLoop) { IsBackground = true, Name = $"AtherizRelief-{count + 1}" };
            thread.Start(true);
            _reliefThreads.Add(thread);
        }
        catch (OutOfMemoryException)
        {
            // Existing workers can continue if the system cannot allocate a thread.
        }
        _lastReliefSpawnTicks = now;
    }

    private void WatchdogTick(object? state)
    {
        // A slow tick (LogStarvation does file IO outside the lock) must not
        // overlap the next interval: skip instead of stacking up.
        if (Interlocked.Exchange(ref _watchdogRunning, 1) == 1) return;
        try
        {
            Dictionary<long, (string, double)> snapshot;
            double saturatedFor;
            int busy;
            int qsize;
            lock (_lock)
            {
                if (_stopped) return;
                busy = _busy;
                int limit;
                lock (_queueLock) { qsize = _queue.Count; limit = _queueLimit; }
                if (qsize == 0 || (busy < _fixedThreads.Count && (limit == 0 || qsize < limit)))
                {
                    _saturatedSince = null;
                    return;
                }

                // A burst may fill the queue during the spawn cooldown. Recheck
                // here even if no subsequent submission can get into the queue.
                StartReliefIfNeeded();
                double now = GameClock.MonotonicSeconds();
                _saturatedSince ??= now;
                saturatedFor = now - _saturatedSince.Value;
                if (saturatedFor < _watchdogThreshold.TotalSeconds ||
                    now - _lastStarvationLog < _watchdogThreshold.TotalSeconds) return;

                _lastStarvationLog = now;
                snapshot = new(_currentTasks);
            }
            LogStarvation(qsize, busy, saturatedFor, snapshot);
        }
        finally { Interlocked.Exchange(ref _watchdogRunning, 0); }
    }

    private void LogStarvation(int qsize, int busy, double duration, Dictionary<long, (string Name, double Started)> tasks)
    {
        var now = GameClock.MonotonicSeconds();
        var detail = string.Join(", ", tasks.OrderBy(kv => kv.Key).Select(kv => $"{kv.Value.Name} running {now - kv.Value.Started:F1}s"));
        var msg = $"[AsyncThreadPool] starvation suspected: {qsize} task(s) queued, {busy}/{_fixedThreads.Count} workers busy for {duration:F1}s; running: [{detail}]";
        // Log via AtherizLogger which also echoes to Console.Error for CaptureAtherizLog (see Logger.Write).
        // Logger is the last resort here: if it throws there is nowhere left to report.
        try { AtherizLogger.LogError(msg); } catch (Exception) { }
    }

    public virtual bool AddTask(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        string name = action.Method.Name ?? "action";
        return AddInternal(action, name);
    }
    public virtual bool AddTask(Func<Task> asyncFunc)
    {
        ArgumentNullException.ThrowIfNull(asyncFunc);
        string name = asyncFunc.Method.Name ?? "asyncFunc";
        return AddInternal(asyncFunc, name);
    }
    public virtual bool AddTask(Action action, string name) => AddInternal(action, name);
    public virtual bool AddTask(Func<Task> asyncFunc, string name) => AddInternal(asyncFunc, name);
    // Cancellable work: the token is captured at submit time and observed when
    // the worker runs the item. No pool rewrite; the wrapper stays Func<Task>.
    public virtual bool AddTask(Func<CancellationToken, Task> work, string? name = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        return AddInternal(() => work(ct), name ?? work.Method.Name ?? "work");
    }

    // For python test compat: bool AddTask(Delegate) etc.
    // Typed delegate binding (replaces DynamicInvoke): closed Action/Func shapes
    // only. Callers with other shapes must bind arguments into a closure and use
    // the Action/Func<Task> overloads (narrowing of Python's arbitrary callables).
    private static Func<object?> BindDelegate(Delegate del, object?[] args)
    {
        args ??= [];
        if (args.Length == 0)
        {
            if (del is Action a) return () => { a(); return null; };
            if (del is Func<Task> ft) return () => ft();
            throw new ArgumentException($"Unsupported 0-arg delegate shape {del.Method.Name}; use an Action/Func<Task> overload.", nameof(del));
        }
        if (args is [var a0])
        {
            // Reference-type parameters via contravariance (covers Action<string> etc.).
            // Null arg passes through as null, matching the old DynamicInvoke behavior.
            if (del is Action<object> ao) return () => { ao(a0!); return null; };
            if (del is Func<object, Task> fo) return () => fo(a0!);
            throw new ArgumentException($"Unsupported 1-arg delegate shape {del.Method.Name}; bind arguments into an Action/Func<Task> closure.", nameof(del));
        }
        throw new ArgumentException($"AddTask/Run accept at most 1 delegate argument; bind arguments into an Action/Func<Task> closure.", nameof(args));
    }
    public virtual bool AddTask(Delegate del, params object?[] args)
    {
        var bound = BindDelegate(del, args);
        // Fallback: wrap delegate invoke (returned Task intentionally unobserved,
        // matching the historical DynamicInvoke fallback).
        string name = del.Method.Name ?? "delegate";
        return AddInternal(() => { bound(); return Task.CompletedTask; }, name);
    }

    public virtual void Run(Delegate del, params object?[] args)
    {
        try
        {
            var r = BindDelegate(del, args)();
            // A returned Task is not a loop coroutine (no loop exists here),
            // but it must not go unobserved: log faults like _do_async does.
            if (r is Task t) _ = t.ContinueWith(ct => { if (ct.IsFaulted && ct.Exception is not null) try { AtherizLogger.LogError(ct.Exception.ToString()); } catch (Exception) { } }, TaskScheduler.Default);
        }
        catch (Exception ex) { try { AtherizLogger.LogError(ex.ToString()); } catch (Exception) { } }
    }
    public virtual void Run(Action action)
    {
        try { action(); } catch (Exception ex) { try { AtherizLogger.LogError(ex.ToString()); } catch { Console.Error.WriteLine(ex.ToString()); } }
    }

    private bool AddInternal(Delegate callback, string name)
    {
        int limit;
        bool stopped;
        bool accepted;
        lock (_queueLock)
        {
            stopped = _stopped;
            limit = _queueLimit;
            accepted = !stopped && (limit == 0 || _queue.Count < limit);
            if (accepted)
            {
                _queue.Enqueue(new(callback, name));
                Monitor.Pulse(_queueLock);
            }
            else
            {
                double now = GameClock.MonotonicSeconds();
                if (now - _lastFullLogSeconds <= 10) return false;
                _lastFullLogSeconds = now;
            }
        }
        if (!accepted)
        {
            if (stopped) AtherizLogger.LogError("[AsyncThreadPool] task submitted after stop; discarded");
            else AtherizLogger.LogWarning($"[AsyncThreadPool] task queue full ({limit}); dropping task");
            return false;
        }
        if (_reliefLimit > 0 && Volatile.Read(ref _busy) >= _fixedThreads.Count)
            MaybeSpawnReliefWorker();
        return true;
    }

    // swapped the global pool drops this pool's delayed tasks (a cleared
    // global — standalone/test pools — still fires).
    private bool IsStalePool()
    {
        try
        {
            var cur = Globals.GlobalServices.TryGetPool();
            return cur is not null && !ReferenceEquals(cur, this);
        }
        catch { return false; }
    }

    public void Delay(TimeSpan delay, Action action)
    {
        if (action is null) return;
        _ = Task.Delay(delay).ContinueWith(_ =>
        {
            if (IsStopped || IsStalePool()) return;
            // A full queue at fire time must not silently drop the delayed
            // callback: run it inline on the timer thread instead.
            if (!AddTask(action) && !IsStopped) Run(action);
        }, TaskScheduler.Default);
    }
    public void Delay(TimeSpan delay, Func<Task> asyncFunc)
    {
        if (asyncFunc is null) return;
        _ = Task.Delay(delay).ContinueWith(_ =>
        {
            if (IsStopped || IsStalePool()) return;
            if (!AddTask(asyncFunc) && !IsStopped) Run(asyncFunc);
        }, TaskScheduler.Default);
    }
    public void Delay(double seconds, Action action) => Delay(TimeSpan.FromSeconds(seconds), action);
    public void Delay(double seconds, Func<Task> asyncFunc) => Delay(TimeSpan.FromSeconds(seconds), asyncFunc);

    public void Stop(bool wait = true, TimeSpan? timeout = null)
    {
        var started = Stopwatch.GetTimestamp();
        var budget = timeout ?? TimeSpan.FromSeconds(10);
        Thread[] workers;
        bool first;
        lock (_lock)
        {
            first = !_stopped;
            if (first)
            {
                lock (_queueLock)
                {
                    _stopped = true;
                    Monitor.PulseAll(_queueLock);
                }
                _watchdogTimer?.Dispose();
                _watchdogTimer = null;
            }
            workers = wait ? [.. _fixedThreads, .. _reliefThreads] : [];
        }

        if (first) AtherizLogger.LogInformation("at AsyncThreadPool.stop() ...");
        foreach (var worker in workers)
        {
            if (worker == Thread.CurrentThread) continue;
            var remaining = budget - Stopwatch.GetElapsedTime(started);
            if (!worker.Join(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero))
                AtherizLogger.LogError($"Thread {worker.Name} did not stop within {budget.TotalSeconds}s");
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        Stop();
    }
}

using System.Diagnostics;
using Atheriz.Core.Utils;

namespace Atheriz.Core.Concurrency;

/// <summary>
/// Bounded FIFO queue with fixed workers and temporary workers for sustained load.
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
    // The queue monitor protects slots, active callbacks and their ids.
    private int _busy;
    private int _capacity;
    private long _nextTaskId;
    // A callback can request shutdown even after resuming on a CLR thread.
    private readonly AsyncLocal<long> _currentTaskId = new();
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

        if (!IsValidWatchdogInterval(interval.TotalSeconds))
            throw new ArgumentOutOfRangeException(nameof(watchdogInterval), interval, "The watchdog period must be between 1 and 4294967294 milliseconds.");

        int fixedCount = Math.Max(1, _maxThreads - 1);
        _capacity = fixedCount;
        _fixedThreads.EnsureCapacity(fixedCount);
        try
        {
            for (int i = 0; i < fixedCount; i++)
            {
                var worker = new Thread(WorkLoop) { IsBackground = true, Name = $"AtherizWorker-{i}" };
                worker.UnsafeStart();
                _fixedThreads.Add(worker);
            }
            // Timer captures the creator's execution context by default.
            using var suppression = ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow();
            _watchdogTimer = new Timer(WatchdogTick, null, interval, interval);
        }
        catch
        {
            Stop();
            throw;
        }
    }

    internal static bool IsValidWatchdogInterval(double seconds) =>
        seconds is >= 0.001 and <= (uint.MaxValue - 1) / 1000d;

    // Relief idle bound: a relief worker with no work exits after this long.
    private static readonly TimeSpan ReliefIdleTimeout = TimeSpan.FromMilliseconds(500);

    private TaskCompletionSource? _drained;
    private int _delays;
    private bool _pauseTicks;

    internal void PauseTicks(bool paused)
    {
        lock (_queueLock) _pauseTicks = paused;
    }

    // Async ticks must relinquish their worker as soon as they yield. The ticker
    // can retry an expired invocation even when the original never completes.
    private int _asyncTicks;

    internal bool AddTick(Func<Task> callback, string name) =>
        AddInternal((Action)(() => TrackTick(callback())), name, tick: true);

    private void TrackTick(Task task)
    {
        if (task.IsCompleted) return;
        lock (_queueLock) _asyncTicks++;
        _ = task.ContinueWith(_ =>
        {
            lock (_queueLock)
            {
                _asyncTicks--;
                SignalDrain();
            }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void SignalDrain()
    {
        if (_drained is not { } drained || _currentTasks.Count != 0 || _queue.Count != 0 || _asyncTicks != 0) return;
        _drained = null;
        if (_delays == 0) drained.TrySetResult();
        else drained.TrySetException(new InvalidOperationException("Delayed game work is pending."));
    }

    internal Task DrainAsync()
    {
        lock (_queueLock)
        {
            if (_delays != 0) throw new InvalidOperationException("Delayed game work is pending.");
            if (_queue.Count == 0 && _currentTasks.Count == 0 && _asyncTicks == 0) return Task.CompletedTask;
            _drained ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            return _drained.Task;
        }
    }

    public int MaxThreads => _maxThreads;
    /// <summary>All active callbacks, including delayed work and tasks that released their slots.</summary>
    public int Busy { get { lock (_queueLock) return _currentTasks.Count; } }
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

    private long RegisterTask(string name)
    {
        long id = ++_nextTaskId;
        _currentTasks.Add(id, (name, GameClock.MonotonicSeconds()));
        return id;
    }

    // Reserve a slot at dequeue. An awaiting callback keeps its slot, even
    // though the thread that started it can pick up another available slot.
    private bool TryTakeWork(bool relief, out WorkItem item, out long id)
    {
        lock (_queueLock)
        {
            while (true)
            {
                if (_busy < _capacity && _queue.TryDequeue(out item))
                {
                    if (_stopped && _queue.Count == 0) Monitor.PulseAll(_queueLock);
                    _busy++;
                    id = RegisterTask(item.Name);
                    return true;
                }
                if (_stopped && _queue.Count == 0) break;
                if (relief && _queue.Count == 0)
                {
                    if (!Monitor.Wait(_queueLock, ReliefIdleTimeout) && _queue.Count == 0 && _busy < _capacity)
                        break;
                }
                else Monitor.Wait(_queueLock);
            }
            if (relief) _capacity--;
            item = default;
            id = 0;
            return false;
        }
    }

    private void WorkLoop(object? arg)
    {
        bool relief = arg is true;
        try
        {
            while (TryTakeWork(relief, out var item, out long id))
                _ = ExecuteAsync(item, id, ownsSlot: true);
        }
        finally
        {
            if (relief)
            {
                lock (_lock) _reliefThreads.Remove(Thread.CurrentThread);
            }
        }
    }

    private static readonly TimeSpan SlotTimeout = TimeSpan.FromSeconds(30);

    private void ReleaseSlot()
    {
        _busy--;
        if (_queue.Count > 0) Monitor.Pulse(_queueLock);
        else if (_capacity > _fixedThreads.Count) Monitor.PulseAll(_queueLock);
    }

    private async Task ExecuteAsync(WorkItem item, long id, bool ownsSlot)
    {
        try
        {
            _currentTaskId.Value = id;
            var task = InvokeAsync(item);
            if (ownsSlot && !task.IsCompleted)
            {
                try { await task.WaitAsync(SlotTimeout).ConfigureAwait(false); }
                catch (TimeoutException)
                {
                    // Keep tracking the callback through completion for Busy and Stop.
                    lock (_queueLock) ReleaseSlot();
                    ownsSlot = false;
                    AtherizLogger.LogError($"Work item {item.Name} exceeded {SlotTimeout.TotalSeconds}s without completing; worker slot released.");
                    await task.ConfigureAwait(false);
                }
            }
            else await task.ConfigureAwait(false);
        }
        finally
        {
            lock (_queueLock)
            {
                if (ownsSlot) ReleaseSlot();
                _currentTasks.Remove(id);
                SignalDrain();
                if (_stopped && _currentTasks.Count == 0) Monitor.PulseAll(_queueLock);
            }
        }
    }

    // The async method boundary restores the worker's execution context even
    // when a synchronous callback changes AsyncLocal values before returning.
    private static async Task InvokeAsync(WorkItem item)
    {
        Task? task = null;
        try
        {
            task = item.Run();
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (task?.IsCanceled == true) { }
        catch (Exception ex) { LogFailure(task?.Exception ?? ex); }
    }

    private static void LogFailure(Exception error)
    {
        try { AtherizLogger.LogError(error.ToString()); }
        catch { Console.Error.WriteLine(error); }
    }

    /// <summary>Spawns a relief worker if the pool is saturated and cooldown elapsed. Public so hosts can prod relief.</summary>
    public void MaybeSpawnReliefWorker()
    {
        lock (_lock)
        {
            lock (_queueLock)
            {
                if (_queue.Count > 0) StartReliefIfNeeded();
            }
        }
    }

    // Caller holds both locks and has observed queued work.
    private void StartReliefIfNeeded()
    {
        int count = _reliefThreads.Count;
        if (_stopped || count >= _reliefLimit || _busy < _capacity) return;

        long now = Stopwatch.GetTimestamp();
        if (_lastReliefSpawnTicks != 0 &&
            Stopwatch.GetElapsedTime(_lastReliefSpawnTicks, now).TotalSeconds < ReliefSpawnCooldownSeconds)
            return;

        try
        {
            _reliefThreads.EnsureCapacity(count + 1);
            var thread = new Thread(WorkLoop) { IsBackground = true, Name = $"AtherizRelief-{count + 1}" };
            thread.UnsafeStart(true);
            _reliefThreads.Add(thread);
            _capacity++;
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
            int capacity;
            lock (_lock)
            lock (_queueLock)
            {
                if (_stopped) return;
                busy = _busy;
                capacity = _capacity;
                int limit = _queueLimit;
                qsize = _queue.Count;
                if (qsize == 0 || (busy < capacity && (limit == 0 || qsize < limit)))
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
            LogStarvation(qsize, busy, capacity, saturatedFor, snapshot);
        }
        finally { Interlocked.Exchange(ref _watchdogRunning, 0); }
    }

    private static void LogStarvation(int qsize, int busy, int capacity, double duration, Dictionary<long, (string Name, double Started)> tasks)
    {
        var now = GameClock.MonotonicSeconds();
        var detail = string.Join(", ", tasks.OrderBy(kv => kv.Key).Select(kv => $"{kv.Value.Name} running {now - kv.Value.Started:F1}s"));
        var msg = $"[AsyncThreadPool] starvation suspected: {qsize} task(s) queued, {busy}/{capacity} workers busy for {duration:F1}s; running: [{detail}]";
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
    /// <summary>Passes the supplied token to the callback when a worker starts it.</summary>
    public virtual bool AddTask(Func<CancellationToken, Task> work, string? name = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        return AddInternal(() => work(ct), name ?? work.Method.Name ?? "work");
    }

    // Bind arguments once at submission. Keep the returned task so all overloads
    // share the same completion, cancellation and fault handling.
    private static Delegate BindDelegate(Delegate del, object?[] args)
    {
        ArgumentNullException.ThrowIfNull(del);
        return (del, args) switch
        {
            (Action or Func<Task>, []) => del,
            (Action<object?> action, [var arg]) => (Action)(() => action(arg)),
            (Func<object?, Task> func, [var arg]) => (Func<Task>)(() => func(arg)),
            _ => throw new ArgumentException("Bind arguments into an Action or Func<Task> closure.", nameof(del))
        };
    }

    /// <summary>Queues a delegate with zero arguments or one object argument.</summary>
    public virtual bool AddTask(Delegate del, params object?[] args) =>
        AddInternal(BindDelegate(del, args), del.Method.Name);

    /// <summary>Invokes a delegate immediately and logs any asynchronous failure.</summary>
    public virtual void Run(Delegate del, params object?[] args)
    {
        try { _ = InvokeAsync(new(BindDelegate(del, args), del.Method.Name)); }
        catch (Exception ex) { LogFailure(ex); }
    }

    /// <summary>Invokes an action immediately and logs any failure.</summary>
    public virtual void Run(Action action)
    {
        try { action(); }
        catch (Exception ex) { LogFailure(ex); }
    }

    private bool AddInternal(Delegate callback, string name, bool tick = false)
    {
        ArgumentNullException.ThrowIfNull(callback);
        int limit;
        bool stopped;
        bool accepted;
        lock (_queueLock)
        {
            if (tick && _pauseTicks) return false;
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

    // A replacement global pool invalidates delays from the previous pool.
    private bool IsStalePool()
    {
        try
        {
            var cur = Globals.GlobalServices.TryGetPool();
            return cur is not null && !ReferenceEquals(cur, this);
        }
        catch { return false; }
    }

    /// <summary>Schedules a callback if this pool is still active when the delay expires.</summary>
    public void Delay(TimeSpan delay, Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        Schedule(delay, action);
    }

    /// <summary>Schedules async work if this pool is still active when the delay expires.</summary>
    public void Delay(TimeSpan delay, Func<Task> asyncFunc)
    {
        ArgumentNullException.ThrowIfNull(asyncFunc);
        Schedule(delay, asyncFunc);
    }

    private void Schedule(TimeSpan delay, Delegate callback)
    {
        using var suppression = ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow();
        var timer = Task.Delay(delay);
        lock (_queueLock) _delays++;
        _ = timer.ContinueWith(_ =>
        {
            try { DispatchDelayed(callback); }
            finally { lock (_queueLock) _delays--; }
        }, TaskScheduler.Default);
    }

    private void DispatchDelayed(Delegate callback)
    {
        if (IsStopped || IsStalePool()) return;
        try
        {
            if (callback is Action action ? AddTask(action) : AddTask((Func<Task>)callback)) return;
            // A full queue must not lose alarms or disconnects. Register the fallback
            // under the shutdown lock before invoking any game code.
            long id;
            var item = new WorkItem(callback, callback.Method.Name);
            lock (_queueLock)
            {
                if (_stopped) return;
                id = RegisterTask(item.Name);
            }
            _ = ExecuteAsync(item, id, ownsSlot: false);
        }
        catch (Exception ex) { LogFailure(ex); }
    }

    public void Delay(double seconds, Action action) => Delay(TimeSpan.FromSeconds(seconds), action);
    public void Delay(double seconds, Func<Task> asyncFunc) => Delay(TimeSpan.FromSeconds(seconds), asyncFunc);

    /// <summary>Stops accepting work. Only callers outside this pool wait for completion.</summary>
    public void Stop(bool wait = true, TimeSpan? timeout = null)
    {
        // A child task can inherit the id and outlive the callback that started it.
        if (wait && _currentTaskId.Value is not 0)
        {
            lock (_queueLock) wait = !_currentTasks.ContainsKey(_currentTaskId.Value);
        }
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
            var remaining = budget - Stopwatch.GetElapsedTime(started);
            if (!worker.Join(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero))
                AtherizLogger.LogError($"Thread {worker.Name} did not stop within {budget.TotalSeconds}s");
        }
        if (!wait) return;
        int outstanding;
        lock (_queueLock)
        {
            while (_currentTasks.Count > 0)
            {
                var remaining = budget - Stopwatch.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero || !Monitor.Wait(_queueLock, remaining)) break;
            }
            outstanding = _currentTasks.Count;
        }
        if (outstanding > 0)
            AtherizLogger.LogError($"{outstanding} active callbacks did not finish within {budget.TotalSeconds}s");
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

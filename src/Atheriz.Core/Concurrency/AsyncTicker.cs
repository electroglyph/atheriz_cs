namespace Atheriz.Core.Concurrency;

/// <summary>
/// Each interval has a slot that fires all coros every interval seconds.
/// Pending dedup prevents overlapping ticks.
/// </summary>
public sealed class AsyncTicker
{
    private readonly Lock _lock = new();
    private readonly Dictionary<double, TimeSlot> _slots = new();
    private readonly AsyncThreadPool _pool;

    public AsyncTicker(AsyncThreadPool pool)
    {
        _pool = pool ?? throw new ArgumentNullException(nameof(pool));
    }

    /// <summary>For tests that don't care about pool, create own internal pool.</summary>
    public AsyncTicker() : this(new AsyncThreadPool()) { }

    public IReadOnlyDictionary<double, TimeSlot> Slots
    {
        get { lock (_lock) return new Dictionary<double, TimeSlot>(_slots); }
    }

    // For tests: direct accessor like Python dict
    public TimeSlot? GetSlot(double interval)
    {
        lock (_lock) { _slots.TryGetValue(QuantizeKey(TimeSpan.FromSeconds(interval)), out var s); return s; }
    }
    public bool TryGetSlot(double interval, out TimeSlot? slot)
    {
        lock (_lock) return _slots.TryGetValue(QuantizeKey(TimeSpan.FromSeconds(interval)), out slot);
    }

    public void AddCoro(Func<Task> coro, double interval) => AddCoro(coro, TimeSpan.FromSeconds(interval));
    public void AddCoro(Action coro, double interval) => AddCoro(coro, TimeSpan.FromSeconds(interval));
    public void AddCoro(Func<CancellationToken, Task> coro, double interval) => AddCoro(coro, TimeSpan.FromSeconds(interval));
    public void AddCoro(Func<CancellationToken, Task> coro, TimeSpan interval) => AddCore(coro, interval);

    // Slot keys are millisecond-quantized so float dust (0.1+0.2 vs 0.3) maps
    // to one slot instead of fragmenting into two.
    private static double QuantizeKey(TimeSpan interval) => Math.Round(interval.TotalSeconds, 3);

    // Slot lookup-or-create core (call with _lock held).
    private TimeSlot GetOrCreateSlot(TimeSpan interval)
    {
        double key = QuantizeKey(interval);
        if (!_slots.TryGetValue(key, out var slot))
        {
            slot = new TimeSlot(interval, _pool);
            _slots[key] = slot;
        }
        return slot;
    }

    // Add/remove cores over Delegate (a parameter type here, not reflection):
    // the typed overloads below forward in one line, preserving overload
    // resolution and running semantics.
    private void AddCore(Delegate coro, TimeSpan interval)
    {
        if (interval <= TimeSpan.Zero) interval = TimeSpan.FromSeconds(1);
        lock (_lock)
        {
            var slot = GetOrCreateSlot(interval);
            slot.AddCoro(coro);
            slot.Start();
        }
    }

    private void RemoveCore(Delegate coro, TimeSpan interval)
    {
        if (interval <= TimeSpan.Zero) interval = TimeSpan.FromSeconds(1);
        double key = QuantizeKey(interval);
        lock (_lock)
        {
            if (_slots.TryGetValue(key, out var slot))
                slot.RemoveCoro(coro);
        }
    }

    public void AddCoro(Func<Task> coro, TimeSpan interval) => AddCore(coro, interval);

    public void AddCoro(Action coro, TimeSpan interval) => AddCore(coro, interval);

    public void RemoveCoro(Func<Task> coro, double interval) => RemoveCoro(coro, TimeSpan.FromSeconds(interval));
    public void RemoveCoro(Action coro, double interval) => RemoveCoro(coro, TimeSpan.FromSeconds(interval));

    public void RemoveCoro(Func<Task> coro, TimeSpan interval) => RemoveCore(coro, interval);

    public void RemoveCoro(Action coro, TimeSpan interval) => RemoveCore(coro, interval);

    public void RemoveCoro(Func<CancellationToken, Task> coro, double interval) => RemoveCoro(coro, TimeSpan.FromSeconds(interval));

    public void RemoveCoro(Func<CancellationToken, Task> coro, TimeSpan interval) => RemoveCore(coro, interval);

    public void Clear() => StopSlots(clear: true);

    public void Stop() => StopSlots(clear: false);

    private void StopSlots(bool clear)
    {
        AtherizLogger.LogInformation("at AsyncTicker.stop() ...");
        List<TimeSlot> copy;
        lock (_lock)
        {
            copy = [.. _slots.Values];
            if (clear) _slots.Clear();
        }
        foreach (var s in copy)
        {
            try { s.Stop(); } catch (Exception ex) { AtherizLogger.LogError($"Error stopping ticker slot {s.Interval}:\n{ex}"); }
        }
    }

    public class TimeSlot
    {
        private readonly Lock _lock = new();
        private readonly TimeSpan _interval;
        private readonly AsyncThreadPool _pool;
        private readonly HashSet<Delegate> _coros = new();
        // Pending holds are timestamped (monotonic seconds at hold time): a
        // never-completing async coro used to pin its delegate here forever,
        // silencing that coro on every later tick with no evidence. Holds
        // older than PendingHoldTimeout are force-released with a loud warn.
        private readonly record struct PendingTick(long Batch, double Started);
        private readonly Dictionary<Delegate, PendingTick> _pending = [];
        private long _batch;
        private bool _running;
        private Task? _future;
        private CancellationTokenSource? _cts;

        /// <summary>
        /// Maximum age of a pending hold before it is force-released with a
        /// warn so the slot can tick the coro again. Settable for tests.
        /// </summary>
        public TimeSpan PendingHoldTimeout { get; set; } = TimeSpan.FromMinutes(5);

        // Python parity: slot.coros set and slot.running
        public IReadOnlySet<Delegate> Coros { get { lock (_lock) return new HashSet<Delegate>(_coros); } }
        public HashSet<Delegate> CorosSnapshot { get { lock (_lock) return new HashSet<Delegate>(_coros); } }
        public bool running { get { lock (_lock) return _running; } }

        public TimeSlot(TimeSpan interval, AsyncThreadPool pool)
        {
            _interval = interval;
            _pool = pool;
        }

        public TimeSpan Interval => _interval;

        public void AddCoro(Func<Task> coro) => AddCoro((Delegate)coro);
        public void AddCoro(Action coro) => AddCoro((Delegate)coro);
        public void AddCoro(Func<CancellationToken, Task> coro) => AddCoro((Delegate)coro);
        public void AddCoro(Delegate coro) { lock (_lock) _coros.Add(coro); }
        public bool ContainsCoro(Delegate coro) { lock (_lock) return _coros.Contains(coro); }

        public void RemoveCoro(Func<Task> coro) => RemoveCoro((Delegate)coro);

        public void RemoveCoro(Action coro) => RemoveCoro((Delegate)coro);

        public void RemoveCoro(Func<CancellationToken, Task> coro) => RemoveCoro((Delegate)coro);
        public void RemoveCoro(Delegate coro)
        {
            lock (_lock)
            {
                _coros.Remove(coro);
                _pending.Remove(coro);
                if (_coros.Count == 0) StopInternal();
            }
        }

        public virtual void Stop()
        {
            lock (_lock) StopInternal();
        }

        private void StopInternal()
        {
            _running = false;
            var cts = _cts;
            _cts = null;
            _future = null;
            _pending.Clear();
            if (cts is not null) _ = CancelAndDisposeAsync(cts);
        }

        // CancelAsync marks the token immediately and runs game callbacks outside the slot lock.
        private static async Task CancelAndDisposeAsync(CancellationTokenSource source)
        {
            using (source)
            {
                try { await source.CancelAsync().ConfigureAwait(false); }
                catch (Exception ex) { AtherizLogger.LogError($"Error canceling ticker callbacks: {ex}"); }
            }
        }

        private void Release(Delegate coro, PendingTick tick)
        {
            lock (_lock)
            {
                if (_pending.TryGetValue(coro, out var current) && current == tick)
                    _pending.Remove(coro);
            }
        }

        // Force-release pending holds older than PendingHoldTimeout (call
        // with _lock held). Returns the evicted coro names for the warn,
        // which the caller emits after releasing the lock.
        private List<string> EvictStalePendingLocked()
        {
            List<Delegate>? staleKeys = null;
            List<string> stale = [];
            if (_pending.Count == 0) return stale;
            double limit = PendingHoldTimeout.TotalSeconds;
            if (!(limit > 0)) return stale;
            double now = Atheriz.Core.Utils.GameClock.MonotonicSeconds();
            foreach (var kv in _pending)
            {
                if (now - kv.Value.Started < limit) continue;
                (staleKeys ??= []).Add(kv.Key);
                stale.Add(kv.Key.Method.Name);
            }
            if (staleKeys is not null)
                foreach (var key in staleKeys) _pending.Remove(key);
            return stale;
        }

        private async Task TickOnceAsync(Delegate coro, PendingTick tick, CancellationToken token)
        {
            lock (_lock)
            {
                if (!_pending.TryGetValue(coro, out var current) || current != tick) return;
            }

            Task? callback = null;
            try
            {
                switch (coro)
                {
                    case Action action:
                        action();
                        return;
                    case Func<Task> asyncFunc:
                        callback = asyncFunc();
                        break;
                    case Func<CancellationToken, Task> cancelFunc:
                        callback = cancelFunc(token);
                        break;
                    default:
                        return;
                }
                await callback.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (callback?.IsCanceled == true || token.IsCancellationRequested) { }
            catch (Exception ex) { AtherizLogger.LogError((callback?.Exception ?? ex).ToString()); }
            finally { Release(coro, tick); }
        }

        private async Task TimerAsync(CancellationToken ct)
        {
            double intervalSeconds = _interval.TotalSeconds;
            double nextTick = Atheriz.Core.Utils.GameClock.MonotonicSeconds() + intervalSeconds;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    double delaySeconds = nextTick - Atheriz.Core.Utils.GameClock.MonotonicSeconds();
                    TimeSpan delay = TimeSpan.FromSeconds(delaySeconds);
                    if (delay > TimeSpan.Zero)
                    {
                        try { await Task.Delay(delay, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; } catch (ObjectDisposedException) { break; }
                    }
                    else if (delay < -_interval)
                    {
                        nextTick = Atheriz.Core.Utils.GameClock.MonotonicSeconds();
                    }
                    List<Delegate> batch;
                    List<string> stale;
                    PendingTick tick;
                    lock (_lock)
                    {
                        if (ct.IsCancellationRequested) break;
                        stale = EvictStalePendingLocked();
                        batch = _coros.Where(c => !_pending.ContainsKey(c)).ToList();
                        tick = new(++_batch, Atheriz.Core.Utils.GameClock.MonotonicSeconds());
                        foreach (var c in batch) _pending[c] = tick;
                    }
                    foreach (var name in stale)
                        AtherizLogger.LogWarning($"[AsyncTicker] Pending hold expired; released '{name}' so its slot can tick again.");
                    foreach (var c in batch)
                    {
                        if (ct.IsCancellationRequested) break;
                        // The worker starts the callback. Its async completion owns the pending entry.
                        if (!_pool.AddTask(() => { _ = TickOnceAsync(c, tick, ct); }, c.Method.Name))
                            Release(c, tick);
                    }
                    nextTick += intervalSeconds;
                }
            }
            catch (OperationCanceledException) { }
            // Any other loop fault would kill the timer with the evidence
            // trapped in an unobserved task: log it where it happens.
            catch (Exception ex) { try { Console.Error.WriteLine(ex.ToString()); } catch { } }
        }

        public void Start()
        {
            lock (_lock)
            {
                if (_running) return;
                _running = true;
                _cts = new CancellationTokenSource();
                var token = _cts.Token;
                try { _future = Task.Run(() => TimerAsync(token), token); }
                catch { _running = false; try { _cts.Dispose(); } catch (ObjectDisposedException) { } _cts = null; throw; }
                // A canceled task means the loop never ran: do not report a
                // running ticker whose timer is already dead.
                if (_future is { IsCanceled: true }) { _running = false; try { _cts.Dispose(); } catch (ObjectDisposedException) { } _cts = null; }
            }
        }

        // For tests / introspection
        public int CoroCount { get { lock (_lock) return _coros.Count; } }
        public int PendingCount { get { lock (_lock) return _pending.Count; } }
        public bool Running { get { lock (_lock) return _running; } }
    }
}

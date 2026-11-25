namespace Atheriz.Core.Objects;

// Hook registry extracted from GameObject: owns the funcName -> ordered
// binding-list map plus the dispatch snapshot. No locking of its own — the
// owning GameObject holds its read/write lock around every call.
internal sealed class HookRegistry
{
    // Insertion-ordered per hook: dispatch runs hooks in install order.
    // Same-delegate installs dedupe by Delegate equality (target + method).
    private readonly Dictionary<string, List<HookBinding>> _entries = [];

    public void Add(string funcName, HookBinding hook)
    {
        if (!_entries.TryGetValue(funcName, out var list))
        {
            list = [];
            _entries[funcName] = list;
        }
        foreach (var existing in list)
            if (existing.Hook == hook.Hook) return;
        list.Add(hook);
    }

    public bool Has(string funcName) => _entries.TryGetValue(funcName, out var s) && s.Count > 0;

    // Dispatch snapshot: null when absent or empty (caller runs the original).
    public List<HookBinding>? TrySnapshot(string funcName)
        => _entries.TryGetValue(funcName, out var list) && list.Count > 0
            ? new List<HookBinding>(list)
            : null;

    public void Clear() => _entries.Clear();

    internal Dictionary<string, List<HookBinding>> Raw => _entries;
}

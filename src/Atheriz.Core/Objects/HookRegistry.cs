namespace Atheriz.Core.Objects;

// Hook registry extracted from GameObject: owns the funcName -> ordered
// binding-list map plus the dispatch snapshot. No locking of its own — the
// owning GameObject holds its read/write lock around every call.
internal sealed class HookRegistry
{
    // Insertion-ordered per hook: dispatch runs hooks in install order.
    // Same-delegate installs dedupe by Delegate equality (target + method).
    private readonly Dictionary<string, List<HookBinding>> _entries = [];

    internal sealed class Dispatch(bool hasResult, HookBinding[] replacements, HookBinding[] before, HookBinding[] after)
    {
        public bool HasResult => hasResult;
        public ReadOnlySpan<HookBinding> Replacements => replacements;
        public ReadOnlySpan<HookBinding> Before => before;
        public ReadOnlySpan<HookBinding> After => after;
    }

    private readonly Dictionary<string, Dispatch> _dispatch = [];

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
        UpdateDispatch(funcName, list);
    }

    public bool Has(string funcName) => _entries.TryGetValue(funcName, out var s) && s.Count > 0;

    public Dispatch? TrySnapshot(string funcName) => _dispatch.GetValueOrDefault(funcName);

    public void RemoveTarget(string funcName, Script script)
    {
        if (!_entries.TryGetValue(funcName, out var list)) return;
        if (list.RemoveAll(binding => ReferenceEquals(binding.Hook?.Target, script)) == 0) return;

        if (list.Count == 0)
        {
            _entries.Remove(funcName);
            _dispatch.Remove(funcName);
        }
        else UpdateDispatch(funcName, list);
    }

    private void UpdateDispatch(string funcName, List<HookBinding> list)
    {
        List<HookBinding> replacements = [];
        List<HookBinding> before = [];
        List<HookBinding> after = [];
        foreach (var binding in list)
        {
            var kind = binding.Kind;
            if ((kind & HookKind.Replace) != 0) replacements.Add(binding);
            if ((kind & HookKind.Before) != 0) before.Add(binding);
            if ((kind & HookKind.After) != 0) after.Add(binding);
        }
        _dispatch[funcName] = new(HookNameExtensions.TryParseName(funcName)?.HasResult() ?? true, replacements.ToArray(), before.ToArray(), after.ToArray());
    }

    public void Clear()
    {
        _entries.Clear();
        _dispatch.Clear();
    }
}

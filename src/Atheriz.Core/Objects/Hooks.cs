namespace Atheriz.Core.Objects;

[AttributeUsage(AttributeTargets.Method)]
public sealed class BeforeAttribute(string? site = null) : Attribute
{
    public string? Site { get; } = site;
}

[AttributeUsage(AttributeTargets.Method)]
public sealed class AfterAttribute(string? site = null) : Attribute
{
    public string? Site { get; } = site;
}

[AttributeUsage(AttributeTargets.Method)]
public sealed class ReplaceAttribute(string? site = null) : Attribute
{
    public string? Site { get; } = site;
}

public partial class GameObject
{
    /// <summary>Runs the original operation with the handlers installed on this object.</summary>
    public T Hookable<T>(HookName hookName, Func<T> original, params object?[] args)
        => Hookable(hookName.Name(), original, args);

    public T Hookable<T>(string funcName, Func<T> original, params object?[] args)
    {
        HookRegistry.Dispatch? dispatch;
        _lock.EnterReadLock();
        try { dispatch = _hookRegistry.TrySnapshot(HookNameExtensions.CanonicalName(funcName)); }
        finally { _lock.ExitReadLock(); }
        if (dispatch is null) return original();

        foreach (var replacement in dispatch.Replacements)
        {
            if (!replacement.AcceptsArgCount(args.Length)) continue;
            var value = replacement.Invoke(args);
            return replacement.ReturnsVoid ? default! : (T)value!;
        }

        foreach (var h in dispatch.Before)
        {
            if (h.AcceptsArgCount(args.Length)) h.Invoke(args);
        }

        var result = original();

        foreach (var h in dispatch.After)
        {
            object? value;
            if (dispatch.HasResult && h.AcceptsArgCount(args.Length + 1))
                value = h.Invoke([.. args, result]);
            else if (h.AcceptsArgCount(args.Length))
                value = h.Invoke(args);
            else
                continue;

            if (!h.ReturnsVoid && (value is T || value is null && default(T) is null))
                result = (T)value!;
        }
        // Hooks present but none marked before/after/replace: silently run original
        // (adaptation — Python raised ValueError; aborting here would break game code).
        return result;
    }
}

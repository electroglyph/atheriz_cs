using System.Linq;

namespace Atheriz.Core.Objects;

[AttributeUsage(AttributeTargets.Method)]
public sealed class BeforeAttribute : Attribute { }

[AttributeUsage(AttributeTargets.Method)]
public sealed class AfterAttribute : Attribute { }

[AttributeUsage(AttributeTargets.Method)]
public sealed class ReplaceAttribute : Attribute { }

public partial class GameObject
{
    /// <summary>
    /// Hookable wrapper: advisory before (ignore return), replace (first only), after (can mutate result).
    /// Mirrors <c>base_obj.hookable</c> semantics where before cannot abort.
    /// Subclass At* overrides must call base (or route through Hookable) to
    /// keep installed script hooks firing; an override that replaces the body
    /// drops them.
    /// Hooks run through generated, statically typed invokers (no DynamicInvoke):
    /// before/replace arg-count mismatches are skipped with a warning and after
    /// hooks fall back from args+result to args-only, so call sites keep their
    /// fallback behavior; genuine hook errors propagate unwrapped.
    /// </summary>
    /// <summary>
    /// Typed dispatch: enum member instead of the hook-name string. The
    /// string overload stays for custom (game-defined) hooks.
    /// </summary>
    public T Hookable<T>(HookName hookName, Func<T> original, params object?[] args)
        => Hookable(hookName.Name(), original, args);

    public T Hookable<T>(string funcName, Func<T> original, params object?[] args)
    {
        HookRegistry.Dispatch? dispatch;
        _lock.EnterReadLock();
        try { dispatch = _hookRegistry.TrySnapshot(funcName); }
        finally { _lock.ExitReadLock(); }
        if (dispatch is null) return original();

        if (dispatch.FirstReplacement is { } replacement && replacement.AcceptsArgCount(args.Length))
            return (T)replacement.Invoke(args)!;

        foreach (var h in dispatch.Before)
        {
            if (h.AcceptsArgCount(args.Length)) h.Invoke(args);
            else
            {
                var mismatch = new TargetParameterCountException();
                AtherizLogger.LogWarning($"Skipped GameObject.Hookable before-hook with mismatched signature: {mismatch.Message}", "GameObject");
            }
        }

        var result = original();

        foreach (var h in dispatch.After)
        {
            // after hooks: args+result first, then args-only (faithful to
            // Python where after hook receives same args, not extra result).
            // The branch reads the binding's explicit arity — no exception probing:
            // throwing after-hook propagates instead of nulling the result,
            // and only an arity miss on both shapes falls through to the
            // original result.
            object? newResult = null;
            bool invoked = false;
            if (h.AcceptsArgCount(args.Length + 1))
            {
                newResult = h.Invoke(args.Append((object?)result).ToArray());
                invoked = true;
            }
            else if (h.AcceptsArgCount(args.Length))
            {
                newResult = h.Invoke(args);
                invoked = true;
            }
            // an after-hook replaces the result unconditionally, including with
            // null for reference types. The ! covers the generic null case
            // the compiler cannot see: newResult is null and default(T) is
            // null means the null assignment is intended.
            if (!invoked) continue;
            if (newResult is T t) { result = t; continue; }
            if (newResult is null && default(T) is null) { result = default!; continue; }
        }
        // Hooks present but none marked before/after/replace: silently run original
        // (adaptation — Python raised ValueError; aborting here would break game code).
        return result;
    }
}

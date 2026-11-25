namespace Atheriz.Core.Objects;

// Typed hook dispatch: every engine hook has an enum member whose Name() is
// the exact runtime hook string (the HookNames constant). Dispatch and attach
// sites take HookName, so a typo is a compile error instead of a silently
// skipped hook; the string overloads stay for custom (game-defined) hooks.
// Attach-time arg-count check (InstallHook) uses DispatchArgCounts: the exact
// argument counts each hook's dispatch sites pass today.
//
// The enum plus the Name/TryParseName/DispatchArgCounts map are generated at
// compile time by Atheriz.HookGen from the HookNames constants (the single
// source of truth), so the three spellings cannot drift; only the
// attach-time check below is hand-written logic.
internal static partial class HookNameExtensions
{
    // Attach-time arg-count check using the explicit required/total counts carried
    // by each HookBinding. Before/replace hooks run with the dispatch args; after
    // hooks also run with args+result, and unmarked bindings can land in either
    // list, so those accept one extra parameter.
    internal static bool AcceptsHookArgs(this HookName name, HookBinding hook)
    {
        bool afterStyle = hook.Kind == HookKind.None || (hook.Kind & HookKind.After) != 0;
        foreach (var n in name.DispatchArgCounts())
        {
            if (hook.RequiredCount <= n && n <= hook.ParameterCount) return true;
            if (afterStyle && hook.RequiredCount <= n + 1 && n + 1 <= hook.ParameterCount) return true;
        }
        return false;
    }
}

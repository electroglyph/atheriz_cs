using Atheriz.Hooks;

namespace Atheriz.Core.Objects;

internal static partial class HookNameExtensions
{
    private static readonly Dictionary<HookName, HookSignature<Type>[]> Contracts =
        Enum.GetValues<HookName>().ToDictionary(name => name, name => name.Signatures());

    internal static string CanonicalName(string name) => TryParseName(name)?.Name() ?? name;

    internal static bool HasResult(this HookName name) => Contracts[name][0].HasResult;

    internal static bool AcceptsHookArgs(this HookName name, HookBinding hook)
    {
        return HookSignature<Type>.Accepts(Contracts[name], hook.Parameters,
            hook.RequiredCount, hook.ReturnType, hook.ReturnsVoid,
            hook.Kind.HasFlag(HookKind.Before) || hook.Kind == HookKind.None,
            hook.Kind.HasFlag(HookKind.After), hook.Kind.HasFlag(HookKind.Replace),
            static (source, target) => target.IsAssignableFrom(source));
    }
}

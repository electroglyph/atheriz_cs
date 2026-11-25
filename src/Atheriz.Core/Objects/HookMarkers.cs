namespace Atheriz.Core.Objects;

/// <summary>
/// Defines how a hook participates in dispatch. A hook may combine kinds.
/// </summary>
[Flags]
public enum HookKind
{
    None = 0,
    Before = 1,
    After = 2,
    Replace = 4,
}

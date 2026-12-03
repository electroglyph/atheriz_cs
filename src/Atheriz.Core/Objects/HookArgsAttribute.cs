namespace Atheriz.Core.Objects;

[AttributeUsage(AttributeTargets.Field)]
internal sealed class HookArgsAttribute(params Type[] signatures) : Attribute
{
    public Type[] Signatures { get; } = signatures;
}

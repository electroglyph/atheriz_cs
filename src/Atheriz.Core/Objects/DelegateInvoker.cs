namespace Atheriz.Core.Objects;

/// <summary>
/// Statically typed invocation for <see cref="Action"/> and <see cref="Func{TResult}"/> hooks.
/// Generated overloads validate argument counts and types without reflecting over delegate methods.
/// </summary>
public static partial class DelegateInvoker
{
    internal static T ReadArgument<T>(object?[] args, int index)
    {
        object? value = args[index];
        if (value is T typed) return typed;
        if (value is null && default(T) is null) return default!;
        throw new TargetParameterCountException();
    }

    public static object? Invoke(Delegate hook, object?[] args)
        => throw new NotSupportedException("Use a typed Action or Func overload when invoking a hook delegate.");
}

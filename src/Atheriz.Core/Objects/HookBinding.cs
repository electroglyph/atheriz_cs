using System.Reflection;

namespace Atheriz.Core.Objects;

/// <summary>
/// A delegate plus the explicit signature and dispatch metadata required to install it as a hook.
/// Generated script registrations and <see cref="DelegateInvoker"/> invoke the delegate without reflection.
/// </summary>
public sealed partial class HookBinding
{
    private HookBinding(
        string name,
        Delegate? hook,
        HookKind kind,
        int requiredCount,
        int parameterCount,
        object?[] defaults,
        Func<object?[], object?> invoker,
        string? displayName,
        string? failureMessage)
    {
        Name = name;
        Hook = hook;
        Kind = kind;
        RequiredCount = requiredCount;
        ParameterCount = parameterCount;
        _defaults = defaults;
        Invoker = invoker;
        DisplayName = displayName ?? hook?.ToString() ?? hook?.GetType().Name ?? string.Empty;
        FailureMessage = failureMessage;
    }

    private readonly object?[] _defaults;

    internal string Name { get; }
    internal Delegate? Hook { get; }
    internal HookKind Kind { get; }
    internal int RequiredCount { get; }
    internal int ParameterCount { get; }
    internal string DisplayName { get; }
    internal string? FailureMessage { get; }
    private Func<object?[], object?> Invoker { get; }

    internal bool AcceptsArgCount(int count) => count >= RequiredCount && count <= ParameterCount;

    internal object? Invoke(object?[] args)
    {
        if (args.Length < RequiredCount || args.Length > ParameterCount)
            throw new TargetParameterCountException();

        if (args.Length == ParameterCount) return Invoker(args);

        var filled = new object?[ParameterCount];
        Array.Copy(args, filled, args.Length);
        for (int i = args.Length; i < ParameterCount; i++) filled[i] = _defaults[i];
        return Invoker(filled);
    }

    internal static HookBinding Create(
        string name,
        Delegate hook,
        HookKind kind,
        int requiredCount,
        int parameterCount,
        object?[]? defaults,
        Func<object?[], object?> invoker,
        string? displayName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(hook);
        ArgumentNullException.ThrowIfNull(invoker);
        ArgumentOutOfRangeException.ThrowIfNegative(requiredCount);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(requiredCount, parameterCount);
        var normalizedDefaults = new object?[parameterCount];
        if (defaults is not null)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan(defaults.Length, parameterCount, nameof(defaults));
            Array.Copy(defaults, 0, normalizedDefaults, parameterCount - defaults.Length, defaults.Length);
        }
        return new HookBinding(name, hook, kind, requiredCount, parameterCount,
            normalizedDefaults, invoker, displayName, null);
    }

    /// <summary>
    /// Describes a marked hook whose signature cannot be represented by an Action or Func delegate.
    /// Script installation reports this binding and skips it.
    /// </summary>
    public static HookBinding Unbindable(
        string name,
        HookKind kind,
        int requiredCount,
        int parameterCount,
        string displayName,
        string failureMessage)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        ArgumentException.ThrowIfNullOrWhiteSpace(failureMessage);
        ArgumentOutOfRangeException.ThrowIfNegative(requiredCount);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(requiredCount, parameterCount);
        return new(name, null, kind, requiredCount, parameterCount, new object?[parameterCount],
            static _ => null, displayName, failureMessage);
    }

    internal static HookBinding FromDelegate(string name, Delegate hook)
    {
        ArgumentNullException.ThrowIfNull(hook);
        var method = hook.Method;
        var kind = HookKind.None;
        if (method.IsDefined(typeof(BeforeAttribute), true)) kind |= HookKind.Before;
        if (method.IsDefined(typeof(AfterAttribute), true)) kind |= HookKind.After;
        if (method.IsDefined(typeof(ReplaceAttribute), true)) kind |= HookKind.Replace;

        // Invoke the delegate itself to preserve bound receivers and multicast dispatch.
        var invoke = hook.GetType().GetMethod("Invoke")!;
        var parameters = invoke.GetParameters();
        var methodParameters = method.GetParameters();
        var offset = methodParameters.Length - parameters.Length;
        object?[] defaults = new object?[parameters.Length];
        int required = parameters.Length;
        while (required > 0)
        {
            int index = required - 1;
            var parameter = index + offset >= 0 ? methodParameters[index + offset] : parameters[index];
            if (!parameter.HasDefaultValue) break;
            defaults[index] = parameter.DefaultValue;
            required--;
        }
        return new(name, hook, kind, required, parameters.Length, defaults,
            args => invoke.Invoke(hook, BindingFlags.DoNotWrapExceptions, null, args, null), method.ToString(), null);
    }
}

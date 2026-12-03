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
        string? failureMessage, Type[] parameters, Type returnType)
    {
        Name = name;
        Hook = hook;
        Parameters = parameters;
        ReturnType = returnType;
        Kind = kind;
        RequiredCount = requiredCount;
        ParameterCount = parameterCount;
        _defaults = defaults;
        Invoker = invoker;
        DisplayName = displayName ?? hook?.ToString() ?? hook?.GetType().Name ?? string.Empty;
        FailureMessage = failureMessage;
    }

    private readonly object?[] _defaults;

    internal Type[] Parameters { get; }
    internal Type ReturnType { get; }
    internal bool ReturnsVoid => ReturnType == typeof(void);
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
        Type[] parameters, Type returnType,
        object?[]? defaults,
        Func<object?[], object?> invoker,
        string? displayName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(hook);
        ArgumentNullException.ThrowIfNull(invoker);
        int parameterCount = parameters.Length;
        ArgumentOutOfRangeException.ThrowIfNegative(requiredCount);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(requiredCount, parameterCount);
        var normalizedDefaults = new object?[parameterCount];
        if (defaults is not null)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan(defaults.Length, parameterCount, nameof(defaults));
            Array.Copy(defaults, 0, normalizedDefaults, parameterCount - defaults.Length, defaults.Length);
        }
        return new HookBinding(name, hook, kind, requiredCount, parameterCount,
            normalizedDefaults, invoker, displayName, null, parameters, returnType);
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
            static _ => null, displayName, failureMessage, [], typeof(void));
    }

    internal static HookBinding FromDelegate(string name, Delegate hook)
    {
        ArgumentNullException.ThrowIfNull(hook);
        var method = hook.Method;
        var kind = HookKind.None;
        string key = HookNameExtensions.CanonicalName(name);
        bool Matches(string? site) => site is null || HookNameExtensions.CanonicalName(site) == key;
        if (method.GetCustomAttribute<BeforeAttribute>(true) is { } before && Matches(before.Site)) kind |= HookKind.Before;
        if (method.GetCustomAttribute<AfterAttribute>(true) is { } after && Matches(after.Site)) kind |= HookKind.After;
        if (method.GetCustomAttribute<ReplaceAttribute>(true) is { } replace && Matches(replace.Site)) kind |= HookKind.Replace;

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
            args => invoke.Invoke(hook, BindingFlags.DoNotWrapExceptions, null, args, null), method.ToString(), null,
            [.. parameters.Select(p => p.ParameterType)], invoke.ReturnType);
    }
}

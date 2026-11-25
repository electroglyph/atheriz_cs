namespace Atheriz.Core.Plugins;

/// <summary>
/// Typed game registrations compiled into the game host. Startup calls this
/// directly; it never scans assemblies or constructs game types late-bound.
/// </summary>
public interface IGameBootstrap
{
    /// <summary>Validated base-to-replacement registrations keyed by their declared base type.</summary>
    IReadOnlyDictionary<Type, Type> Replacements { get; }

    /// <summary>Registers replacements and persisted game subtypes for this process.</summary>
    void Register();

    /// <summary>Constructs the game's world setup, or returns null to select the engine template.</summary>
    IGameSetup? CreateSetup();
}

/// <summary>
/// Shared validation and diagnostics for generated game bootstraps.
/// </summary>
public abstract class GameBootstrap : IGameBootstrap
{
    private readonly Dictionary<Type, Type> _replacements = new();
    private int _registeredCount;

    /// <inheritdoc />
    public IReadOnlyDictionary<Type, Type> Replacements => _replacements;

    /// <inheritdoc />
    public abstract IGameSetup? CreateSetup();

    /// <inheritdoc />
    public virtual void Register()
    {
        Persistence.PersistedTypes.ClearReplacements();
        _replacements.Clear();
        _registeredCount = 0;
    }

    protected bool RegisterReplacement(Type baseType, Type replacementType, string source, bool assemblyLevel = false)
    {
        ArgumentNullException.ThrowIfNull(baseType);
        ArgumentNullException.ThrowIfNull(replacementType);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);

        if (!baseType.IsAssignableFrom(replacementType))
        {
            var skipDetail = assemblyLevel ? "" : " (e.g. plugin vendored its own Atheriz.Core copy)";
            AtherizLogger.LogWarning(
                $"[PluginLoader] Skipping {replacementType.FullName} → {baseType.FullName} ({source}): replacement is not assignable to base and would never match live objects{skipDetail}.",
                "PluginLoader");
            return false;
        }

        // Assembly attributes are the fallback for a class-level declaration
        // of the same base type. Class registrations are applied first.
        if (assemblyLevel && _replacements.ContainsKey(baseType)) return false;

        _replacements[baseType] = replacementType;
        _registeredCount++;
        AtherizLogger.LogInformation(
            $"[PluginLoader] Injected {replacementType.Name} → {baseType.Name} ({source})",
            "PluginLoader");
        return true;
    }

    protected void CompleteRegistration(string assemblyName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assemblyName);
        if (_registeredCount == 0)
            AtherizLogger.LogInformation($"[PluginLoader] Loaded {assemblyName} — no [EntityReplacement] found (mirrors 'No CLASS_INJECTIONS').", "PluginLoader");
        else
            AtherizLogger.LogInformation($"[PluginLoader] Loaded {_registeredCount} replacement(s) from {assemblyName}.", "PluginLoader");
    }

    protected static IGameSetup? CreateUnavailableSetup(string typeName)
    {
        AtherizLogger.LogWarning(
            $"[PluginLoader] Game setup {typeName} has no public parameterless ctor; template setup will run.",
            "PluginLoader");
        return null;
    }

    protected static IGameSetup? CreateGameSetup<T>(string typeName, Func<T> factory)
        where T : class, IGameSetup
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(typeName);
        ArgumentNullException.ThrowIfNull(factory);
        try
        {
            var setup = factory();
            if (setup is null)
            {
                AtherizLogger.LogWarning(
                    $"[PluginLoader] Game setup {typeName} has no public parameterless ctor; template setup will run.",
                    "PluginLoader");
                return null;
            }

            AtherizLogger.LogInformation($"[PluginLoader] Game setup: {typeName}.", "PluginLoader");
            return setup;
        }
        catch (Exception ex)
        {
            AtherizLogger.LogWarning(
                $"[PluginLoader] Game setup {typeName} failed: {ex.Message}; template setup will run.",
                "PluginLoader");
            return null;
        }
    }
}

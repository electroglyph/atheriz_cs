using System.Reflection;
using System.Runtime.Loader;

namespace Atheriz.Core.Plugins;

// Collectible load context for one plugin assembly. Framework and engine
// assemblies unify with the already-loaded copies — returning null falls
// back to the default context, so a plugin-vendored second Atheriz.Core
// can never shadow the live one and silently miss replacements.
// Plugin-local managed deps, natives, and resources resolve from beside
// the plugin dll through the BCL AssemblyDependencyResolver (deps.json +
// directory probe), not a hand path combine.
internal sealed class GamePluginLoadContext : AssemblyLoadContext
{
    private readonly AssemblyDependencyResolver _resolver;
    private readonly bool _shareHostDependencies;

    public GamePluginLoadContext(string pluginPath, bool shareHostDependencies = false)
        : base($"game-{Guid.NewGuid():N}", isCollectible: true)
    {
        ArgumentException.ThrowIfNullOrEmpty(pluginPath);
        _shareHostDependencies = shareHostDependencies;
        // Resolver stays bound to the REAL path (its deps.json + probing
        // directory): the per-generation copy shares the directory but has
        // no deps.json of its own, so resolving through the copy's name
        // would lose plugin-local managed deps.
        _resolver = new AssemblyDependencyResolver(pluginPath);
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        if (assemblyName.Name is "Atheriz.Server" or "Atheriz.GameTemplate") return null;
        if (assemblyName.Name is not null && PluginReloader.IsExcludedAssembly($"{assemblyName.Name}.dll"))
            return null;
        if (_shareHostDependencies)
        {
            // The typed host already owns the original game and its dependencies.
            // Use those same types for live fields that hold native resources.
            try { return Default.LoadFromAssemblyName(assemblyName); }
            catch (FileNotFoundException) { }
            catch (FileLoadException) { }
        }
        string? path;
        try { path = _resolver.ResolveAssemblyToPath(assemblyName); }
        catch { return null; }
        if (path is null) return null;
        try { return LoadFromAssemblyPath(path); }
        catch (Exception ex) { AtherizLogger.LogError($"[PluginLoader] Dep resolve {assemblyName.Name}: {ex.Message}", "PluginLoader"); return null; }
    }

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
    {
        string? path;
        try { path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName); }
        catch { return IntPtr.Zero; }
        if (path is null) return IntPtr.Zero;
        try { return LoadUnmanagedDllFromPath(path); }
        catch { return IntPtr.Zero; }
    }
}

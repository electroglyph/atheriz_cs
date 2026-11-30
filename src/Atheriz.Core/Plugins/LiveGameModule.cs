using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace Atheriz.Core.Plugins;

internal static class LiveGameModule
{
    // Reload calls are serialized by PluginReloader. Each game library has an
    // independent generation, even when several projects share a game folder.
    private static readonly Dictionary<string, (Guid Id, GamePluginLoadContext Context, Assembly Assembly)> Loaded = new(PluginBuilder.PathComparer);

    internal static void LoadDroppedPlugins(AtherizSettings settings)
    {
        foreach (var path in PluginBuilder.FindDroppedPlugins(settings))
        {
            try { Apply(path, startupOnly: true); }
            catch (Exception ex) { AtherizLogger.LogError($"Could not load plugin {path}: {ex}"); }
        }
    }

    internal static bool Apply(string output, bool startupOnly = false)
    {
        var path = Path.GetFullPath(output);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var pe = new PEReader(input, PEStreamOptions.LeaveOpen);
        var metadata = pe.GetMetadataReader();
        var id = metadata.GetGuid(metadata.GetModuleDefinition().Mvid);
        if (Loaded.TryGetValue(path, out var previous) && previous.Id == id)
        {
            if (startupOnly) Register(ReadBootstrap(previous.Assembly), ReplacementTypes(previous.Assembly));
            return false;
        }
        var name = metadata.GetString(metadata.GetAssemblyDefinition().Name);
        var startup = AssemblyLoadContext.Default.Assemblies.FirstOrDefault(a => a.GetName().Name == name);
        if (previous.Context is null && startup?.ManifestModule.ModuleVersionId == id) return false;

        var context = new GamePluginLoadContext(path);
        try
        {
            input.Position = 0;
            var assembly = context.LoadFromStream(input);
            var bootstrap = ReadBootstrap(assembly);
            lock (StartStop.WorldLock)
            {
                var mappings = ReplacementTypes(assembly);
                if (startupOnly)
                {
                    Register(bootstrap, mappings);
                    Loaded[path] = (id, context, assembly);
                    previous.Context?.Unload();
                    return true;
                }
                var objects = ObjectRegistry.FilterBy(static _ => true);
                var replacements = new List<(GameObject Old, GameObject New)>();
                var sets = new HashSet<CmdSet>(ReferenceEqualityComparer.Instance)
                {
                    CommandRegistry.LoggedIn, CommandRegistry.UnloggedIn,
                    GlobalServices.GetLoggedInCmdSet(), GlobalServices.GetUnloggedInCmdSet()
                };
                foreach (var obj in objects)
                {
                    if (obj.InternalCmdSet is { } inner) sets.Add(inner);
                    if (obj.ExternalCmdSet is { } outer) sets.Add(outer);
                    var oldType = obj.GetType();
                    var next = oldType.Assembly.GetName().Name == name
                        ? assembly.GetType(oldType.FullName!, throwOnError: true)
                        : mappings.GetValueOrDefault(oldType);
                    if (next is null || !typeof(GameObject).IsAssignableFrom(next)) continue;
                    obj.SyncRoot.EnterWriteLock();
                    try { replacements.Add((obj, MigrateObject(obj, next))); }
                    finally { obj.SyncRoot.ExitWriteLock(); }
                }

                var commands = PrepareCommands(assembly, name, sets);
                foreach (var group in commands.GroupBy(c => c.Set))
                    group.Key.ReplaceForReload(group.Select(c => (c.Old, c.New)).ToList(), validateOnly: true);
                Register(bootstrap, mappings);
                foreach (var group in commands.GroupBy(c => c.Set))
                    group.Key.ReplaceForReload(group.Select(c => (c.Old, c.New)).ToList(), validateOnly: false);
                foreach (var (_, fresh) in replacements)
                {
                    fresh.IsModified = true;
                    ObjectRegistry.AddObject(fresh);
                }
                Rewire(replacements);
                ReattachScripts(objects, replacements.Select(pair => pair.New.Id).ToHashSet());
                foreach (var (_, fresh) in replacements) fresh.ResolveRelations();
                Loaded[path] = (id, context, assembly);
            }
        }
        catch
        {
            context.Unload();
            throw;
        }
        previous.Context?.Unload();
        return true;
    }

    private static IGameBootstrap? ReadBootstrap(Assembly assembly) =>
        assembly.GetType("GeneratedGameBootstrap") is { } type
            ? (IGameBootstrap?)Activator.CreateInstance(type) : null;

    private static void Register(IGameBootstrap? bootstrap, Dictionary<Type, Type> mappings)
    {
        if (bootstrap is not null)
        {
            bootstrap.Register();
            return;
        }
        foreach (var (baseType, replacement) in mappings)
        {
            if (!typeof(GameObject).IsAssignableFrom(baseType) || replacement.IsAbstract) continue;
            if (typeof(Node).IsAssignableFrom(replacement) && replacement.GetConstructor([typeof(Coord)]) is { } nodeConstructor)
                Persistence.PersistedTypes.RegisterLegacyNode(baseType, replacement, coordinate => (Node)nodeConstructor.Invoke([coordinate]));
            else if (replacement.GetConstructor(Type.EmptyTypes) is { } constructor)
                Persistence.PersistedTypes.RegisterLegacyObject(baseType, replacement, () => (GameObject)constructor.Invoke(null));
        }
    }

    private static Dictionary<Type, Type> ReplacementTypes(Assembly assembly)
    {
        // The generated bootstrap also refreshes factories used to create
        // future objects. Older games may only declare replacement attributes.
        var mappings = new Dictionary<Type, Type>();
        foreach (var attribute in assembly.GetCustomAttributes<EntityReplacementAttribute>())
            if (attribute.BaseType.IsAssignableFrom(attribute.ReplacementType))
                mappings[attribute.BaseType] = attribute.ReplacementType;
        foreach (var declared in assembly.DefinedTypes)
            foreach (var attribute in declared.GetCustomAttributes<EntityReplacementAttribute>(false))
                if (attribute.BaseType.IsAssignableFrom(attribute.ReplacementType))
                    mappings[attribute.BaseType] = attribute.ReplacementType;
        return mappings;
    }

    private static List<(CmdSet Set, Command Old, Command? New)> PrepareCommands(Assembly assembly, string name, IEnumerable<CmdSet> sets)
    {
        var commands = new List<(CmdSet Set, Command Old, Command? New)>();
        foreach (var set in sets)
            foreach (var command in set.GetAll())
            {
                var oldType = command.GetType();
                if (oldType.Assembly.GetName().Name != name) continue;
                var next = assembly.GetType(oldType.FullName!);
                Command? fresh = null;
                if (next is not null)
                {
                    fresh = next.GetConstructor(Type.EmptyTypes) is not null
                        ? (Command)Activator.CreateInstance(next)!
                        : (Command)CopyFields(command, next);
                    fresh.Parser = null;
                    fresh.Tag = command.Tag;
                }
                commands.Add((set, command, fresh));
            }
        return commands;
    }

    private static void ReattachScripts(IEnumerable<GameObject> objects, HashSet<int> replacedIds)
    {
        foreach (var script in objects.OfType<Script>())
        {
            if (script.Child is not { } child || !(replacedIds.Contains(script.Id) || replacedIds.Contains(child.Id))) continue;
            if (ObjectRegistry.GetSingle(script.Id) is not Script current ||
                ObjectRegistry.GetSingle(child.Id) is not { } currentChild) continue;
            script.RemoveHooks(child);
            current.ClearChildForReload();
            currentChild.AddScriptId(current.Id);
            if (!replacedIds.Contains(child.Id)) current.InstallHooks(currentChild);
        }
    }

    private static GameObject MigrateObject(GameObject old, Type next)
    {
        if (!typeof(IMigrateFrom).IsAssignableFrom(next)) return (GameObject)CopyFields(old, next);
        var fresh = (GameObject)Activator.CreateInstance(next)!;
        ((IMigrateFrom)fresh).MigrateFrom(old);
        fresh.RestoreLiveIdentity(old);
        return fresh;
    }

    // Runtime game subclasses can carry private and readonly state and need
    // not have a side-effect-free constructor. Match declaring types as well
    // as field names so shadowed fields keep their separate values.
    private static object CopyFields(object old, Type next)
    {
        var fresh = RuntimeHelpers.GetUninitializedObject(next);
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        var hierarchy = new Dictionary<string, Type>(StringComparer.Ordinal);
        for (var t = next; t is not null; t = t.BaseType) hierarchy[t.FullName!] = t;
        for (var t = old.GetType(); t is not null; t = t.BaseType)
        {
            if (!hierarchy.TryGetValue(t.FullName!, out var target)) continue;
            foreach (var field in t.GetFields(fields))
            {
                var destination = target.GetField(field.Name, fields);
                if (destination is null) continue;
                var value = field.GetValue(old);
                if (value is not null && !destination.FieldType.IsInstanceOfType(value))
                    throw new InvalidOperationException($"Cannot migrate {t.Name}.{field.Name} to {next.Name}. Implement IMigrateFrom for this change.");
                destination.SetValue(fresh, value);
            }
        }
        return fresh;
    }

    private static void Rewire(List<(GameObject Old, GameObject New)> replacements)
    {
        if (replacements.Count == 0) return;
        var channels = ObjectRegistry.FilterBy(static o => o.IsChannel).OfType<Channel>().ToList();
        var sessions = GlobalServices.TryGetConnectionManager()?.GetAllConnections()
            .Select(connection => connection.Session).OfType<Session>().ToList() ?? [];
        var map = GlobalServices.TryGetMapHandler();
        var ticker = GlobalServices.TryGetTicker();
        var nodes = new Dictionary<int, Node>();
        foreach (var (old, fresh) in replacements)
        {
            if (fresh is Channel replacement) GlobalServices.ReplaceCachedServerChannel(old, replacement);
            foreach (var channel in channels) channel.ReplaceListener(fresh);
            map?.ReplaceMapEntries(old.Id, fresh);
            if (fresh is Node node) nodes.Add(node.Id, node);
            fresh.Session?.ReplacePuppetRefs(fresh);
            foreach (var session in sessions)
            {
                session.ReplacePuppetRefs(fresh);
                if (fresh is Account account && ReferenceEquals(session.Account, old)) session.Account = account;
            }
            if (ticker is not null && old.IsTickable)
            {
                TickRegistrar.RemoveObjectTick(ticker, old);
                ticker.RemoveCoro(old.AtTick, old.TickSeconds);
            }
        }
        if (nodes.Count > 0 && GlobalServices.TryGetNodeHandler() is { } handler)
            foreach (var area in handler.GetAreas())
                foreach (var grid in area.Grids.Values) grid.ReplaceNodes(nodes);
    }
}

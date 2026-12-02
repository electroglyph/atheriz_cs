using System.Collections;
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

    internal static void LoadStartupPlugins(AtherizSettings settings, bool discoverGame)
    {
        List<string> projects = [];
        if (discoverGame) PluginReloader.DiscoverGameAssembly(settings, projects);
        foreach (var path in projects.Concat(PluginBuilder.FindDroppedPlugins(settings)).Distinct(PluginBuilder.PathComparer))
        {
            try { Apply(path, startupOnly: true); }
            catch (Exception ex) { AtherizLogger.LogError($"Could not load plugin {path}: {ex}"); }
        }
    }

    internal static Version? RequiredCoreVersion(string path)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var pe = new PEReader(input);
        var metadata = pe.GetMetadataReader();
        foreach (var handle in metadata.AssemblyReferences)
        {
            var reference = metadata.GetAssemblyReference(handle);
            if (metadata.StringComparer.Equals(reference.Name, "Atheriz.Core")) return reference.Version;
        }
        return null;
    }

    internal static bool Apply(string output, bool startupOnly = false) => Apply(output, startupOnly, out _);

    private static bool Apply(string output, bool startupOnly, out Assembly assembly)
    {
        var path = Path.GetFullPath(output);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var pe = new PEReader(input, PEStreamOptions.LeaveOpen);
        var metadata = pe.GetMetadataReader();
        var id = metadata.GetGuid(metadata.GetModuleDefinition().Mvid);
        if (Loaded.TryGetValue(path, out var previous) && previous.Id == id)
        {
            assembly = previous.Assembly;
            if (startupOnly) Register(ReadBootstrap(assembly), ReplacementTypes(assembly));
            return false;
        }
        var name = metadata.GetString(metadata.GetAssemblyDefinition().Name);
        var startup = AssemblyLoadContext.Default.Assemblies.FirstOrDefault(a => a.GetName().Name == name);
        if (previous.Context is null && startup?.ManifestModule.ModuleVersionId == id)
        {
            assembly = startup;
            if (startupOnly) Register(ReadBootstrap(assembly), ReplacementTypes(assembly));
            return false;
        }

        var context = new GamePluginLoadContext(path, shareHostDependencies: startup is not null);
        try
        {
            input.Position = 0;
            assembly = context.LoadFromStream(input);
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
                var migration = new ReloadMigration(assembly);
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
                    try { replacements.Add((obj, migration.CopyObject(obj, next))); }
                    finally { obj.SyncRoot.ExitWriteLock(); }
                }

                var commands = PrepareCommands(assembly, name, sets, migration);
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

    internal static IGameSetup? CreateResetSetup(string path)
    {
        Apply(path, startupOnly: true, out var assembly);
        if (ReadBootstrap(assembly) is { } bootstrap) return bootstrap.CreateSetup();

        var type = assembly.DefinedTypes.FirstOrDefault(t => t.IsVisible && t.IsClass && !t.IsAbstract
            && !t.ContainsGenericParameters && t.IsAssignableTo(typeof(IGameSetup)));
        return type is null ? null : (IGameSetup?)Activator.CreateInstance(type);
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

    private static List<(CmdSet Set, Command Old, Command? New)> PrepareCommands(Assembly assembly, string name, IEnumerable<CmdSet> sets, ReloadMigration migration)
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
                        : (Command)migration.CopyFields(command, next);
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

    // One table per reload keeps shared payloads and references between live objects intact.
    private sealed class ReloadMigration(Assembly assembly)
    {
        private readonly Dictionary<object, object> _copies = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<Type, Type> _types = [];
        private const BindingFlags Fields = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;

        internal GameObject CopyObject(GameObject old, Type next)
        {
            if (_copies.TryGetValue(old, out var existing)) return (GameObject)existing;
            if (!typeof(IMigrateFrom).IsAssignableFrom(next)) return (GameObject)CopyFields(old, next);
            var fresh = (GameObject)Activator.CreateInstance(next)!;
            _copies.Add(old, fresh);
            ((IMigrateFrom)fresh).MigrateFrom(old);
            fresh.RestoreLiveIdentity(old);
            return fresh;
        }

        private Type CurrentType(Type old)
        {
            if (_types.TryGetValue(old, out var type)) return type;
            if (old.IsByRef) type = CurrentType(old.GetElementType()!).MakeByRefType();
            else if (old.IsPointer) type = CurrentType(old.GetElementType()!).MakePointerType();
            else if (old.IsArray)
            {
                var element = CurrentType(old.GetElementType()!);
                type = old.IsSZArray ? element.MakeArrayType() : element.MakeArrayType(old.GetArrayRank());
            }
            else if (old.IsConstructedGenericType)
                type = CurrentType(old.GetGenericTypeDefinition()).MakeGenericType(old.GetGenericArguments().Select(CurrentType).ToArray());
            else if (old.Assembly != assembly && old.Assembly.GetName().Name == assembly.GetName().Name)
                type = assembly.GetType(old.FullName!, throwOnError: true)!;
            else type = old;
            return _types[old] = type;
        }

        internal object CopyFields(object old, Type next)
        {
            if (_copies.TryGetValue(old, out var existing)) return existing;
            var fresh = RuntimeHelpers.GetUninitializedObject(next);
            _copies.Add(old, fresh);
            var hierarchy = new Dictionary<string, Type>(StringComparer.Ordinal);
            static string TypeName(Type type) => (type.IsGenericType ? type.GetGenericTypeDefinition() : type).FullName!;
            for (var t = next; t is not null; t = t.BaseType) hierarchy[TypeName(t)] = t;
            // Restore base identity before a game field can insert this object into a hashed collection.
            Stack<Type> sourceTypes = [];
            for (var t = old.GetType(); t is not null; t = t.BaseType) sourceTypes.Push(t);
            foreach (var t in sourceTypes)
            {
                if (!hierarchy.TryGetValue(TypeName(t), out var target)) continue;
                foreach (var field in t.GetFields(Fields))
                {
                    var destination = target.GetField(field.Name, Fields);
                    if (destination is null) continue;
                    var value = field.GetValue(old);
                    // Shared engine services retain their identity. Game fields may hold
                    // old-generation values even when declared as object or an interface.
                    if (t != target || old is ITuple || value is not null && !destination.FieldType.IsInstanceOfType(value))
                        value = ConvertValue(value);
                    if (value is null ? destination.FieldType.IsValueType && Nullable.GetUnderlyingType(destination.FieldType) is null
                        : !destination.FieldType.IsInstanceOfType(value))
                        throw new InvalidOperationException($"Cannot migrate {t.Name}.{field.Name} to {next.Name}. Implement IMigrateFrom for this change.");
                    destination.SetValue(fresh, value);
                }
            }
            return fresh;
        }

        private object? ConvertValue(object? value)
        {
            if (value is null) return null;
            if (_copies.TryGetValue(value, out var existing)) return existing;
            var old = value.GetType();
            var next = CurrentType(old);
            if (value is Type type) return CurrentType(type);
            if (value is GameObject obj) return old == next ? obj : CopyObject(obj, next);
            if (value is Delegate callback) return CopyDelegate(callback, next);
            if (old.IsEnum && old != next) return Enum.ToObject(next, value);
            if (value is Array array) return CopyArray(array, next);
            if (value is ITuple && old.Assembly == typeof(ValueTuple).Assembly) return CopyFields(value, next);
            var definition = old.IsGenericType ? old.GetGenericTypeDefinition() : null;
            if (definition == typeof(Dictionary<,>) || definition == typeof(HashSet<>))
            {
                var key = old.GetGenericArguments()[0];
                var comparer = old.GetProperty("Comparer")!.GetValue(value);
                var defaultComparer = typeof(EqualityComparer<>).MakeGenericType(key).GetProperty("Default")!.GetValue(null);
                var copy = ReferenceEquals(comparer, defaultComparer)
                    ? Activator.CreateInstance(next)!
                    : Activator.CreateInstance(next, [ConvertValue(comparer)])!;
                _copies.Add(value, copy);
                if (copy is IDictionary dictionary)
                    foreach (DictionaryEntry entry in (IDictionary)value)
                        dictionary.Add(ConvertValue(entry.Key)!, ConvertValue(entry.Value));
                else
                {
                    var add = next.GetMethod("Add", next.GetGenericArguments())!;
                    foreach (var item in (IEnumerable)value) add.Invoke(copy, [ConvertValue(item)]);
                }
                return copy;
            }
            if (definition == typeof(List<>))
            {
                var copy = (IList)Activator.CreateInstance(next)!;
                _copies.Add(value, copy);
                foreach (var item in (IList)value) copy.Add(ConvertValue(item));
                return copy;
            }
            return old == next ? value : CopyFields(value, next);
        }

        private Array CopyArray(Array source, Type next)
        {
            var element = next.GetElementType()!;
            if (element.IsPrimitive) return source;
            int[] lengths = [.. Enumerable.Range(0, source.Rank).Select(source.GetLength)];
            int[] lower = [.. Enumerable.Range(0, source.Rank).Select(source.GetLowerBound)];
            var copy = next.IsSZArray ? Array.CreateInstance(element, source.Length)
                : Array.CreateInstance(element, lengths, lower);
            _copies.Add(source, copy);
            int[] index = [.. lower];
            for (int i = 0; i < source.Length; i++)
            {
                copy.SetValue(ConvertValue(source.GetValue(index)), index);
                for (int dim = index.Length - 1; dim >= 0; dim--)
                {
                    if (index[dim] < source.GetUpperBound(dim)) { index[dim]++; break; }
                    index[dim] = lower[dim];
                }
            }
            return copy;
        }

        private MethodInfo CurrentMethod(MethodInfo old)
        {
            if (old.DeclaringType is null) return old;
            var declaring = CurrentType(old.DeclaringType);
            var oldArguments = old.GetGenericArguments();
            Type[] arguments = [.. oldArguments.Select(CurrentType)];
            if (declaring == old.DeclaringType && arguments.SequenceEqual(oldArguments)) return old;
            Type[] parameters = [.. old.GetParameters().Select(p => CurrentType(p.ParameterType))];
            foreach (var candidate in declaring.GetMethods(Fields | BindingFlags.Static))
            {
                if (candidate.Name != old.Name || candidate.IsStatic != old.IsStatic ||
                    candidate.GetGenericArguments().Length != arguments.Length) continue;
                MethodInfo method = candidate;
                if (arguments.Length > 0)
                {
                    try { method = candidate.MakeGenericMethod(arguments); }
                    catch (ArgumentException) { continue; } // A different overload may have compatible constraints.
                }
                if (method.ReturnType == CurrentType(old.ReturnType) &&
                    method.GetParameters().Select(p => p.ParameterType).SequenceEqual(parameters)) return method;
            }
            throw new MissingMethodException(declaring.FullName, old.Name);
        }

        private Delegate CopyDelegate(Delegate callback, Type next)
        {
            Delegate? result = null;
            foreach (var entry in callback.GetInvocationList())
            {
                var method = CurrentMethod(entry.Method);
                var target = ConvertValue(entry.Target);
                if (_copies.TryGetValue(callback, out var recursive)) return (Delegate)recursive;
                bool open = target is null && next.GetMethod("Invoke")!.GetParameters().Length ==
                    method.GetParameters().Length + (method.IsStatic ? 0 : 1);
                var bound = next == entry.GetType() && method == entry.Method && ReferenceEquals(target, entry.Target)
                    ? entry : open ? method.CreateDelegate(next) : method.CreateDelegate(next, target);
                result = Delegate.Combine(result, bound);
            }
            _copies.Add(callback, result!);
            return result!;
        }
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

using System.Text.RegularExpressions;
namespace Atheriz.Server.Infrastructure;
/// <summary>Generates game folder — C# analogue of <c>atheriz new my_game</c>. Mirrors <c>new.py:create_game_folder</c>.</summary>
// Reflection note: BuildParamList/BuildArgList take System.Reflection
// metadata only to format C# declaration text (compile-time-style codegen
// shape, like a source generator) — never to invoke or inspect live objects.
// This is legitimate codegen, not runtime reflection.
public static partial class GameTemplateGenerator
{
    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex ValidIdPattern();
    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {"False","None","True","and","as","assert","async","await","break","class","continue","def","del","elif","else","except","finally","for","from","global","if","import","in","is","lambda","nonlocal","not","or","pass","raise","return","try","while","with","yield","abstract","base","bool","byte","case","catch","char","checked","const","decimal","default","delegate","do","double","enum","event","explicit","extern","false","fixed","float","foreach","goto","implicit","int","interface","internal","lock","long","namespace","new","null","object","operator","out","override","params","private","protected","public","readonly","ref","sbyte","sealed","short","sizeof","stackalloc","static","string","struct","switch","this","throw","true","typeof","uint","ulong","unchecked","unsafe","ushort","using","virtual","void","volatile"};
    private static bool IsValidId(string n) => !string.IsNullOrEmpty(n) && n != "." && !char.IsDigit(n[0]) && ValidIdPattern().IsMatch(n) && !Keywords.Contains(n);
    // Filesystem paths interpolated into generated .csproj XML must be
    // escaped: a raw &, <, >, quote, or apostrophe otherwise emits malformed
    // project XML that restore/build cannot read.
    private static string EscapeXmlAttribute(string value)
        => System.Security.SecurityElement.Escape(value) ?? string.Empty;
    public static bool CreateGameFolder(string targetPath, string gameName, bool overwrite = false, bool setupWorld = true)
        => CreateInternal(targetPath, gameName, overwrite, setupWorld);
    public static bool CreateGameFolder(string targetPath, bool overwrite = false, bool setupWorld = true)
        => CreateInternal(targetPath, null, overwrite, setupWorld);
    internal static bool TryResolveSetupCredentials(bool overwriteExisting, out string? username, out string? password)
    {
        username = Environment.GetEnvironmentVariable("ATHERIZ_SUPERUSER_USERNAME");
        if (string.IsNullOrEmpty(username))
        {
            if (overwriteExisting && Console.IsInputRedirected)
            {
                Console.Error.WriteLine("Error: ATHERIZ_SUPERUSER_USERNAME must be set for non-interactive overwrite.");
                password = null;
                return false;
            }
            Console.Write("Enter superuser username: ");
            username = Console.ReadLine()?.Trim();
            if (string.IsNullOrEmpty(username))
            {
                Console.WriteLine("Error: Username cannot be empty.");
                password = null;
                return false;
            }
        }
        password = Environment.GetEnvironmentVariable("ATHERIZ_SUPERUSER_PASSWORD");
        if (string.IsNullOrEmpty(password))
        {
            if (overwriteExisting && Console.IsInputRedirected)
            {
                Console.Error.WriteLine("Error: ATHERIZ_SUPERUSER_PASSWORD must be set for non-interactive overwrite.");
                return false;
            }
            Console.Write("Enter superuser password: ");
            if (Console.IsInputRedirected)
            {
                // No ReadKey without a console: input would throw, so read
                // the line with an echo warning instead of failing.
                // Verbatim (no Trim): passwords are significant at login,
                // so trimming here would store a different password (C3).
                Console.Error.WriteLine("Warning: input is redirected; password will be echoed.");
                password = Console.ReadLine();
            }
            else try { password = GameUtils.ReadSecretLine(); }
            catch { password = Console.ReadLine(); }
            if (string.IsNullOrEmpty(password))
            {
                Console.WriteLine("Error: Password cannot be empty.");
                return false;
            }
        }
        return true;
    }

    internal static bool ValidateSetupCredentials(string? username, string? password)
    {
        var errU = Atheriz.Core.Commands.UnloggedIn.Validation.ValidateAccountName(username);
        if (errU is not null) { Console.WriteLine($"Error: invalid superuser username: {errU}"); return false; }
        var errP = Atheriz.Core.Commands.UnloggedIn.Validation.ValidatePassword(password!);
        if (errP is not null) { Console.WriteLine($"Error: invalid superuser password: {errP}"); return false; }
        return true;
    }

    private static bool CreateInternal(string targetPath, string? gameName, bool overwrite, bool setupWorld)
    {
        if (string.IsNullOrWhiteSpace(targetPath)) { Console.WriteLine("Error: folder name cannot be empty."); return false; }
        var trimmed = targetPath.Trim();
        var raw = Path.GetFileName(trimmed.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrEmpty(raw)) raw = trimmed;
        if (!IsValidId(raw))
        {
            Console.WriteLine($"Error: '{raw}' is not a valid C# identifier (hyphens/digits/spaces not allowed).");
            return false;
        }
        var gName = string.IsNullOrWhiteSpace(gameName) ? raw : gameName!.Trim();
        if (!IsValidId(gName)) { Console.WriteLine($"Error: '{gName}' is not a valid C# identifier (hyphens/digits/spaces not allowed)."); return false; }
        if (GameUtils.IsInGameFolder()) Console.WriteLine("Warning: already inside a game folder; creating nested game folder is not recommended.");
        var folderPath = Path.GetFullPath(targetPath);
        try { Atheriz.Core.Utils.PathGuards.DenyRoot(folderPath); } catch (Exception ex) { Console.WriteLine(ex.Message); return false; }
        bool folderExistsInitially = Directory.Exists(folderPath);
        if (folderExistsInitially && !overwrite)
        {
            Console.Write($"Folder '{targetPath}' already exists. Replace files? (y/n): ");
            var ans = Console.ReadLine()?.Trim().ToLowerInvariant();
            if (ans != "y")
            {
                Console.WriteLine("Aborted.");
                return false;
            }
        }
        // Decide if we need to (re)create world — fresh folder OR overwrite forces fresh DB
        bool shouldSetup = !folderExistsInitially || overwrite;
        if (folderExistsInitially && !overwrite)
        {
            // interactive Replace rewrites every template — the saved
            // world is re-created with it (new code on the old DB desyncs
            // hooks/alarms). Credentials are prompted below like a fresh setup.
            shouldSetup = true;
        }
        string? username = null;
        string? password = null;
        if (shouldSetup && setupWorld && !TryResolveSetupCredentials(overwrite && folderExistsInitially, out username, out password))
            return false;
        // When overwriting an existing folder, wipe the save leaf so DoSetup
        // starts fresh (handles `new test --overwrite` bare-name case).
        // This runs AFTER credential validation (a failed prompt must leave the
        // save dir intact) and AFTER a liveness probe (wiping under a live
        // server must be refused, not raced).
        // Containment: the wipe is confined to <folder>/save/** (asserted
        // below — folder top-level files are never deleted). This is
        // deliberate operator intent (`--overwrite` names the folder), not a
        // world-membership decision, so it does NOT consult GuardWipePath
        // (which gates `reset` on initialized-world markers): a
        // stale save dir with no DB markers (aborted setup) still wipes, and
        // the pre-existing integration test pins stale.txt removal for
        // exactly that shape.
        FileStream? overwriteWipe = null;
        if (overwrite && folderExistsInitially)
        {
            // Wipe hold: a starter claiming pid/DB between the liveness
            // probe below and the deletes would get its save shredded
            // mid-write. Starters refuse while this is fresh. The hold lasts
            // through setup below (released after RunSetup or on any abort).
            var saveDirForLock = Path.Combine(folderPath, "save");
            overwriteWipe = Infrastructure.PidFile.TryAcquireWipeLock(saveDirForLock);
            if (overwriteWipe is null)
            {
                Console.Error.WriteLine($"Error: another wipe looks to own '{targetPath}'; refusing --overwrite into it.");
                return false;
            }
            if (IsLiveServerFolder(folderPath))
            {
                Console.Error.WriteLine($"Error: a live server looks to own '{targetPath}' (verified server.pid); stop it before --overwrite.");
                try { overwriteWipe.Dispose(); } catch { }
                return false;
            }
            // Post-hold re-verify: the check above ran after the hold,
            // but a starter could still claim between it and the deletes
            // below. Re-check immediately before the first delete so the
            // check->wipe gap is one step, not the whole probe+setup span.
            if (IsLiveServerFolder(folderPath))
            {
                Console.Error.WriteLine($"Error: a live server claimed '{targetPath}' after the wipe hold; stop it before --overwrite.");
                try { overwriteWipe.Dispose(); } catch { }
                return false;
            }
            try
            {
                var saveDirForWipe = Path.Combine(folderPath, "save");
                // Confinement asserts: exactly the save leaf of the designated
                // folder, never a root, never outside the folder.
                Atheriz.Core.Utils.PathGuards.DenyRoot(saveDirForWipe);
                if (!string.Equals(Path.GetFullPath(saveDirForWipe).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                        Path.Combine(Path.GetFullPath(folderPath), "save"), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Refusing to wipe outside the game save leaf: {saveDirForWipe}");
                if (Directory.Exists(saveDirForWipe))
                {
                    foreach (var f in Directory.GetFiles(saveDirForWipe, "*", SearchOption.AllDirectories))
                    {
                        // Never sweep the wipe hold itself: deleting
                        // .wipe-lock mid-wipe flips IsWipeLocked to false
                        // while the wipe is still running (audit 10 finding 12).
                        if (string.Equals(Path.GetFileName(f), Infrastructure.PidFile.WipeLockFileName, StringComparison.Ordinal))
                            continue;
                        try { File.Delete(f); } catch { }
                    }
                }
                // A stale secret/admin.token would survive as the "fresh"
                // game's credential: delete it so setup regenerates a fresh
                // token below (AdminToken.EnsureToken creates when missing).
                try
                {
                    var staleToken = Path.Combine(folderPath, "secret", "admin.token");
                    if (File.Exists(staleToken)) File.Delete(staleToken);
                }
                catch { }
                var dbFile = Path.Combine(folderPath, "save", "database.sqlite3");
                foreach (var f in new[] {dbFile, $"{dbFile}-wal", $"{dbFile}-shm", $"{dbFile}.journal"})
                    try { if (File.Exists(f)) File.Delete(f); } catch { }
            } catch { }
        }
        void ReleaseWipe()
        {
            try { Infrastructure.PidFile.ReleaseWipeLock(overwriteWipe, Path.Combine(folderPath, "save")); } catch { }
            overwriteWipe = null;
        }
        Console.WriteLine($"Creating game folder: {targetPath}");
        Directory.CreateDirectory(folderPath);
        try { Scaffold(folderPath, gName); } catch (Exception ex) { Console.Error.WriteLine($"Error scaffolding game folder: {ex.Message}"); ReleaseWipe(); return false; }
// copy web (templates + static)
        try { CopyWebFolder(folderPath); } catch (Exception ex) { Console.Error.WriteLine($"Warning: could not copy web folder: {ex.Message}"); }
        var savePath = Path.Combine(folderPath, "save"); Directory.CreateDirectory(savePath);
        FsUtil.TryChmod0700(savePath);
        var secretPath = Path.Combine(folderPath, "secret"); Directory.CreateDirectory(secretPath);
        FsUtil.TryChmod0700(secretPath);
        try { var gi = Path.Combine(folderPath, ".gitignore"); if (!File.Exists(gi)) File.WriteAllText(gi, """
            save/
            secret/
            bin/
            obj/
            """); } catch { }
        if (shouldSetup && setupWorld && !ValidateSetupCredentials(username, password))
        {
            ReleaseWipe();
            return false;
        }
        if (shouldSetup && setupWorld)
        {
            Console.WriteLine("\nSetting up initial world state...");
            try
            {
                var absSaveForSetup = Path.GetFullPath(savePath);
                var absSecretForSetup = Path.GetFullPath(secretPath);
                // A brand-new game has no built host binary in this process,
                // so setup always runs the template world here. The game
                // host path (NewHandler with a bootstrap) builds the child
                // host first and runs setup through it instead.
                Atheriz.Core.IGameSetup? game = null;
                Atheriz.Core.InitialSetup.RunSetup(new Atheriz.Core.SetupOptions(absSaveForSetup, username, password, absSecretForSetup), game);
            }
            catch (Exception ex)
            {
                // Setup failure is fatal: the world is half-built (or the
                // superuser missing), so report failure instead of falling
                // through to the Success banner and `return true` (E1).
                Console.Error.WriteLine($"Error: initial world setup failed: {ex.Message}");
                Console.WriteLine("  Run `create` to add superuser later or set ATHERIZ_SUPERUSER_USERNAME/PASSWORD and re-run.");
                ReleaseWipe();
                return false;
            }
        }
        ReleaseWipe();
        Console.WriteLine($"\nSuccess! Game folder '{targetPath}' created/updated with:");
        Console.WriteLine("  Template files:");
        Console.WriteLine("    - GameSettings.cs, AssemblyInfo.cs");
        Console.WriteLine($"    - {gName}.csproj (refs Atheriz.Core)");
        Console.WriteLine($"    - {gName}.Host.csproj, HostProgram.cs (typed startup host)");
        Console.WriteLine("    - README.md, save/, secret/");
        Console.WriteLine("    - web/ (templates and static files)");
        Console.WriteLine("    - atheriz.sh, atheriz.cmd, atheriz.ps1 (per-game launchers: ./atheriz.sh start)");
        Console.WriteLine("    - build.sh, build.cmd, build.ps1 (per-game build: ./build.sh [--no-web] [--web] [--reload])");
        // A child process cannot move the operator's shell: `new` leaves an
        // executed .sh where it was, so print the follow-up. Sourced,
        // .cmd, .ps1, and fish launchers move the shell themselves.
        Console.WriteLine($"    - land in it with: cd {targetPath}  (interactive launchers move you there automatically)");
        if (shouldSetup && setupWorld)
        {
            Console.WriteLine("  Initial world:");
            Console.WriteLine($"    - Superuser account: {username}");
            Console.WriteLine($"    - Starting room at {Atheriz.Core.Settings.AtherizSettings.Global.DefaultHome}");
        }
        return true;
    }

    // Liveness probe: refuse --overwrite while a verified server owns the
    // folder. Only a pid file naming a live, verified server process refuses
    // — stale/dead/unparseable/foreign pids fall through to the wipe (aborted
    // setups must stay re-creatable). Uses the same per-PID verification as
    // stop (never name-prefix trust).
    private static bool IsLiveServerFolder(string folderPath)
    {
        try
        {
            var pidFile = Path.Combine(folderPath, "save", "server.pid");
            if (!File.Exists(pidFile)) return false;
            // Same claim read as the CLI liveness probes (create/reset/
            // restart/stop): a dead or recycled pid is not a live server.
            return PidFile.IsLiveClaim(pidFile, out _);
        }
        catch { return false; }
    }
    private static void Scaffold(string folderPath, string gameName)
    {
        var csprojName = $"{gameName}.csproj"; var csprojPath = Path.Combine(folderPath, csprojName);
        string coreRef = "../src/Atheriz.Core/Atheriz.Core.csproj";
        string serverRef = "../src/Atheriz.Server/Atheriz.Server.csproj";
        string hookGenRef = "../src/Atheriz.HookGen/Atheriz.HookGen.csproj";
        string pluginGenRef = "../src/Atheriz.PluginGen/Atheriz.PluginGen.csproj";
        // The launcher or generated host supplies the engine that is actually
        // running this process. A copied host cannot rediscover it from its
        // own output directory, so this explicit root must win over location.
        var engineRoot = ResolveEngineRoot();
        bool coreFound = !string.IsNullOrEmpty(engineRoot);
        if (coreFound)
        {
            string ProjectRef(string project)
            {
                var candidate = Path.Combine(engineRoot, "src", project, $"{project}.csproj");
                var relative = Path.GetRelativePath(folderPath, candidate);
                return File.Exists(Path.Combine(folderPath, relative)) ? relative : candidate;
            }
            coreRef = ProjectRef("Atheriz.Core");
            serverRef = ProjectRef("Atheriz.Server");
            hookGenRef = ProjectRef("Atheriz.HookGen");
            pluginGenRef = ProjectRef("Atheriz.PluginGen");
        }
        // When the upward search fails (published/relocated engine) the
        // relative default dangles, so fall back to the NuGet package and
        // the scaffold always references a resolvable Atheriz.Core.
        var coreVersion = typeof(Atheriz.Core.Globals.ObjectRegistry).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
        string refXml;
        if (coreFound) refXml = $"""<ProjectReference Include="{EscapeXmlAttribute(coreRef)}" />""";
        else refXml = $"""<PackageReference Include="Atheriz.Core" Version="{coreVersion}" />""";
        string hookGenRefXml = coreFound
            ? $"""<ProjectReference Include="{EscapeXmlAttribute(hookGenRef)}" OutputItemType="Analyzer" ReferenceOutputAssembly="false" />"""
            : $"""<PackageReference Include="Atheriz.HookGen" Version="{coreVersion}" PrivateAssets="all" />""";
        string pluginGenRefXml = coreFound
            ? $"""<ProjectReference Include="{EscapeXmlAttribute(pluginGenRef)}" OutputItemType="Analyzer" ReferenceOutputAssembly="false" />"""
            : $"""<PackageReference Include="Atheriz.PluginGen" Version="{coreVersion}" PrivateAssets="all" />""";
        string serverRefXml = coreFound
            ? $"""<ProjectReference Include="{EscapeXmlAttribute(serverRef)}" />"""
            : $"""<PackageReference Include="Atheriz.Server" Version="{coreVersion}" />""";
        var csproj = $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
              <ItemGroup>{refXml}{hookGenRefXml}{pluginGenRefXml}<Compile Remove="HostProgram.cs" /></ItemGroup>
            </Project>
            """;
        Console.WriteLine($"  Creating {csprojName}...");
        File.WriteAllText(csprojPath, csproj);
        var hostCsprojName = $"{gameName}.Host.csproj";
        var hostCsproj = $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><OutputType>Exe</OutputType><EnableDefaultCompileItems>false</EnableDefaultCompileItems><TargetFramework>net11.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
              <ItemGroup><Compile Include="HostProgram.cs" /><ProjectReference Include="{gameName}.csproj" />{refXml}{serverRefXml}<FrameworkReference Include="Microsoft.AspNetCore.App" /></ItemGroup>
            </Project>
            """;
        Console.WriteLine($"  Creating {hostCsprojName}...");
        File.WriteAllText(Path.Combine(folderPath, hostCsprojName), hostCsproj);
        Dictionary<string, string> files = new() { ["GameSettings.cs"] = GS(gameName) };
        foreach (var kind in CustomKinds) files.TryAdd(kind.File, kind.Emit(gameName));
        files["AssemblyInfo.cs"] = AI(gameName);
        files["HostProgram.cs"] = HP(gameName, engineRoot);
        files["README.md"] = RM(gameName);
        // Baked relative engine path for the per-game build scripts: valid
        // wherever the game is created and moves with engine+games together
        // (unlike the launchers' absolute fallback). Empty when the engine
        // root is unknown — those builds rely on ATHERIZ_ROOT/upward search.
        string engineRel = "";
        try { if (!string.IsNullOrEmpty(engineRoot)) engineRel = Path.GetRelativePath(folderPath, engineRoot); } catch { }
        // Per-game launchers build and run the typed host when present;
        // older folders keep the engine-launcher fallback. Plain writes make
        // `new --overwrite` refresh customized wrappers back to generated ones.
        files["atheriz.sh"] = ShWrapper(engineRoot, gameName);
        files["atheriz.cmd"] = CmdWrapper(engineRoot, gameName);
        files["atheriz.ps1"] = PsWrapper(engineRoot, gameName);
        files["atheriz.fish"] = FishWrapper();
        // Per-game builds: Release plugin build + webclient redeploy into
        // this game. Same plain-write refresh semantics as the launchers.
        files["build.sh"] = BuildSh(gameName, engineRel);
        files["build.cmd"] = BuildCmd(gameName, engineRel);
        files["build.ps1"] = BuildPs1(gameName, engineRel);
        foreach (var kv in files)
        {
            Console.WriteLine($"  Creating {kv.Key}...");
            var text = kv.Value;
            if (kv.Key.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
            {
                // cmd.exe cannot parse LF-only batch files: the C# template
                // strings above are LF, so normalize to CRLF on write.
                text = text.Replace("\r\n", "\n").Replace("\n", "\r\n");
            }
            var output = Path.Combine(folderPath, kv.Key);
            if (CustomKinds.Any(kind => kind.File == kv.Key) && File.Exists(output)) continue;
            File.WriteAllText(output, text);
        }
        // Best-effort executable bit for the shell wrappers (no-op on Windows).
        Atheriz.Core.Utils.FsUtil.TryChmod0755(Path.Combine(folderPath, "atheriz.sh"));
        Atheriz.Core.Utils.FsUtil.TryChmod0755(Path.Combine(folderPath, "build.sh"));
        Console.WriteLine("  Copying web folder...");
    }
    private static string ResolveEngineRoot()
    {
        var configured = Environment.GetEnvironmentVariable("ATHERIZ_ROOT");
        if (IsEngineRoot(configured)) return Path.GetFullPath(configured!);
        var assemblyDirectory = Path.GetDirectoryName(typeof(GameTemplateGenerator).Assembly.Location) ?? AppContext.BaseDirectory;
        foreach (var start in new[] { assemblyDirectory, Directory.GetCurrentDirectory() })
        {
            try
            {
                var current = new DirectoryInfo(start);
                for (int depth = 0; depth < 12 && current is not null; depth++, current = current.Parent)
                {
                    if (IsEngineRoot(current.FullName)) return current.FullName;
                }
            }
            catch { }
        }
        return "";
    }

    private static bool IsEngineRoot(string? root)
        => !string.IsNullOrWhiteSpace(root)
            && File.Exists(Path.Combine(root, "src", "Atheriz.Core", "Atheriz.Core.csproj"))
            && File.Exists(Path.Combine(root, "src", "Atheriz.Server", "Atheriz.Server.csproj"));

    private static string GS(string ns) => $$"""
         // mirrors settings.py. See AtherizSettings.</summary>
        public static class GameSettings
        {
            public const string ServerName = "{{ns}}";
            public const bool WebclientSyncCheck = true;
        }
        """;
    private static bool IsHookStem(string name, string stem) =>
        name.StartsWith(stem, StringComparison.Ordinal)
        && (name.Length == stem.Length || char.IsUpper(name[stem.Length]) || name[stem.Length] == '_');

    private static IEnumerable<System.Reflection.MethodInfo> GetHookMethods(Type t)
    {
        // Only inspect methods declared on t itself (or its direct partials), mirroring new.py:ClassInspector per-class hook collection.
        // Using DeclaredOnly prevents inheriting GameObject hooks into Node/Channel/Script where Python test/* files have their own small sets.
        var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly;
        // Only hooks declared on t itself (DeclaringType==t); no base-class fallback.
        var all = t.GetMethods(flags);
        foreach (var m in all)
        {
            if (m.IsSpecialName) continue;
            if (m.DeclaringType == typeof(object)) continue;
            // Each starter class lists the hooks declared by its immediate base type.
            if (m.DeclaringType != t) continue;
            if (!m.IsVirtual || m.IsFinal) continue;
            var n = m.Name;
            var ln = n.ToLowerInvariant();
            bool isHook = IsHookStem(n, "At") || IsHookStem(n, "Access") || IsHookStem(n, "Format") || IsHookStem(n, "Pre") || IsHookStem(n, "Post") || ln == "setup_parser" || ln == "setupparser" || ln == "run";
            if (!isHook) continue;
            if (n.StartsWith("get_", StringComparison.Ordinal) || n.StartsWith("set_", StringComparison.Ordinal) || n.StartsWith("add_", StringComparison.Ordinal) || n.StartsWith("remove_", StringComparison.Ordinal)) continue;
            yield return m;
        }
    }
    private static string GenerateHooksFor(Type t)
    {
        var methods = GetHookMethods(t).GroupBy(m => m.Name).Select(g => g.First()).OrderBy(m => m.Name).ToList();
        if (methods.Count == 0) return "    // No hooks discovered — base class has no virtual At*/Access*/Format* hooks\n";
        var sb = new System.Text.StringBuilder();
        foreach (var m in methods)
        {
            var ret = FriendlyType(m.ReturnType, new System.Reflection.NullabilityInfoContext().Create(m.ReturnParameter));
            var paramList = BuildParamList(m);
            var argList = BuildArgList(m);
            var isVoid = m.ReturnType == typeof(void);
            var sig = $"    public override {ret} {m.Name}({paramList})";
            sb.AppendLine(sig);
            sb.AppendLine("    {");
            // Preserve empty vs non-empty via base call — mirrors TemplateGenerator._format_body
            if (isVoid) sb.AppendLine($"        base.{m.Name}({argList});");
            else sb.AppendLine($"        return base.{m.Name}({argList});");
            sb.AppendLine("    }");
            sb.AppendLine();
        }
        return sb.ToString().TrimEnd() + "\n";
    }
    // Shared custom-file shape for the five emitters below: every file is
    // header + constructor + generated hooks + closing brace. One method so
    // a shape change cannot land in four emitters and miss the fifth.
    private static string GenCustom(Type type, string header, string ctor)
        => header + ctor + GenerateHooksFor(type) + "}\n";
    // Kind table driving the five custom-file emitters: (file, emitter).
    // Scaffold walks this so a new custom kind cannot be added to the
    // emitters but missed from the scaffold (or vice versa).
    private static readonly (string File, Func<string, string> Emit)[] CustomKinds =
    [
        ("CustomObject.cs", CO),
        ("CustomNode.cs", CN),
        ("CustomAccount.cs", CA),
        ("CustomChannel.cs", CC),
        ("CustomScript.cs", CS),
    ];
    private static string CO(string ns)
    {
        var header = $"#nullable enable\nnamespace {ns};\nusing System.Text.Json;\nusing Atheriz.Core.Objects;\nusing Atheriz.Core;\nusing Atheriz.Core.Globals;\n/// <summary>Starter class for game-specific hooks.</summary>\npublic partial class CustomObject : GameObject\n{{\n";
        var ctor = "    public CustomObject() : base() { }\n    public CustomObject(string name, bool isPc = false) : base() { Name = name; IsPc = isPc; }\n\n";
        return GenCustom(typeof(Atheriz.Core.Objects.GameObject), header, ctor);
    }
    private static string CN(string ns)
    {
        var header = $"#nullable enable\nnamespace {ns};\nusing System.Text.Json;\nusing Atheriz.Core;\nusing Atheriz.Core.Globals;\nusing Atheriz.Core.Objects;\npublic partial class CustomNode : Node\n{{\n";
        var ctor = "    public CustomNode() : base() { }\n    public CustomNode(Coord coord, string name = \"room\", string desc = \"\") : base(coord, name, desc) { }\n\n";
        return GenCustom(typeof(Atheriz.Core.Objects.Node), header, ctor);
    }
    private static string CA(string ns)
    {
        var header = $"#nullable enable\nnamespace {ns};\nusing System.Text.Json;\nusing Atheriz.Core;\nusing Atheriz.Core.Globals;\nusing Atheriz.Core.Objects;\npublic partial class CustomAccount : Account\n{{\n";
        var ctor = "    public CustomAccount() : base() { }\n";
        return GenCustom(typeof(Atheriz.Core.Objects.Account), header, ctor);
    }
    private static string CC(string ns)
    {
        var header = $"#nullable enable\nnamespace {ns};\nusing System.Text.Json;\nusing Atheriz.Core;\nusing Atheriz.Core.Globals;\nusing Atheriz.Core.Objects;\npublic partial class CustomChannel : Channel\n{{\n";
        var ctor = "    public CustomChannel(int historyLimit = 50) : base(historyLimit) { }\n";
        return GenCustom(typeof(Atheriz.Core.Objects.Channel), header, ctor);
    }
    private static string CS(string ns)
    {
        var header = $"#nullable enable\nnamespace {ns};\nusing System.Text.Json;\nusing Atheriz.Core;\nusing Atheriz.Core.Globals;\nusing Atheriz.Core.Objects;\npublic partial class CustomScript : Script\n{{\n";
        var ctor = "    public CustomScript() : base() { }\n";
        return GenCustom(typeof(Atheriz.Core.Objects.Script), header, ctor);
    }

    private static string FriendlyType(Type t, System.Reflection.NullabilityInfo? info = null)
    {
        var name = FormatType(t, info);
        return !t.IsValueType && info?.ReadState == System.Reflection.NullabilityState.Nullable ? name + "?" : name;
    }

    private static string FormatType(Type t, System.Reflection.NullabilityInfo? info)
    {
        if (t == typeof(void)) return "void";
        if (t == typeof(bool)) return "bool";
        if (t == typeof(string)) return "string";
        if (t == typeof(int)) return "int";
        if (t == typeof(long)) return "long";
        if (t == typeof(double)) return "double";
        if (t == typeof(float)) return "float";
        if (t == typeof(object)) return "object";
        if (t.IsGenericParameter) return t.Name;
        if (t.IsArray) return $"{FriendlyType(t.GetElementType()!, info?.ElementType)}[]";
        if (t.IsGenericType)
        {
            var def = t.GetGenericTypeDefinition();
            var args = t.GetGenericArguments().Select((argument, i) => FriendlyType(argument, info?.GenericTypeArguments.ElementAtOrDefault(i)));
            var name = def.Name;
            var tick = name.IndexOf('`');
            if (tick >= 0) name = name.Substring(0, tick);
            if (def == typeof(Nullable<>)) return $"{FriendlyType(t.GetGenericArguments()[0])}?";
            if (def == typeof(List<>)) return $"List<{string.Join(", ", args)}>";
            if (def == typeof(Dictionary<,>)) return $"Dictionary<{string.Join(", ", args)}>";
            if (def == typeof(IEnumerable<>)) return $"IEnumerable<{string.Join(", ", args)}>";
            if (name.StartsWith("ValueTuple", StringComparison.Ordinal)) return $"({string.Join(", ", args)})";
            return $"{name}<{string.Join(", ", args)}>";
        }
        if (t.IsNested)
        {
            // Nested type like GameTime.GameTimeInfo — preserve outer name
            return $"{FriendlyType(t.DeclaringType!)}.{t.Name}";
        }
        var n2 = t.Name;
        if (t.Namespace is not null && t.Namespace.StartsWith("Atheriz", StringComparison.Ordinal)) return t.Name;
        // Common BCL that needs import
        if (t == typeof(System.Text.Json.JsonElement)) return "JsonElement";
        return n2;
    }
    // Escape a default for emitted C#: a quote, backslash or newline would
    // otherwise emit an uncompilable Custom*.cs override signature.
    private static string EscapeCsString(string s) => s
        .Replace("\\", "\\\\").Replace("\0", "\\0").Replace("\r", "\\r")
        .Replace("\n", "\\n").Replace("\t", "\\t").Replace("\"", "\\\"");
    // Single ref/out/in/params rule shared by the declaration builder
    // (BuildParamList) and the call-site builder (BuildArgList) below: a
    // dropped modifier emits an override that does not match the base
    // signature (compile break in the generated game) or silently changes
    // semantics.
    private static string ModifierPrefix(System.Reflection.ParameterInfo p)
    {
        if (!p.ParameterType.IsByRef) return "";
        return p.IsOut ? "out " : (p.IsIn ? "in " : "ref ");
    }
    private static string BuildParamList(System.Reflection.MethodInfo m)
    {
        var ps = m.GetParameters();
        List<string> parts = [];
        var nullability = new System.Reflection.NullabilityInfoContext();
        foreach (var p in ps)
        {
            // preserve ref/out/in/params — a dropped modifier emits
            // an override that does not match the base signature (compile
            // break in the generated game) or silently changes semantics.
            var pt = p.ParameterType;
            string modifier = "";
            if (pt.IsByRef)
            {
                pt = pt.GetElementType() ?? pt;
                modifier = ModifierPrefix(p);
            }
            bool isParams = p.GetCustomAttributes(typeof(ParamArrayAttribute), false).Length > 0;
            var t = FriendlyType(pt, nullability.Create(p));
            var name = p.Name ?? "arg";
            string decl = $"{(isParams ? "params " : "")}{modifier}{t} {name}";
            if (p.HasDefaultValue && !p.IsOut)
            {
                var dv = p.DefaultValue;
                string ds = dv switch
                {
                    null => "null",
                    string s => $"\"{EscapeCsString(s)}\"",
                    bool b => b ? "true" : "false",
                    char c => $"'{EscapeCsString(c.ToString()).Replace("'", "\\'")}'",
                    // InvariantCulture: a locale decimal comma would emit
                    // uncompilable code (e.g. `= 1,5` parses as two args).
                    IFormattable fmt => fmt.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
                    _ => dv.ToString() ?? "null",
                };
                decl += $" = {ds}";
            }
            parts.Add(decl);
        }
        return string.Join(", ", parts);
    }
    private static string BuildArgList(System.Reflection.MethodInfo m)
    {
        var ps = m.GetParameters();
        // Call-site mirrors of the modifiers (ref/out/in/params pass-through).
        return string.Join(", ", ps.Select(p => ModifierPrefix(p) + (p.Name ?? "arg")));
    }
    private static string RM(string ns) => $"""
        # {ns} — Atheriz Game Folder
        Generated via `atheriz-cs new {ns}` (ports `atheriz/new.py:784`).
        ## Run
        ```
        # From this folder (the wrapper builds and runs the typed game host):
        ./atheriz.sh start
        # stop uses the already-built host and remains available if game source is broken.
        # (atheriz.cmd / atheriz.ps1 start on Windows; set ATHERIZ_ROOT if the engine moved)
        # Rebuild this game (engine server when stale + game library + typed host + webclient):
        ./build.sh
        # (build.cmd / build.ps1 on Windows; --no-web for code only, --web for web only,
        # --reload to ask a running server to check the build, --no-engine to trust the server dll)
        # In gateway mode, reload and restart both rebuild and replace the game process.
        # Direct alternative:
        dotnet run --project {ns}.Host.csproj -- start
        ```
        """;
    private static string HP(string gameName, string engineRoot) => $$"""
        using Atheriz.Server.Cli;

        static bool IsEngineRoot(string? path)
            => !string.IsNullOrWhiteSpace(path)
                && File.Exists(Path.Combine(path, "src", "Atheriz.Server", "Atheriz.Server.csproj"));

        var engineRoot = Environment.GetEnvironmentVariable("ATHERIZ_ROOT");
        if (!IsEngineRoot(engineRoot))
        {
            var current = new DirectoryInfo(Directory.GetCurrentDirectory());
            while (current is not null && !IsEngineRoot(current.FullName)) current = current.Parent;
            engineRoot = current?.FullName;
        }
        if (!IsEngineRoot(engineRoot)) engineRoot = "{{EscapeCsString(engineRoot)}}";
        if (IsEngineRoot(engineRoot)) Environment.SetEnvironmentVariable("ATHERIZ_ROOT", engineRoot);

        Environment.SetEnvironmentVariable(
            DaemonSpawner.GameHostDllEnvKey,
            Path.Combine(AppContext.BaseDirectory, "{{gameName}}.Host.dll"));

        return await AtherizCli.InvokeAsync(args, new GeneratedGameBootstrap()).ConfigureAwait(false);
        """;

    // Assembly attributes for scaffolded games (checked-in template carries AssemblyInfo.cs with the same shape).
    private static string AI(string ns) => $"""
        using System.Reflection;
        [assembly: AssemblyDescription("{ns} — Atheriz game code compiled into a typed startup host.")]
        """;
    // Per-game launchers: thin forwarders to the engine's atheriz.sh/cmd.
    // Engine resolution is ATHERIZ_ROOT env override first, then an upward
    // search for the engine checkout (covers moved/copied game folders),
    // then the absolute path baked in at `new` time. Arguments pass through
    // untouched and CWD (the game folder) is never changed, so every engine
    // command works: start|stop|restart|reload|reset|create|new|test.
    private static string ShWrapper(string engineRoot, string gameName) => """
        #!/usr/bin/env bash
        # Auto-generated by `atheriz.sh new` — per-game launcher. Uses the typed
        # game host when present; older game folders keep the engine launcher.
        # `new` drops you in the created game on success: this child cannot
        # move your shell, so on an interactive terminal it execs a fresh
        # shell rooted there instead — `exit` takes you back to the shell you
        # ran this from. Sourced invocations (`source ./atheriz.sh new
        # <folder>`, bash/zsh) land the parent directly instead.
        __atheriz_land_in_new_game() {
          # $1 is the `new` verb. Resolves its folder into
          # $__atheriz_landed_dir (empty when absent) and cds there when it
          # exists. The cd is real for the sourced parent; for an executed
          # child it just stages the subshell below (a child cwd dies with
          # it, so it never moves the operator).
          # Flags and flag values are skipped; the first bare token wins.
          shift
          __atheriz_landed_dir=""
          local __atheriz_a __atheriz_skip="" __atheriz_literal=0
          for __atheriz_a in "$@"; do
            if [ "$__atheriz_skip" = value ]; then __atheriz_skip=""; continue; fi
            if [ "$__atheriz_skip" = bool ]; then
              __atheriz_skip=""
              case "$__atheriz_a" in [Tt][Rr][Uu][Ee]|[Ff][Aa][Ll][Ss][Ee]) continue ;; esac
            fi
            if [ "$__atheriz_literal" = 0 ]; then
              case "$__atheriz_a" in
                --help|-h|'-?'|'/h'|'/?') __atheriz_landed_dir=""; return ;;
                --) __atheriz_literal=1; continue ;;
                --port|-p|--host|--telnet-port) __atheriz_skip=value; continue ;;
                --overwrite|--force|--foreground|-f) __atheriz_skip=bool; continue ;;
                -*) continue ;;
              esac
            fi
            if [ -z "$__atheriz_landed_dir" ]; then __atheriz_landed_dir="$__atheriz_a"; fi
          done
          if [ -n "$__atheriz_landed_dir" ] && [ -d "$__atheriz_landed_dir" ]; then cd -- "$__atheriz_landed_dir" 2>/dev/null || true; fi
        }
        __atheriz_saw_foreground() {
          # True when `new` was asked to stay in-process: a Ctrl-C'd
          # foreground server exits nonzero, but its operator watched the
          # outcome, so the folder is still a good place to land.
          for __atheriz_f in "$@"; do
            case "$__atheriz_f" in
              --foreground|-f) return 0 ;;
            esac
          done
          return 1
        }
        __atheriz_new_shell() {
          # Prints the path of an interactive shell for the `new` subshell:
          # the parent shell's own binary first (same shell back), then
          # $SHELL. Empty when nothing usable is found.
          __atheriz_pcomm=""
          if [ -r "/proc/$PPID/exe" ]; then
            __atheriz_pcomm="$(readlink "/proc/$PPID/exe" 2>/dev/null || true)"
          fi
          if [ -z "$__atheriz_pcomm" ] && command -v ps >/dev/null 2>&1; then
            __atheriz_pcomm="$(ps -p "$PPID" -o comm= 2>/dev/null | tr -d '[:space:]' || true)"
          fi
          case "$__atheriz_pcomm" in
            *fish) echo fish ;;
            *bash) echo bash ;;
            *zsh) echo zsh ;;
            *)
              if [ -n "${SHELL:-}" ] && command -v "$SHELL" >/dev/null 2>&1; then echo "$SHELL"; fi
              ;;
          esac
          unset __atheriz_pcomm || true
        }
        if [ -n "${BASH_SOURCE:-}" ] && [ "${BASH_SOURCE[0]}" != "$0" ]; then
          __atheriz_me="${BASH_SOURCE[0]}"
          __atheriz_sh=bash
        elif [ -n "${ZSH_VERSION:-}" ]; then
          __atheriz_me="$(eval 'print -r -- ${(%):-%x}')"
          __atheriz_sh=bash
          case "${ZSH_EVAL_CONTEXT:-}" in *:file) ;; *) __atheriz_me="" ;; esac
        else
          __atheriz_me=""
          __atheriz_sh=bash
        fi
        if [ -n "${__atheriz_me:-}" ] && [ -f "$__atheriz_me" ]; then
          ATHERIZ_SOURCED_CHILD=1 "$__atheriz_sh" "$__atheriz_me" "$@"
          __atheriz_src_rc=$?
          if [ $__atheriz_src_rc -eq 0 ] && [ "${1:-}" = "new" ]; then
            __atheriz_land_in_new_game "$@"
          fi
          unset __atheriz_me __atheriz_sh __atheriz_landed_dir || true
          return $__atheriz_src_rc
        fi
        unset __atheriz_me __atheriz_sh __atheriz_src_rc __atheriz_landed_dir 2>/dev/null || true
        set -euo pipefail
        GAME_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
        ENGINE_ROOT="${ATHERIZ_ROOT:-}"
        if [ -z "$ENGINE_ROOT" ] || [ ! -f "$ENGINE_ROOT/src/Atheriz.Server/Atheriz.Server.csproj" ]; then
          dir="$GAME_DIR"
          depth=0
          while [ "$depth" -lt 12 ]; do
            if [ -f "$dir/src/Atheriz.Server/Atheriz.Server.csproj" ]; then ENGINE_ROOT="$dir"; break; fi
            parent="$(dirname "$dir")"
            if [ "$parent" = "$dir" ]; then break; fi
            dir="$parent"
            depth=$((depth + 1))
          done
        fi
        if [ -z "$ENGINE_ROOT" ] || [ ! -f "$ENGINE_ROOT/src/Atheriz.Server/Atheriz.Server.csproj" ]; then
          ENGINE_ROOT="__ATHERIZ_ENGINE_ROOT__"
        fi
        if [ -f "$ENGINE_ROOT/src/Atheriz.Server/Atheriz.Server.csproj" ]; then
          export ATHERIZ_ROOT="$ENGINE_ROOT"
        fi
        HOST_PROJECT="$GAME_DIR/__GAME_NAME__.Host.csproj"
        if [ "${1:-}" = "new" ]; then
          # `new` drops you in the created game on success: this child cannot
          # move your shell, so on an interactive terminal it execs a fresh
          # shell rooted there instead — `exit` takes you back to the shell
          # you ran this from. Non-tty runs, test harnesses
          # (ATHERIZ_NO_SUBSHELL), and the sourced-child run just report.
          __atheriz_new_rc=0
          __atheriz_came_from="$PWD"
          if [ -f "$HOST_PROJECT" ]; then
            if ! dotnet build "$HOST_PROJECT" -c Release --nologo; then
              echo "error: game host build failed; the previous server was not started" >&2
              exit 1
            fi
            HOST_DLL="$GAME_DIR/bin/Release/net11.0/__GAME_NAME__.Host.dll"
            if [ -f "$HOST_DLL" ]; then
              dotnet "$HOST_DLL" "$@" || __atheriz_new_rc=$?
            else
              "$ENGINE_ROOT/atheriz.sh" "$@" || __atheriz_new_rc=$?
            fi
          else
            "$ENGINE_ROOT/atheriz.sh" "$@" || __atheriz_new_rc=$?
          fi
          __atheriz_land_in_new_game "$@"
          if [ -n "$__atheriz_landed_dir" ] && [ -z "${ATHERIZ_SOURCED_CHILD:-}" ] && [ -z "${ATHERIZ_NO_SUBSHELL:-}" ] && [ -t 0 ] && { [ $__atheriz_new_rc -eq 0 ] || __atheriz_saw_foreground "$@"; }; then
            __atheriz_sh="$(__atheriz_new_shell)"
            if [ -n "$__atheriz_sh" ] && command -v "$__atheriz_sh" >/dev/null 2>&1; then
              echo "Entering a new $__atheriz_sh in $__atheriz_landed_dir (exit to return to $__atheriz_came_from)..."
              exec "$__atheriz_sh"
            fi
          fi
          exit $__atheriz_new_rc
        fi
        if [ -f "$HOST_PROJECT" ]; then
          # A running gateway owns the build for both restart and reload.
          command="${1:-}"
          if [ "$command" = restart ] && [ -f "$GAME_DIR/save/gateway.pid" ]; then
            command=reload
          fi
          case "$command" in
            start|restart|reset|new)
              if ! dotnet build "$HOST_PROJECT" -c Release --nologo; then
                echo "error: game host build failed; the previous server was not started" >&2
                exit 1
              fi
              ;;
          esac
          HOST_DLL="$GAME_DIR/bin/Release/net11.0/__GAME_NAME__.Host.dll"
          if [ -f "$HOST_DLL" ]; then
            exec dotnet "$HOST_DLL" "$@"
          fi
          # No host binary yet (a fresh `new` scaffolds but never builds
          # it): commands that need game code still refuse, while
          # bootstrap-free commands (stop, reload, create, deploy, test)
          # fall through to the engine launcher below instead of
          # stranding the operator with a build they did not ask for.
          case "$command" in
            start|restart|reset|new|setup|takeover)
              echo "error: game host is not built; run ./build.sh first" >&2
              exit 1
              ;;
            *)
              echo "note: game host is not built; running '${1:-}' on the engine" >&2
              ;;
          esac
        fi
        if [ ! -f "$ENGINE_ROOT/atheriz.sh" ]; then
          echo "error: engine launcher not found under '$ENGINE_ROOT' (set ATHERIZ_ROOT to the engine checkout)" >&2
          exit 1
        fi
        exec "$ENGINE_ROOT/atheriz.sh" "$@"
        """.Replace("__GAME_NAME__", gameName).Replace("__ATHERIZ_ENGINE_ROOT__", (engineRoot ?? "").Replace('\\', '/')) + "\n";
    private static string CmdWrapper(string engineRoot, string gameName) => """
        @echo off
        setlocal DisableDelayedExpansion
        REM Auto-generated by `atheriz.cmd new` — per-game launcher. Forwards every
        REM command to the engine launcher; the game folder (current directory) is
        REM never changed. Override the engine location with ATHERIZ_ROOT.
        REM Engine resolution: ATHERIZ_ROOT wins, then an upward search for the
        REM engine checkout (covers moved/copied game folders), then the
        REM absolute path baked in at `new` time.
        set "GAME_DIR=%~dp0"
        if "%GAME_DIR:~-1%"=="\" set "GAME_DIR=%GAME_DIR:~0,-1%"
        set "ENGINE_ROOT="
        if defined ATHERIZ_ROOT if exist "%ATHERIZ_ROOT%\src\Atheriz.Server\Atheriz.Server.csproj" set "ENGINE_ROOT=%ATHERIZ_ROOT%"
        if not defined ENGINE_ROOT call :find_upward_root
        if not defined ENGINE_ROOT call :find_baked_root
        :engine_found
        if exist "%ENGINE_ROOT%\src\Atheriz.Server\Atheriz.Server.csproj" set "ATHERIZ_ROOT=%ENGINE_ROOT%"
        REM `new` lands the shell in the created game on success, so it runs
        REM as a child (never exec below); every other verb runs the host
        REM or the engine launcher as a child too (batch shares the
        REM interactive interpreter, so cd persists without exec).
        if /i "%~1"=="new" goto :run_new
        if not exist "%GAME_DIR%\__GAME_NAME__.Host.csproj" goto :engine_dispatch
        if /i "%~1"=="start" goto :build_host
        if /i "%~1"=="restart" if exist "%GAME_DIR%\save\gateway.pid" goto :host_dispatch
        if /i "%~1"=="restart" goto :build_host
        if /i "%~1"=="reset" goto :build_host
        goto :host_dispatch
        :build_host
        dotnet build "%GAME_DIR%\__GAME_NAME__.Host.csproj" -c Release --nologo
        if errorlevel 1 (
          echo error: game host build failed; the previous server was not started 1>&2
          exit /b 1
        )
        :host_dispatch
        set "HOST_DLL=%GAME_DIR%\bin\Release\net11.0\__GAME_NAME__.Host.dll"
        if exist "%HOST_DLL%" goto :run_host
        if /i "%~1"=="start" goto :host_required
        if /i "%~1"=="restart" if exist "%GAME_DIR%\save\gateway.pid" goto :engine_dispatch
        if /i "%~1"=="restart" goto :host_required
        if /i "%~1"=="reset" goto :host_required
        if /i "%~1"=="setup" goto :host_required
        if /i "%~1"=="takeover" goto :host_required
        echo note: game host is not built; running '%~1' on the engine 1>&2
        goto :engine_dispatch
        :run_host
        dotnet "%HOST_DLL%" %*
        exit /b %errorlevel%
        :host_required
        echo error: game host is not built; run ./build.cmd first 1>&2
        exit /b 1
        :engine_dispatch
        if not exist "%ENGINE_ROOT%\atheriz.cmd" (
          echo error: engine launcher not found under '%ENGINE_ROOT%' ^(set ATHERIZ_ROOT to the engine checkout^) 1>&2
          exit /b 1
        )
        call "%ENGINE_ROOT%\atheriz.cmd" %*
        if not errorlevel 1 call :cd_after_new %*
        exit /b %errorlevel%
        :run_new
        REM Child-run `new` (never exec): build the host first when present,
        REM run host or engine below, then cd into the created game.
        set "ATHERIZ_RC=0"
        if not exist "%GAME_DIR%\__GAME_NAME__.Host.csproj" goto :run_new_engine
        dotnet build "%GAME_DIR%\__GAME_NAME__.Host.csproj" -c Release --nologo
        if errorlevel 1 (
          echo error: game host build failed; the previous server was not started 1>&2
          exit /b 1
        )
        set "HOST_DLL=%GAME_DIR%\bin\Release\net11.0\__GAME_NAME__.Host.dll"
        if not exist "%HOST_DLL%" goto :run_new_engine
        dotnet "%HOST_DLL%" %*
        if errorlevel 1 set "ATHERIZ_RC=1"
        goto :after_new_run
        :run_new_engine
        call "%ENGINE_ROOT%\atheriz.cmd" %*
        if errorlevel 1 set "ATHERIZ_RC=1"
        :after_new_run
        if "%ATHERIZ_RC%"=="0" call :cd_after_new %*
        exit /b %ATHERIZ_RC%
        :find_upward_root
        set "DIR=%GAME_DIR%"
        set "DEPTH=0"
        :find_upward_loop
        if exist "%DIR%\src\Atheriz.Server\Atheriz.Server.csproj" (
          set "ENGINE_ROOT=%DIR%"
          exit /b 0
        )
        for %%p in ("%DIR%\..") do set "PARENT=%%~fp"
        if "%PARENT%"=="%DIR%" exit /b 0
        set "DIR=%PARENT%"
        set /a DEPTH+=1
        if %DEPTH% lss 12 goto :find_upward_loop
        exit /b 0
        :find_baked_root
        set "ENGINE_ROOT=__ATHERIZ_ENGINE_ROOT__"
        if exist "%ENGINE_ROOT%\src\Atheriz.Server\Atheriz.Server.csproj" exit /b 0
        set "ENGINE_ROOT="
        exit /b 0
        :cd_after_new
        REM Only `new` moves the shell; every other verb returns immediately.
        REM Finds the folder (first bare token after the verb, skipping flags
        REM and flag values) and cds there on success. Batch files run by the
        REM interactive interpreter share it, so cd persists for the normal
        REM `atheriz new <folder>` use. (A `cmd /c` child still cannot move its
        REM parent; nothing can fix that.)
        if /i not "%~1"=="new" exit /b 0
        set "CD_DIR="
        set "CD_SKIP="
        set "CD_GOT_VERB="
        for %%A in (%*) do call :cd_pick "%%~A"
        set "CD_GOT_VERB="
        set "CD_SKIP="
        set "CD_T="
        if not defined CD_DIR exit /b 0
        if not exist "%CD_DIR%\" exit /b 0
        cd /d "%CD_DIR%"
        set "CD_DIR="
        exit /b 0
        :cd_pick
        if not defined CD_GOT_VERB (
          set "CD_GOT_VERB=1"
          exit /b 0
        )
        if defined CD_SKIP (
          set "CD_SKIP="
          exit /b 0
        )
        if defined CD_DIR exit /b 0
        if "%~1"=="--port" (
          set "CD_SKIP=1"
          exit /b 0
        )
        if "%~1"=="-p" (
          set "CD_SKIP=1"
          exit /b 0
        )
        if "%~1"=="--host" (
          set "CD_SKIP=1"
          exit /b 0
        )
        if "%~1"=="--telnet-port" (
          set "CD_SKIP=1"
          exit /b 0
        )
        set "CD_T=%~1"
        if "%CD_T:~0,1%"=="-" exit /b 0
        set "CD_DIR=%~1"
        exit /b 0
        """.Replace("__GAME_NAME__", gameName).Replace("__ATHERIZ_ENGINE_ROOT__", engineRoot ?? "") + "\n";
    // Per-game PowerShell launcher: same forwarder contract as ShWrapper /
    // CmdWrapper (ATHERIZ_ROOT override, upward search, baked absolute
    // fallback, game folder stays CWD). Written with LF endings like
    // every template here — PowerShell parses LF and CRLF alike.
    private static string PsWrapper(string engineRoot, string gameName) => """
        # Auto-generated by `atheriz.ps1 new` — per-game launcher. Forwards every
        # command to the engine launcher; the game folder (current directory) is
        # never changed. Override the engine location with $env:ATHERIZ_ROOT.
        $gameDir = $PSScriptRoot
        if ([string]::IsNullOrEmpty($gameDir)) { $gameDir = Split-Path -Parent $MyInvocation.MyCommand.Path }
        $engineRoot = $env:ATHERIZ_ROOT
        $serverProject = if ([string]::IsNullOrEmpty($engineRoot)) { $null } else { Join-Path $engineRoot 'src/Atheriz.Server/Atheriz.Server.csproj' }
        if ([string]::IsNullOrEmpty($engineRoot) -or -not (Test-Path $serverProject -PathType Leaf)) {
          $dir = $gameDir
          $depth = 0
          while ($depth -lt 12) {
            if (Test-Path (Join-Path $dir 'src/Atheriz.Server/Atheriz.Server.csproj')) { $engineRoot = $dir; break }
            $parent = Split-Path -Parent $dir
            if ([string]::IsNullOrEmpty($parent) -or ($parent -ceq $dir)) { break }
            $dir = $parent
            $depth++
          }
        }
        $serverProject = $null
        if (-not [string]::IsNullOrEmpty($engineRoot)) { $serverProject = Join-Path $engineRoot 'src/Atheriz.Server/Atheriz.Server.csproj' }
        if ([string]::IsNullOrEmpty($engineRoot) -or -not (Test-Path $serverProject -PathType Leaf)) {
          $engineRoot = '__ATHERIZ_ENGINE_ROOT__'
        }
        if (-not [string]::IsNullOrEmpty($engineRoot) -and (Test-Path (Join-Path $engineRoot 'src/Atheriz.Server/Atheriz.Server.csproj') -PathType Leaf)) {
          $env:ATHERIZ_ROOT = $engineRoot
        }
        function Move-ToNewGame {
          param([string[]] $ServerArgs)
          # Only `new` moves the location, and only on success. The folder
          # is the first bare token after the verb (flags and flag values
          # skipped). Set-Location in a script persists for the interactive
          # caller, so `./atheriz.ps1 new <folder>` lands there.
          if (($null -eq $ServerArgs) -or ($ServerArgs.Count -lt 2)) { return }
          if ($ServerArgs[0].ToLowerInvariant() -ne 'new') { return }
          $valueFlags = @('--port', '-p', '--host', '--telnet-port')
          $booleanFlags = @('--overwrite', '--force', '--foreground', '-f')
          $skip = ''
          $dir = ''
          $literal = $false
          foreach ($a in $ServerArgs[1..($ServerArgs.Count - 1)]) {
              if ($skip -eq 'value') { $skip = ''; continue }
              if ($skip -eq 'bool') {
                  $skip = ''
                  if ($a -in @('true', 'false')) { continue }
              }
              if (-not $literal) {
                  if ($a -in @('--help', '-h', '-?', '/h', '/?')) { return }
                  if ($a -eq '--') { $literal = $true; continue }
                  if ($a -in $valueFlags) { $skip = 'value'; continue }
                  if ($a -in $booleanFlags) { $skip = 'bool'; continue }
                  if ($a.StartsWith('-')) { continue }
              }
              if ($dir -eq '') { $dir = $a }
          }
          if (($dir -ne '') -and (Test-Path $dir -PathType Container)) { Set-Location $dir }
        }
        $hostProject = Join-Path $gameDir '__GAME_NAME__.Host.csproj'
        if (Test-Path $hostProject -PathType Leaf) {
          $command = if ($args.Count -gt 0) { $args[0] } else { '' }
          $gatewayRestart = $command -eq 'restart' -and (Test-Path (Join-Path $gameDir 'save/gateway.pid'))
          if (-not $gatewayRestart -and @('start', 'restart', 'reset', 'new') -contains $command) {
            & dotnet build $hostProject -c Release --nologo
            if ($LASTEXITCODE -ne 0) {
              [Console]::Error.WriteLine('error: game host build failed; the previous server was not started')
              exit 1
            }
          }
          $hostDll = Join-Path $gameDir 'bin/Release/net11.0/__GAME_NAME__.Host.dll'
          if (Test-Path $hostDll -PathType Leaf) {
            & dotnet $hostDll @args
            if ($LASTEXITCODE -eq 0) { Move-ToNewGame -ServerArgs $args }
            exit $LASTEXITCODE
          }
          # No host binary yet (a fresh `new` scaffolds but never builds
          # it): commands that need game code still refuse, while
          # bootstrap-free commands (stop, reload, create, deploy, test)
          # fall through to the engine launcher below instead of
          # stranding the operator with a build they did not ask for.
          if (-not $gatewayRestart -and @('start', 'restart', 'reset', 'new', 'setup', 'takeover') -contains $command) {
            [Console]::Error.WriteLine('error: game host is not built; run ./build.ps1 first')
            exit 1
          }
          [Console]::Error.WriteLine("note: game host is not built; running '$command' on the engine")
        }
        $launcher = Join-Path $engineRoot 'atheriz.ps1'
        if (-not (Test-Path $launcher -PathType Leaf)) {
          [Console]::Error.WriteLine("error: engine launcher not found under '$engineRoot' (set ATHERIZ_ROOT to the engine checkout)")
          exit 1
        }
        & $launcher @args
        if ($LASTEXITCODE -eq 0) { Move-ToNewGame -ServerArgs $args }
        exit $LASTEXITCODE
        """.Replace("__GAME_NAME__", gameName).Replace("__ATHERIZ_ENGINE_ROOT__", (engineRoot ?? "").Replace("'", "''")) + "\n";
    // Per-game fish wrapper: same `atheriz new` folder-landing contract as
    // Per-game fish wrapper: same `atheriz new` folder-landing contract as
    // the sh/cmd/ps1 launchers, for fish shells (which cannot source bash).
    // Identical in every game folder: it wraps the sibling atheriz.sh.
    private static string FishWrapper() => """
        # atheriz fish wrapper: `source ./atheriz.fish` once per session (or from
        # ~/.config/fish/config.fish), then `atheriz new test` moves you into the
        # created game. A plain `./atheriz.sh new` can never move your shell
        # (child-process boundary); this function runs the launcher and cds into
        # a freshly created game folder on success.
        function atheriz
            # Same contract as the engine wrapper: resolve the sibling
            # launcher from this file's own directory so `cd`-ing away
            # after sourcing keeps running this game's atheriz.sh.
            set -l src (status filename 2>/dev/null)
            set -l launcher ./atheriz.sh
            if test -n "$src"
                set -l here (dirname "$src" 2>/dev/null)
                if test -n "$here" -a -f "$here/atheriz.sh"
                    set launcher "$here/atheriz.sh"
                end
            end
            $launcher $argv
            set -l rc $status
            if test $rc -eq 0 -a (count $argv) -ge 2 -a "$argv[1]" = new
                set -l dir ""
                set -l skip ""
                set -l literal 0
                for a in $argv[2..-1]
                    if test "$skip" = value
                        set skip ""
                        continue
                    end
                    if test "$skip" = bool
                        set skip ""
                        if contains -- (string lower -- "$a") true false
                            continue
                        end
                    end
                    if test $literal -eq 0
                        if contains -- "$a" --help -h '-?' /h '/?'
                            return $rc
                        end
                        switch "$a"
                            case --
                                set literal 1
                                continue
                            case --port -p --host --telnet-port
                                set skip value
                                continue
                            case --overwrite --force --foreground -f
                                set skip bool
                                continue
                            case '-*'
                                continue
                        end
                    end
                    if test -z "$dir"
                        set dir "$a"
                    end
                end
                if test -n "$dir" -a -d "$dir"
                    cd "$dir"
                end
            end
            return $rc
        end
        """;
    // Per-game builds: `dotnet build -c Release` the engine server first when
    // its dll is missing or older than the engine sources (a stale server
    // runs an older Atheriz.Core than the fresh plugin, and exact-version
    // unification drops the game to 0 replacements), then the game plugin
    // (reload discovers the Release dll, falling back to Debug) plus a
    // webclient redeploy into this game via the engine server's own
    // `deploy game` verb (the server dll is rebuilt just above, so the
    // verb is always present). Default runs all three steps; --no-engine
    // trusts the current server dll, --no-web is game-only, --web is
    // web-only, --reload forwards to the sibling atheriz wrapper so a
    // running server checks the fresh build and applies the game update
    // (loud failure when no server runs — a build must not mask that).
    // Engine resolution mirrors
    // the launchers, except the baked fallback is the relative path above.
    private static string BuildSh(string gameName, string engineRel) => """
        #!/usr/bin/env bash
        # Auto-generated by `atheriz.sh new` — per-game build. Rebuilds the
        # engine server (Release) when it is older than the engine sources,
        # then the game plugin (Release), and rebuilds (when stale) + redeploys the webclient into
        # this game's web/ folder.
        # Usage: ./build.sh [--no-web] [--web] [--reload] [--no-engine]
        #   (no flags)  build the server (when stale) AND the plugin AND rebuild (when stale) + redeploy the webclient
        #   --no-web    plugin only (skip web redeploy)
        #   --web       web redeploy only (skip plugin build)
        #   --reload    after a successful build, ask the running server to check
        #               (it applies the game update; fails loudly if no server runs)
        #   --no-engine skip the engine freshness check (trust the current server dll)
        # Engine resolution: ATHERIZ_ROOT wins, then an upward search for the
        # engine checkout, then the relative path baked in at `new` time.
        set -euo pipefail
        GAME_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
        ENGINE_ROOT="${ATHERIZ_ROOT:-}"
        if [ -z "$ENGINE_ROOT" ]; then
          dir="$GAME_DIR"
          depth=0
          while [ "$depth" -lt 12 ]; do
            if [ -f "$dir/src/Atheriz.Server/Atheriz.Server.csproj" ]; then ENGINE_ROOT="$dir"; break; fi
            parent="$(dirname "$dir")"
            if [ "$parent" = "$dir" ]; then break; fi
            dir="$parent"
            depth=$((depth + 1))
          done
        fi
        if [ -z "$ENGINE_ROOT" ]; then ENGINE_ROOT="$GAME_DIR/__ATHERIZ_ENGINE_REL__"; fi
        SERVER_CSPROJ="$ENGINE_ROOT/src/Atheriz.Server/Atheriz.Server.csproj"
        SERVER_DLL="$ENGINE_ROOT/src/Atheriz.Server/bin/Release/net11.0/Atheriz.Server.dll"
        # True (0) when the server Release dll is missing or any engine
        # source is newer than it. A stale server runs an older Atheriz.Core
        # than the plugin about to build, and the loader unifies engine
        # assemblies by exact version — so the fresh plugin loads with 0
        # replacements and the game boots engine-only. Build outputs
        # (bin/obj) never count as sources.
        engine_stale() {
          if [ ! -f "$SERVER_DLL" ]; then return 0; fi
          if [ ! -f "$SERVER_CSPROJ" ]; then return 1; fi
          if [ "$SERVER_CSPROJ" -nt "$SERVER_DLL" ]; then return 0; fi
          if [ -f "$ENGINE_ROOT/Directory.Build.props" ] && [ "$ENGINE_ROOT/Directory.Build.props" -nt "$SERVER_DLL" ]; then return 0; fi
          if [ -f "$ENGINE_ROOT/Directory.Packages.props" ] && [ "$ENGINE_ROOT/Directory.Packages.props" -nt "$SERVER_DLL" ]; then return 0; fi
          if [ -f "$ENGINE_ROOT/global.json" ] && [ "$ENGINE_ROOT/global.json" -nt "$SERVER_DLL" ]; then return 0; fi
          if find "$ENGINE_ROOT/src" -type d \( -name bin -o -name obj \) -prune -o -type f \( -name '*.cs' -o -name '*.csproj' \) -newer "$SERVER_DLL" -print -quit 2>/dev/null | grep -q .; then
            return 0
          fi
          return 1
        }
        usage() {
          echo "Usage: ./build.sh [--no-web] [--web] [--reload] [--no-engine]"
          echo "  (no flags)  build the server (when stale) AND the plugin AND rebuild (when stale) + redeploy the webclient"
          echo "  --no-web    plugin only"
          echo "  --web       web redeploy only"
          echo "  --reload    reload the running server after a successful build"
          echo "  --no-engine skip the engine freshness check"
        }
        DO_BUILD=1
        DO_WEB=1
        DO_RELOAD=0
        DO_ENGINE=1
        for arg in "$@"; do
          case "$arg" in
            --no-web) DO_WEB=0 ;;
            --web) DO_BUILD=0 ;;
            --reload) DO_RELOAD=1 ;;
            --no-engine) DO_ENGINE=0 ;;
            --help|-h) usage; exit 0 ;;
            *) echo "error: unknown arg: $arg" >&2; usage >&2; exit 1 ;;
          esac
        done
        if [ "$DO_BUILD" -eq 0 ] && [ "$DO_WEB" -eq 0 ]; then
          echo "error: --no-web and --web together leave nothing to do" >&2
          exit 1
        fi
        CSPROJ="$GAME_DIR/__GAME_NAME__.csproj"
        if [ "$DO_BUILD" -eq 1 ]; then
          if ! command -v dotnet >/dev/null 2>&1; then
            echo "error: dotnet SDK required (see engine global.json)" >&2
            exit 1
          fi
          if [ ! -f "$CSPROJ" ]; then
            echo "error: game project not found: $CSPROJ" >&2
            exit 1
          fi
          if [ "$DO_ENGINE" -eq 1 ]; then
            if [ ! -f "$SERVER_CSPROJ" ]; then
              echo "WARNING: engine sources not found ($SERVER_CSPROJ) - skipping server build." >&2
            elif engine_stale; then
              echo "Engine server is stale - rebuilding..."
              dotnet build "$SERVER_CSPROJ" -c Release
            else
              echo "Engine server is up to date - skipping."
            fi
          fi
          dotnet build "$CSPROJ" -c Release
          HOST_PROJECT="$GAME_DIR/__GAME_NAME__.Host.csproj"
          if [ ! -f "$HOST_PROJECT" ]; then
            echo "error: game host project not found: $HOST_PROJECT" >&2
            exit 1
          fi
          dotnet build "$HOST_PROJECT" -c Release
        fi
        if [ "$DO_WEB" -eq 1 ]; then
          if [ ! -f "$SERVER_DLL" ]; then
            echo "error: engine server dll not found: $SERVER_DLL (build the engine first)" >&2
            exit 1
          fi
          dotnet "$SERVER_DLL" deploy game --web-root "$GAME_DIR/web"
        fi
        if [ "$DO_RELOAD" -eq 1 ]; then
          if [ ! -f "$GAME_DIR/atheriz.sh" ]; then
            echo "error: per-game launcher missing: $GAME_DIR/atheriz.sh" >&2
            exit 1
          fi
          "$GAME_DIR/atheriz.sh" reload
        fi
        echo "Build complete."
        """.Replace("__GAME_NAME__", gameName).Replace("__ATHERIZ_ENGINE_REL__", (engineRel ?? "").Replace('\\', '/')) + "\n";
    private static string BuildCmd(string gameName, string engineRel) => """
        @echo off
        REM Auto-generated by `atheriz.cmd new` — per-game build. Rebuilds the
        REM engine server (Release) when it is older than the engine sources,
        REM then the game plugin (Release), and rebuilds (when stale) + redeploys the webclient into
        REM this game's web/ folder.
        REM Usage: build.cmd [--no-web] [--web] [--reload] [--no-engine]
        REM   (no flags)  build the server (when stale) AND the plugin AND rebuild (when stale) + redeploy the webclient
        REM   --no-web    plugin only (skip web redeploy)
        REM   --web       web redeploy only (skip plugin build)
        REM   --reload    after a successful build, ask the running server to check
        REM               (it applies the game update; fails loudly if no server runs)
        REM   --no-engine skip the engine freshness check (trust the current server dll)
        REM Engine resolution: ATHERIZ_ROOT wins, then an upward search for the
        REM engine checkout, then the relative path baked in at `new` time.
        REM Plain setlocal: delayed expansion is not needed (and would corrupt
        REM a game path containing `!`).
        setlocal
        set "GAME_DIR=%~dp0"
        if "%GAME_DIR:~-1%"=="\" set "GAME_DIR=%GAME_DIR:~0,-1%"
        set "ENGINE_ROOT="
        if defined ATHERIZ_ROOT set "ENGINE_ROOT=%ATHERIZ_ROOT%"
        if not defined ENGINE_ROOT call :find_upward_root
        if not defined ENGINE_ROOT call :find_baked_root
        if not defined ENGINE_ROOT (
          echo error: engine checkout not found ^(set ATHERIZ_ROOT to the engine checkout^) 1>&2
          exit /b 1
        )
        set "DO_BUILD=1"
        set "DO_WEB=1"
        set "DO_RELOAD=0"
        set "DO_ENGINE=1"
        set "SERVER_CSPROJ=%ENGINE_ROOT%\src\Atheriz.Server\Atheriz.Server.csproj"
        set "SERVER_DLL=%ENGINE_ROOT%\src\Atheriz.Server\bin\Release\net11.0\Atheriz.Server.dll"
        :parse
        if "%~1"=="" goto :parsed
        if /i "%~1"=="--no-web" ( set "DO_WEB=0" ) else if /i "%~1"=="--web" ( set "DO_BUILD=0" ) else if /i "%~1"=="--reload" ( set "DO_RELOAD=1" ) else if /i "%~1"=="--no-engine" ( set "DO_ENGINE=0" ) else if /i "%~1"=="--help" ( call :usage & exit /b 0 ) else ( echo error: unknown arg: %~1 1>&2 & exit /b 1 )
        shift
        goto :parse
        :parsed
        if "%DO_BUILD%"=="0" if "%DO_WEB%"=="0" (
          echo error: --no-web and --web together leave nothing to do 1>&2
          exit /b 1
        )
        if "%DO_BUILD%"=="1" (
          where dotnet >nul 2>nul
          if errorlevel 1 ( echo error: dotnet SDK required 1>&2 & exit /b 1 )
          if not exist "%GAME_DIR%\__GAME_NAME__.csproj" ( echo error: game project not found: %GAME_DIR%\__GAME_NAME__.csproj 1>&2 & exit /b 1 )
          if "%DO_ENGINE%"=="1" (
            call :ensure_engine
            if errorlevel 1 exit /b 1
          )
          dotnet build "%GAME_DIR%\__GAME_NAME__.csproj" -c Release
          if errorlevel 1 exit /b 1
          if not exist "%GAME_DIR%\__GAME_NAME__.Host.csproj" ( echo error: game host project not found 1>&2 & exit /b 1 )
          dotnet build "%GAME_DIR%\__GAME_NAME__.Host.csproj" -c Release
          if errorlevel 1 exit /b 1
        )
        if "%DO_WEB%"=="1" (
          if not exist "%SERVER_DLL%" ( echo error: engine server dll not found: %SERVER_DLL% ^(build the engine first^) 1>&2 & exit /b 1 )
          dotnet "%SERVER_DLL%" deploy game --web-root "%GAME_DIR%\web"
          if errorlevel 1 exit /b 1
        )
        if "%DO_RELOAD%"=="1" (
          if not exist "%GAME_DIR%\atheriz.cmd" ( echo error: per-game launcher missing: %GAME_DIR%\atheriz.cmd 1>&2 & exit /b 1 )
          call "%GAME_DIR%\atheriz.cmd" reload
          if errorlevel 1 exit /b 1
        )
        echo Build complete.
        exit /b 0
        :usage
        echo Usage: build.cmd [--no-web] [--web] [--reload] [--no-engine]
        echo   (no flags)  build the server (when stale) AND the plugin AND rebuild (when stale) + redeploy the webclient
        echo   --no-web    plugin only
        echo   --web       web redeploy only
        echo   --reload    reload the running server after a successful build
        echo   --no-engine skip the engine freshness check
        exit /b 0
        :ensure_engine
        REM Rebuilds the engine server (Release) when its dll is missing or
        REM any engine source is newer than it. A stale server runs an older
        REM Atheriz.Core than the plugin about to build, and the loader
        REM unifies engine assemblies by exact version - so the fresh plugin
        REM loads with 0 replacements and the game boots engine-only.
        REM Without PowerShell there is no mtime comparison, so rebuild.
        if not exist "%SERVER_CSPROJ%" (
          echo WARNING: engine sources not found - skipping server build. 1>&2
          exit /b 0
        )
        if not exist "%SERVER_DLL%" goto :do_engine_build
        where powershell >nul 2>nul
        if errorlevel 1 goto :do_engine_build
        REM Paths reach PowerShell through the environment ($env:SERVER_DLL /
        REM $env:ENGINE_ROOT), never pasted into the command text: quotes,
        REM %, !, & and spaces in the checkout path stay harmless.
        powershell -NoProfile -Command "$d=(Get-Item -LiteralPath $env:SERVER_DLL).LastWriteTimeUtc; $f=Get-ChildItem -LiteralPath (Join-Path $env:ENGINE_ROOT 'src') -Recurse -File -Include *.cs,*.csproj -ErrorAction SilentlyContinue | Where-Object { $_.FullName -notlike '*\bin\*' -and $_.FullName -notlike '*\obj\*' }; $f+=Get-ChildItem -LiteralPath $env:ENGINE_ROOT -File -ErrorAction SilentlyContinue | Where-Object { ($_.Name -eq 'Directory.Build.props') -or ($_.Name -eq 'Directory.Packages.props') -or ($_.Name -eq 'global.json') }; $n=$f | Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1; if ($n -ne $null -and $n.LastWriteTimeUtc -gt $d) { exit 1 } else { exit 0 }"
        if errorlevel 1 goto :do_engine_build
        echo Engine server is up to date - skipping.
        exit /b 0
        :do_engine_build
        echo Engine server is stale - rebuilding...
        dotnet build "%SERVER_CSPROJ%" -c Release
        if errorlevel 1 exit /b 1
        exit /b 0
        :find_upward_root
        REM Upward search for the engine checkout (covers moved/copied game
        REM folders): the same 12-deep rule as build.sh/build.ps1 and the
        REM launchers.
        set "DIR=%GAME_DIR%"
        set "DEPTH=0"
        :find_upward_loop
        if exist "%DIR%\src\Atheriz.Server\Atheriz.Server.csproj" (
          set "ENGINE_ROOT=%DIR%"
          exit /b 0
        )
        for %%p in ("%DIR%\..") do set "PARENT=%%~fp"
        if "%PARENT%"=="%DIR%" exit /b 0
        set "DIR=%PARENT%"
        set /a DEPTH+=1
        if %DEPTH% lss 12 goto :find_upward_loop
        exit /b 0
        :find_baked_root
        REM Relative path baked in at `new` time (moves with engine+game
        REM together). Only accepted when it actually holds the engine
        REM sources, so an empty or stale rel falls through instead of
        REM pinning a wrong directory.
        pushd "%GAME_DIR%\__ATHERIZ_ENGINE_REL__" 2>nul
        if errorlevel 1 exit /b 0
        for %%p in (.) do set "DIR=%%~fp"
        popd
        if exist "%DIR%\src\Atheriz.Server\Atheriz.Server.csproj" set "ENGINE_ROOT=%DIR%"
        exit /b 0
        """.Replace("__GAME_NAME__", gameName).Replace("__ATHERIZ_ENGINE_REL__", engineRel ?? "") + "\n";
    // Per-game PowerShell build: same contract as BuildSh (engine Release
    // freshness check, game plugin Release build, webclient redeploy via
    // the engine server's `deploy game` verb, optional reload through the
    // sibling per-game atheriz.ps1). Engine resolution mirrors PsWrapper,
    // except the baked fallback is the relative path from `new` time.
    private static string BuildPs1(string gameName, string engineRel) => """
        # Auto-generated by `atheriz.ps1 new` — per-game build. Rebuilds the
        # engine server (Release) when it is older than the engine sources,
        # then the game plugin (Release), and rebuilds (when stale) + redeploys the webclient into
        # this game's web/ folder.
        # Usage: ./build.ps1 [--no-web] [--web] [--reload] [--no-engine]
        #   (no flags)  build the server (when stale) AND the plugin AND rebuild (when stale) + redeploy the webclient
        #   --no-web    plugin only (skip web redeploy)
        #   --web       web redeploy only (skip plugin build)
        #   --reload    after a successful build, ask the running server to check
        #               (it applies the game update; fails loudly if no server runs)
        #   --no-engine skip the engine freshness check (trust the current server dll)
        # Engine resolution: $env:ATHERIZ_ROOT wins, then an upward search for
        # the engine checkout, then the relative path baked in at `new` time.
        $ErrorActionPreference = 'Stop'
        function Show-Usage {
          Write-Output 'Usage: ./build.ps1 [--no-web] [--web] [--reload] [--no-engine]'
          Write-Output '  (no flags)  build the server (when stale) AND the plugin AND rebuild (when stale) + redeploy the webclient'
          Write-Output '  --no-web    plugin only'
          Write-Output '  --web       web redeploy only'
          Write-Output '  --reload    reload the running server after a successful build'
          Write-Output '  --no-engine skip the engine freshness check'
        }
        $gameDir = $PSScriptRoot
        if ([string]::IsNullOrEmpty($gameDir)) { $gameDir = Split-Path -Parent $MyInvocation.MyCommand.Path }
        $engineRoot = $env:ATHERIZ_ROOT
        if ([string]::IsNullOrEmpty($engineRoot)) {
          $dir = $gameDir
          $depth = 0
          while ($depth -lt 12) {
            if (Test-Path (Join-Path $dir 'src/Atheriz.Server/Atheriz.Server.csproj')) { $engineRoot = $dir; break }
            $parent = Split-Path -Parent $dir
            if ([string]::IsNullOrEmpty($parent) -or ($parent -ceq $dir)) { break }
            $dir = $parent
            $depth++
          }
        }
        if ([string]::IsNullOrEmpty($engineRoot)) { $engineRoot = Join-Path $gameDir '__ATHERIZ_ENGINE_REL__' }
        $serverCsproj = Join-Path $engineRoot 'src/Atheriz.Server/Atheriz.Server.csproj'
        $serverDll = Join-Path $engineRoot 'src/Atheriz.Server/bin/Release/net11.0/Atheriz.Server.dll'
        # True when the server Release dll is missing or any engine source
        # is newer than it (same rule as build.sh; bin/obj never count).
        function Test-EngineStale {
          if (-not (Test-Path $serverDll -PathType Leaf)) { return $true }
          if (-not (Test-Path $serverCsproj -PathType Leaf)) { return $false }
          $dllTime = (Get-Item $serverDll).LastWriteTimeUtc
          if ((Get-Item $serverCsproj).LastWriteTimeUtc -gt $dllTime) { return $true }
          foreach ($p in @((Join-Path $engineRoot 'Directory.Build.props'), (Join-Path $engineRoot 'Directory.Packages.props'), (Join-Path $engineRoot 'global.json'))) {
            if ((Test-Path $p -PathType Leaf) -and ((Get-Item $p).LastWriteTimeUtc -gt $dllTime)) { return $true }
          }
          $newer = @(Get-ChildItem -Path (Join-Path $engineRoot 'src/*') -Include *.cs,*.csproj -Recurse -File -ErrorAction SilentlyContinue | Where-Object { ($_.FullName -notlike '*\bin\*') -and ($_.FullName -notlike '*\obj\*') -and ($_.LastWriteTimeUtc -gt $dllTime) })
          return ($newer.Count -gt 0)
        }
        $doBuild = $true
        $doWeb = $true
        $doReload = $false
        $doEngine = $true
        foreach ($a in $args) {
          $k = $a.ToLowerInvariant()
          if ($k -eq '--no-web') { $doWeb = $false }
          elseif ($k -eq '--web') { $doBuild = $false }
          elseif ($k -eq '--reload') { $doReload = $true }
          elseif ($k -eq '--no-engine') { $doEngine = $false }
          elseif ($k -in @('--help', '-h', '-?', '/?')) { Show-Usage; exit 0 }
          else { [Console]::Error.WriteLine("error: unknown arg: $a"); Show-Usage; exit 1 }
        }
        if ((-not $doBuild) -and (-not $doWeb)) {
          [Console]::Error.WriteLine('error: --no-web and --web together leave nothing to do')
          exit 1
        }
        $csproj = Join-Path $gameDir '__GAME_NAME__.csproj'
        if ($doBuild) {
          if ($null -eq (Get-Command dotnet -ErrorAction SilentlyContinue)) {
            [Console]::Error.WriteLine('error: dotnet SDK required (see engine global.json)')
            exit 1
          }
          if (-not (Test-Path $csproj -PathType Leaf)) {
            [Console]::Error.WriteLine("error: game project not found: $csproj")
            exit 1
          }
          if ($doEngine) {
            if (-not (Test-Path $serverCsproj -PathType Leaf)) {
              [Console]::Error.WriteLine("WARNING: engine sources not found ($serverCsproj) - skipping server build.")
            }
            elseif (Test-EngineStale) {
              Write-Output 'Engine server is stale - rebuilding...'
              & dotnet build $serverCsproj -c Release
              if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
            }
            else {
              Write-Output 'Engine server is up to date - skipping.'
            }
          }
          & dotnet build $csproj -c Release
          if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
          $hostProject = Join-Path $gameDir '__GAME_NAME__.Host.csproj'
          if (-not (Test-Path $hostProject -PathType Leaf)) {
            [Console]::Error.WriteLine("error: game host project not found: $hostProject")
            exit 1
          }
          & dotnet build $hostProject -c Release
          if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        }
        if ($doWeb) {
          if (-not (Test-Path $serverDll -PathType Leaf)) {
            [Console]::Error.WriteLine("error: engine server dll not found: $serverDll (build the engine first)")
            exit 1
          }
          & dotnet $serverDll deploy game --web-root (Join-Path $gameDir 'web')
          if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        }
        if ($doReload) {
          $launcher = Join-Path $gameDir 'atheriz.ps1'
          if (-not (Test-Path $launcher -PathType Leaf)) {
            [Console]::Error.WriteLine("error: per-game launcher missing: $launcher")
            exit 1
          }
          & $launcher reload
        }
        Write-Output 'Build complete.'
        """.Replace("__GAME_NAME__", gameName).Replace("__ATHERIZ_ENGINE_REL__", (engineRel ?? "").Replace("'", "''").Replace('\\', '/')) + "\n";
    public static void CopyWebFolder(string destination, string? webSrc = null)
    {
        if (webSrc is not null)
        {
            if (!Directory.Exists(webSrc))
                throw new DirectoryNotFoundException($"Web folder not found at {webSrc}");
            var destWeb2 = Path.Combine(destination, "web");
            CopyDirectory(webSrc, destWeb2);
            return;
        }
        string? src = TryResolveWebSrc();
        var destWeb = Path.Combine(destination, "web");
        if (src is not null && Directory.Exists(src))
            CopyDirectory(src, destWeb);
        var wwwroot = TryResolveWwwRoot();
        if (wwwroot is not null && Directory.Exists(wwwroot))
        {
            var destStatic = Path.Combine(destWeb, "static");
            CopyDirectory(wwwroot, destStatic);
        }
        if (src is null && wwwroot is null)
            throw new DirectoryNotFoundException("Web folder not found (checked web/ and wwwroot)");
    }
    private static List<string> BuildAssetCandidates(string leaf, bool includeCwdLeaf, bool includeGrandparentLeaf)
    {
        var asmDir = Path.GetDirectoryName(typeof(GameTemplateGenerator).Assembly.Location) ?? AppContext.BaseDirectory;
        var cwd = Directory.GetCurrentDirectory();
        List<string> candidates =
        [
            Path.Combine(asmDir, leaf),
            Path.Combine(AppContext.BaseDirectory, leaf),
            Path.Combine(cwd, "src", "Atheriz.Server", leaf),
        ];
        if (includeCwdLeaf) candidates.Add(Path.Combine(cwd, leaf));
        candidates.Add(Path.Combine(asmDir, "..", leaf));
        if (includeGrandparentLeaf) candidates.Add(Path.Combine(asmDir, "..", "..", leaf));
        var cur = new DirectoryInfo(asmDir);
        for (int i = 0; i < 8 && cur is not null; i++) { candidates.Add(Path.Combine(cur.FullName, "src", "Atheriz.Server", leaf)); candidates.Add(Path.Combine(cur.FullName, leaf)); cur = cur.Parent; }
        cur = new DirectoryInfo(cwd);
        for (int i = 0; i < 8 && cur is not null; i++) { candidates.Add(Path.Combine(cur.FullName, "src", "Atheriz.Server", leaf)); cur = cur.Parent; }
        return candidates;
    }
    private static string? TryResolveWebSrc()
        => AssetPathResolver.ResolveCandidates(BuildAssetCandidates("web", includeCwdLeaf: true, includeGrandparentLeaf: true).Select(Path.GetFullPath));
    private static string? TryResolveWwwRoot()
        => AssetPathResolver.ResolveCandidates(BuildAssetCandidates("wwwroot", includeCwdLeaf: false, includeGrandparentLeaf: false).Select(Path.GetFullPath));
    private static void CopyDirectory(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var dir in Directory.GetDirectories(src, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(src, dir);
            Directory.CreateDirectory(Path.Combine(dst, rel));
        }
        foreach (var file in Directory.GetFiles(src, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(src, file);
            var dest = Path.Combine(dst, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest, true);
        }
    }
}

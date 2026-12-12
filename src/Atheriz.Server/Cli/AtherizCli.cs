using Atheriz.Server.Gateway;
using System.CommandLine;
using Atheriz.Core.Plugins;

namespace Atheriz.Server.Cli;

// Root command tree for the atheriz CLI. Every command is typed options and
// positional arguments with a Task<int> action — no string[] matcher, no
// exit-code static. Program exits with the returned code.
public static class AtherizCli
{
    private static Option<int?> PortOption() => new("--port", "-p")
    {
        Description = $"Override the webserver port (default: {new AtherizSettings().WebserverPort})"
    };

    private static Option<int?> TelnetPortOption() => new("--telnet-port")
    {
        Description = "Override the telnet port (default also honors ATHERIZ_TELNET_PORT)"
    };

    private static Option<string?> HostOption() => new("--host")
    {
        Description = "Override the host interface to bind to"
    };

    private static Option<bool> ForegroundOption() => new("--foreground", "-f")
    {
        Description = "Run the server in the foreground"
    };

    // Telnet default honors the environment when the flag is absent.
    public static int? TelnetPortOrEnv(int? flag)
    {
        if (flag is not null) return flag;
        var env = Environment.GetEnvironmentVariable("ATHERIZ_TELNET_PORT")
            ?? Environment.GetEnvironmentVariable("Atheriz__TelnetPort");
        return int.TryParse(env, out var ep) ? ep : null;
    }

    // Split glued short ports (-p1234 / -p=1234) into canonical tokens before
    // parsing, so every handler sees one shape. This is the only
    // pre-parse rewrite; everything else is System.CommandLine syntax.
    public static string[] NormalizeArgs(string[] a)
    {
        if (a.Any(v => IsGluedShortPort(v)))
        {
            var split = new List<string>(a.Length + 1);
            foreach (var v in a)
            {
                if (IsGluedShortPort(v))
                {
                    split.Add("-p");
                    split.Add(v[2] == '=' ? v.Substring(3) : v.Substring(2));
                }
                else split.Add(v);
            }
            return [.. split];
        }
        return a;
    }

    public static bool IsGluedShortPort(string v)
        => v.Length > 2 && v[0] == '-' && v[1] == 'p' && (v[2] == '=' || char.IsDigit(v[2]));

    public static RootCommand Build(IGameBootstrap? bootstrap = null)
    {
        var root = new RootCommand("AtheriZ - Text-based multiplayer game server");

        var start = new Command("start", "Start the AtheriZ server");
        var startPort = PortOption(); var startHost = HostOption(); var startTelnet = TelnetPortOption(); var startFg = ForegroundOption();
        var gateway = new Option<bool>("--gateway")
        {
            DefaultValueFactory = _ => true,
            Description = "Keep clients connected across reloads and restarts. Use --gateway false for direct hosting."
        };
        start.Options.Add(gateway);
        start.Options.Add(startPort); start.Options.Add(startHost); start.Options.Add(startTelnet); start.Options.Add(startFg);
        start.SetAction((ParseResult pr) => pr.GetValue(startFg)
            ? pr.GetValue(gateway)
                ? GatewayHost.RunAsync(pr.GetValue(startPort), pr.GetValue(startHost), TelnetPortOrEnv(pr.GetValue(startTelnet)))
                : Hosting.ServerHost.RunForegroundAsync(
                    pr.GetValue(startPort), pr.GetValue(startHost), TelnetPortOrEnv(pr.GetValue(startTelnet)), bootstrap)
            : DaemonSpawner.SpawnStart(Directory.GetCurrentDirectory(),
                pr.GetValue(startPort), pr.GetValue(startHost), TelnetPortOrEnv(pr.GetValue(startTelnet)), gateway: pr.GetValue(gateway)));

        var stop = new Command("stop", "Stop the AtheriZ server");
        var stopPort = PortOption();
        var stopForce = new Option<bool>("--force", "-f")
        {
            Description = "Kill without verifying the process is an Atheriz server; also kills the port listener when no pid file names it"
        };
        stop.Options.Add(stopPort); stop.Options.Add(stopForce);
        stop.SetAction((ParseResult pr) => StopHandler.StopAsync(pr.GetValue(stopPort), pr.GetValue(stopForce)));

        var restart = new Command("restart", "Restart the AtheriZ server");
        var restartPort = PortOption(); var restartHost = HostOption(); var restartTelnet = TelnetPortOption(); var restartFg = ForegroundOption();
        restart.Options.Add(restartPort); restart.Options.Add(restartHost); restart.Options.Add(restartTelnet); restart.Options.Add(restartFg);
        restart.SetAction((ParseResult pr) => RestartHandler.RestartAsync(
            pr.GetValue(restartPort), pr.GetValue(restartHost), TelnetPortOrEnv(pr.GetValue(restartTelnet)), pr.GetValue(restartFg), bootstrap: bootstrap));

        // Internal child side of an in-game restart: spawned by the running
        // server (RestartCoordinator), never by operators directly.
        var takeover = new Command("takeover", "Internal: complete an in-game restart handover");
        var takeoverPid = new Option<int>("--pid")
        {
            Description = "Parent server process to wait for before binding"
        };
        var takeoverPort = PortOption(); var takeoverHost = HostOption(); var takeoverTelnet = TelnetPortOption();
        takeover.Options.Add(takeoverPid); takeover.Options.Add(takeoverPort); takeover.Options.Add(takeoverHost); takeover.Options.Add(takeoverTelnet);
        takeover.SetAction((ParseResult pr) => TakeoverHandler.TakeoverAsync(
            StopHandler.LoadSettingsFor(Directory.GetCurrentDirectory()),
            pr.GetValue(takeoverPid),
            pr.GetValue(takeoverPort), pr.GetValue(takeoverHost), TelnetPortOrEnv(pr.GetValue(takeoverTelnet)), bootstrap: bootstrap));

        var reload = new Command("reload", "Reload the running game (same as restart in gateway mode)");
        var reloadPort = PortOption();
        reload.Options.Add(reloadPort);
        reload.SetAction((ParseResult pr) => ReloadHandler.ReloadAsync(pr.GetValue(reloadPort)));

        var reset = new Command("reset", "Delete all game data and start fresh (asks for confirmation)");
        var resetPort = PortOption(); var resetTelnet = TelnetPortOption(); var resetFg = ForegroundOption();
        reset.Options.Add(resetPort); reset.Options.Add(resetTelnet); reset.Options.Add(resetFg);
        reset.SetAction((ParseResult pr) => ResetHandler.ResetAsync(pr.GetValue(resetPort), TelnetPortOrEnv(pr.GetValue(resetTelnet)), pr.GetValue(resetFg), bootstrap: bootstrap));

        var create = new Command("create", "Create a new account and character");
        var accArg = new Argument<string>("accountname") { Description = "Account name" };
        var charArg = new Argument<string>("charactername") { Description = "Character name" };
        var pwArg = new Argument<string>("password") { Description = "Password" };
        var createPort = PortOption();
        create.Arguments.Add(accArg); create.Arguments.Add(charArg); create.Arguments.Add(pwArg);
        create.Options.Add(createPort);
        create.SetAction((ParseResult pr) => CreateHandler.CreateAsync(
            pr.GetValue(accArg)!, pr.GetValue(charArg)!, pr.GetValue(pwArg)!, pr.GetValue(createPort)));

        var @new = new Command("new", "Create a new game folder with template classes, then start the server");
        var folderArg = new Argument<string>("foldername") { Description = "Game folder to create" };
        var newPort = PortOption(); var newHost = HostOption(); var newTelnet = TelnetPortOption();
        var overwrite = new Option<bool>("--overwrite", "--force") { Description = "Overwrite an existing folder" };
        var newFg = ForegroundOption();
        @new.Arguments.Add(folderArg);
        @new.Options.Add(newPort); @new.Options.Add(newHost); @new.Options.Add(newTelnet); @new.Options.Add(overwrite); @new.Options.Add(newFg);
        @new.SetAction((ParseResult pr) => NewHandler.NewAsync(
            pr.GetValue(folderArg)!, pr.GetValue(newPort), pr.GetValue(newHost),
            TelnetPortOrEnv(pr.GetValue(newTelnet)), pr.GetValue(overwrite), pr.GetValue(newFg), bootstrap));

        var setup = new Command("setup", "Initialize a newly scaffolded game world") { Hidden = true };
        setup.SetAction((ParseResult pr) => SetupHandler.SetupAsync(bootstrap));

        var test = new Command("test", "Run tests. Runs game tests by default, or core tests with 'test core'.");
        // No Arity setting: array arguments already take zero or more
        // values, so restating the default would only add a name to keep.
        var testArgs = new Argument<string[]>("args") { Description = "Passed to dotnet test" };
        test.Arguments.Add(testArgs);
        test.SetAction((ParseResult pr) => Task.FromResult(TestHandler.HandleTest(pr.GetValue(testArgs) ?? [])));

        var deploy = new Command("deploy", "Stage built webclient bundles into a game web folder");
        var deployGame = new Command("game", "Deploy the webclient into a game web directory");
        var webRootOpt = new Option<string>("--web-root") { Description = "Game web directory (the one holding templates/ and static/)" };
        var noCleanOpt = new Option<bool>("--no-clean") { Description = "Preserve generated output from an earlier deployment" };
        deployGame.Options.Add(webRootOpt); deployGame.Options.Add(noCleanOpt);
        deployGame.SetAction((ParseResult pr) => DeployHandler.DeployGameAsync(pr.GetValue(webRootOpt)!, pr.GetValue(noCleanOpt)));
        deploy.Subcommands.Add(deployGame);

        root.Subcommands.Add(start); root.Subcommands.Add(stop); root.Subcommands.Add(restart); root.Subcommands.Add(takeover);
        root.Subcommands.Add(reload); root.Subcommands.Add(reset); root.Subcommands.Add(create);
        root.Subcommands.Add(@new); root.Subcommands.Add(setup); root.Subcommands.Add(test); root.Subcommands.Add(deploy);
        return root;
    }

    public static Task<int> InvokeAsync(string[] args, IGameBootstrap? bootstrap = null)
    {
        if (args is ["gateway-worker", var input, var output]) return GameWorker.RunAsync(input, output, bootstrap);
        if (args.Length == 0) args = ["--help"];
        return Build(bootstrap).Parse(NormalizeArgs(args)).InvokeAsync();
    }
}

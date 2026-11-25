using Atheriz.Core;
using Atheriz.Core.Plugins;
using Atheriz.Core.Settings;

namespace Atheriz.Server.Cli;

public static class SetupHandler
{
    public static Task<int> SetupAsync(IGameBootstrap? bootstrap)
    {
        if (bootstrap is null)
        {
            Console.Error.WriteLine("setup requires a generated game host.");
            return Task.FromResult(1);
        }
        try
        {
            var settings = StopHandler.LoadSettingsFor(Directory.GetCurrentDirectory());
            var savePath = Atheriz.Core.Persistence.AtherizDbContextFactory.ResolveSavePath(settings);
            var secretPath = Path.IsPathRooted(settings.SecretPath)
                ? settings.SecretPath
                : Path.GetFullPath(settings.SecretPath);
            bootstrap.Register();
            var game = bootstrap.CreateSetup();
            InitialSetup.RunSetup(new SetupOptions(
                savePath,
                Environment.GetEnvironmentVariable("ATHERIZ_SUPERUSER_USERNAME"),
                Environment.GetEnvironmentVariable("ATHERIZ_SUPERUSER_PASSWORD"),
                secretPath,
                Prompt: true), game);
            return Task.FromResult(0);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: initial world setup failed: {ex.Message}");
            return Task.FromResult(1);
        }
    }
}

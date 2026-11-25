using System.Text.Json;
using Atheriz.Core.Globals;
using Atheriz.Core.Objects;
using Atheriz.Core.Persistence;
using Atheriz.Core.Persistence.Dto;
using Atheriz.Core.Persistence.Entities;
using Atheriz.Core.Plugins;
using Atheriz.Core.Settings;
using Atheriz.Core.Tests;

namespace Atheriz.Core.Tests.Features.Plugins;

[Collection("Ported")]
public class StartupBootstrapRegistrationTests
{
    [Fact]
    public void DoStartup_BootstrapRegistersPersistedSubtypeBeforeWorldLoad()
    {
        using var env = GlobalTestEnv.Enter();
        const int id = 910001;
        InsertObjectRow(env.TempPath, id, typeof(StartupProbe).FullName!);
        var settings = SettingsFor(env.TempPath);

        StartStop.DoStartup(settings: settings, bootstrap: new StartupBootstrap());

        var loaded = Assert.Single(ObjectRegistry.FilterBy(obj => obj.Id == id));
        Assert.IsType<StartupProbe>(loaded);
    }

    [Fact]
    public void DoStartup_NoBootstrapLoadsEngineOnlyAndUnknownSubtypeAsBase()
    {
        using var env = GlobalTestEnv.Enter();
        const int id = 910002;
        InsertObjectRow(env.TempPath, id, typeof(UnregisteredProbe).FullName!);
        var settings = SettingsFor(env.TempPath);

        StartStop.DoStartup(settings: settings);

        var loaded = Assert.Single(ObjectRegistry.FilterBy(obj => obj.Id == id));
        Assert.IsType<GameObject>(loaded);
    }

    private static AtherizSettings SettingsFor(string savePath) => new()
    {
        SavePath = savePath,
        SecretPath = Path.Combine(savePath, "secret"),
        TimeSystemEnabled = false,
        AutosaveMinutes = 0,
        NetworkProtocols = [],
    };

    private static void InsertObjectRow(string savePath, int id, string subtypeName)
    {
        var dto = GameObjectDto.Create(id, $"startup probe {id}");
        dto.Extra["__object_type"] = JsonSerializer.SerializeToElement(subtypeName);
        using var db = AtherizDbContextFactory.Create(savePath);
        db.Database.EnsureCreated();
        db.Objects.Add(new ObjectRow
        {
            Id = id,
            Type = dto.Type,
            Version = dto.SchemaVersion,
            Data = GameObjectDtoSerializer.ToJson(dto),
        });
        db.SaveChanges();
    }

    private sealed class StartupBootstrap : IGameBootstrap
    {
        public IReadOnlyDictionary<Type, Type> Replacements { get; } = new Dictionary<Type, Type>();

        public void Register() => PersistedTypes.Register<StartupProbe>();

        public IGameSetup? CreateSetup() => null;
    }

    private sealed class StartupProbe : GameObject { }

    private sealed class UnregisteredProbe : GameObject { }
}

using System.Reflection;
using Atheriz.Core;
using Atheriz.Core.Globals;
using Atheriz.Core.Objects;
using Atheriz.Core.Persistence;
using Atheriz.Core.Settings;
using Atheriz.Core.Tests;

namespace Atheriz.Core.Tests.Features.Globals;

// Startup-only world loading: after DoStartup completes, uncreated world
// services must not trigger a database read. Disabled or unresolved services
// stay absent and post-start getters fail closed.
[Collection("Ported")]
public sealed class StartupOnlyWorldLoadingTests
{
    private static AtherizSettings SettingsFor(string savePath, bool timeEnabled) => new()
    {
        SavePath = savePath,
        SecretPath = Path.Combine(savePath, "secret"),
        TimeSystemEnabled = timeEnabled,
        AutosaveMinutes = 0,
        AutosaveOnShutdown = false,
        AutosaveOnReload = false,
        NetworkProtocols = [],
    };

    private static void EvictSlot(string fieldName)
    {
        var field = typeof(GlobalServices).GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Static)!;
        var freshName = fieldName.TrimStart('_') switch
        {
            "mapHandler" => "FreshMapHandler",
            "nodeHandler" => "FreshNodeHandler",
            "gameTime" => "FreshGameTime",
            _ => throw new InvalidOperationException($"unknown slot {fieldName}"),
        };
        var method = typeof(GlobalServices).GetMethod(freshName, BindingFlags.NonPublic | BindingFlags.Static)!;
        var del = method.CreateDelegate(typeof(Func<>).MakeGenericType(field.FieldType));
        var fresh = del.DynamicInvoke();
        field.SetValue(null, fresh);
    }

    [Fact]
    public void DisabledTime_PostStartGetterFailsClosedWithoutCreating()
    {
        using var env = GlobalTestEnv.Enter();
        var settings = SettingsFor(env.TempPath, timeEnabled: false);
        StartStop.DoStartup(settings: settings);
        try
        {
            Assert.True(StartStop.Started);
            Assert.Null(GlobalServices.TryGetGameTime());
            var ex = Record.Exception(() => GlobalServices.GetGameTime());
            Assert.IsType<InvalidOperationException>(ex);
            Assert.Null(GlobalServices.TryGetGameTime());
        }
        finally { try { StartStop.Reset(); } catch { } }
    }

    [Fact]
    public void DisabledTime_PinnedGetterFailsClosedWithoutCreating()
    {
        using var env = GlobalTestEnv.Enter();
        var settings = SettingsFor(env.TempPath, timeEnabled: false);
        StartStop.DoStartup(settings: settings);
        try
        {
            var ex = Record.Exception(() => GlobalServices.GetGameTime(settings));
            Assert.IsType<InvalidOperationException>(ex);
            Assert.Null(GlobalServices.TryGetGameTime());
        }
        finally { try { StartStop.Reset(); } catch { } }
    }

    [Fact]
    public void UnresolvedMap_PostStartGetterFailsClosedWithoutDbRead()
    {
        using var env = GlobalTestEnv.Enter();
        var settings = SettingsFor(env.TempPath, timeEnabled: false);
        StartStop.DoStartup(settings: settings);
        try
        {
            Assert.NotNull(GlobalServices.TryGetMapHandler());
            EvictSlot("_mapHandler");
            Assert.Null(GlobalServices.TryGetMapHandler());
            var ex = Record.Exception(() => GlobalServices.GetMapHandler());
            Assert.IsType<InvalidOperationException>(ex);
            Assert.Null(GlobalServices.TryGetMapHandler());
        }
        finally { try { StartStop.Reset(); } catch { } }
    }

    [Fact]
    public void UnresolvedNode_PostStartGetterFailsClosedWithoutDbRead()
    {
        using var env = GlobalTestEnv.Enter();
        var settings = SettingsFor(env.TempPath, timeEnabled: false);
        StartStop.DoStartup(settings: settings);
        try
        {
            Assert.NotNull(GlobalServices.TryGetNodeHandler());
            EvictSlot("_nodeHandler");
            Assert.Null(GlobalServices.TryGetNodeHandler());
            var ex = Record.Exception(() => GlobalServices.GetNodeHandler());
            Assert.IsType<InvalidOperationException>(ex);
            Assert.Null(GlobalServices.TryGetNodeHandler());
        }
        finally { try { StartStop.Reset(); } catch { } }
    }

    [Fact]
    public void TimeCommand_DisabledTimeDoesNotCreateService()
    {
        using var env = GlobalTestEnv.Enter();
        var settings = SettingsFor(env.TempPath, timeEnabled: false);
        AtherizSettings.Global = settings;
        StartStop.DoStartup(settings: settings);
        try
        {
            Assert.Null(GlobalServices.TryGetGameTime());
            var caller = GameObject.Create("timecaller");
            ObjectRegistry.AddObject(caller);
            new Atheriz.Core.Commands.LoggedIn.TimeCommand().Run(caller, null);
            Assert.Contains(caller.PeekMessages(), m => m.Contains("Time system unavailable"));
            Assert.Null(GlobalServices.TryGetGameTime());
        }
        finally { try { StartStop.Reset(); } catch { } }
    }

    [Fact]
    public void Checkpoint_DisabledTimeDoesNotLoadService()
    {
        using var env = GlobalTestEnv.Enter();
        var settings = SettingsFor(env.TempPath, timeEnabled: false);
        StartStop.DoStartup(settings: settings);
        try
        {
            Assert.Null(GlobalServices.TryGetGameTime());
            var failures = CheckpointWriter.WriteCheckpoint(settings, "startup-only-probe", includeTime: true);
            Assert.Contains(failures, f => f.Name == "time");
            Assert.Null(GlobalServices.TryGetGameTime());
        }
        finally { try { StartStop.Reset(); } catch { } }
    }

    [Fact]
    public void Reload_MissingTimeDoesNotLoadService()
    {
        using var env = GlobalTestEnv.Enter();
        var settings = SettingsFor(env.TempPath, timeEnabled: true);
        StartStop.DoStartup(settings: settings);
        try
        {
            Assert.NotNull(GlobalServices.TryGetGameTime());
            EvictSlot("_gameTime");
            Assert.Null(GlobalServices.TryGetGameTime());
            StartStop.DoReload(settings);
            Assert.Null(GlobalServices.TryGetGameTime());
        }
        finally { try { StartStop.Reset(); } catch { } }
    }

    [Fact]
    public void Creation_MissingNodeHandlerDoesNotLoadService()
    {
        using var env = GlobalTestEnv.Enter();
        var settings = SettingsFor(env.TempPath, timeEnabled: false);
        StartStop.DoStartup(settings: settings);
        try
        {
            Assert.NotNull(GlobalServices.TryGetNodeHandler());
            EvictSlot("_nodeHandler");
            Assert.Null(GlobalServices.TryGetNodeHandler());
            var output = new StringWriter();
            ServerEvents.AtCharCreate("acc1", "char1", "password123", output, settings);
            Assert.Null(GlobalServices.TryGetNodeHandler());
            Assert.Contains("Default home", output.ToString());
        }
        finally { try { StartStop.Reset(); } catch { } }
    }
}

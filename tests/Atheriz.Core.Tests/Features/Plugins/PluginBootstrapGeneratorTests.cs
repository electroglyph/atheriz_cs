using System.Reflection;
using Atheriz.Core;
using Atheriz.Core.Globals;
using Atheriz.Core.Objects;
using Atheriz.Core.Persistence;
using Atheriz.Core.Persistence.Dto;
using Atheriz.Core.Persistence.Entities;
using Atheriz.Core.Plugins;
using Atheriz.Core.Settings;
using Atheriz.Core.Tests;
using Atheriz.PluginGen;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Atheriz.Core.Tests.Features.Plugins;

[Collection("Ported")]
public class PluginBootstrapGeneratorTests
{
    [Fact]
    public void GeneratedBootstrap_RegistersClassAssemblyAndPersistedTypes()
    {
        using var env = GlobalTestEnv.Enter();
        var bootstrap = CompileFixture(
            """
            using Atheriz.Core;
            using Atheriz.Core.Objects;
            using Atheriz.Core.Plugins;

            [assembly: EntityReplacement(typeof(GameObject), typeof(Probe.AssemblyObjectReplacement))]
            [assembly: EntityReplacement(typeof(Account), typeof(Probe.AccountReplacement))]
            [assembly: EntityReplacement(typeof(Node), typeof(Probe.NodeReplacement))]

            namespace Probe;

            [EntityReplacement(typeof(GameObject), typeof(ClassObjectReplacement))]
            public sealed class ClassObjectReplacement : GameObject { }

            [EntityReplacement(typeof(GameObject), typeof(SecondObjectReplacement))]
            public sealed class SecondObjectReplacement : GameObject { }

            [EntityReplacement(typeof(Channel), typeof(string))]
            public sealed class InvalidReplacement { }

            public sealed class AssemblyObjectReplacement : GameObject { }

            public sealed class AccountReplacement : Account { }

            public sealed class NodeReplacement : Node
            {
                public NodeReplacement(Coord coord) : base(coord) { }
            }

            public sealed class GameSetup : IGameSetup
            {
                public void DoSetup(SetupOptions options) { }
            }
            """);

        bootstrap.Register();

        Assert.Equal("Probe.SecondObjectReplacement", bootstrap.Replacements[typeof(GameObject)].FullName);
        Assert.Equal("Probe.AccountReplacement", bootstrap.Replacements[typeof(Account)].FullName);
        Assert.Equal("Probe.NodeReplacement", bootstrap.Replacements[typeof(Node)].FullName);
        Assert.False(bootstrap.Replacements.ContainsKey(typeof(Channel)));
        Assert.Equal("Probe.GameSetup", bootstrap.CreateSetup()?.GetType().FullName);

        var persisted = PersistedTypes.RegisteredTypes();
        Assert.Equal("Probe.SecondObjectReplacement", persisted["Probe.SecondObjectReplacement"]);
        Assert.Equal("Probe.AccountReplacement", persisted["Probe.AccountReplacement"]);
        Assert.Equal("Probe.NodeReplacement", persisted["Probe.NodeReplacement"]);

        var restoredObject = GameObject.FromDto(GameObjectDto.Create(920010, "duplicate probe"));
        Assert.Equal("Probe.SecondObjectReplacement", restoredObject.GetType().FullName);
        var restoredChannel = GameObject.FromDto(GameObjectDto.Create(920011, "invalid probe", "channel"));
        Assert.IsType<Channel>(restoredChannel);
    }

    [Fact]
    public void GeneratedBootstrap_NoSetup_ReturnsNull()
    {
        var bootstrap = CompileFixture("public sealed class NoSetup { }");
        Assert.Null(bootstrap.CreateSetup());
    }

    [Fact]
    public void GeneratedBootstrap_ThrowingSetup_ReturnsNull()
    {
        var bootstrap = CompileFixture(
            """
            using System;
            using Atheriz.Core;

            public sealed class ThrowingSetup : IGameSetup
            {
                public ThrowingSetup() => throw new InvalidOperationException("setup failed");
                public void DoSetup(SetupOptions options) { }
            }
            """);

        Assert.Null(bootstrap.CreateSetup());
    }

    [Fact]
    public void GeneratedBootstrap_SetupWithoutPublicConstructor_ReturnsNull()
    {
        var bootstrap = CompileFixture(
            """
            using Atheriz.Core;

            public sealed class HiddenSetup : IGameSetup
            {
                private HiddenSetup() { }
                public void DoSetup(SetupOptions options) { }
            }
            """);

        Assert.Null(bootstrap.CreateSetup());
    }

    [Fact]
    public void GeneratedBootstrap_ReplacesBaseRowsDuringWorldLoad()
    {
        using var env = GlobalTestEnv.Enter();
        const int replacementId = 920001;
        const int containedId = 920002;
        var bootstrap = CompileFixture(
            """
            using Atheriz.Core.Objects;
            using Atheriz.Core.Plugins;

            namespace ReplacementStartup;

            [EntityReplacement(typeof(GameObject), typeof(RestoredObject))]
            public sealed class RestoredObject : GameObject
            {
                public int MigrationVersion { get; private set; }
                public bool Initialized { get; private set; }

                public override void OnLoadMigrate(int savedVersion) => MigrationVersion = savedVersion;
                public override void AtInit() => Initialized = true;
            }
            """);
        var first = GameObjectDto.Create(replacementId, "saved base object");
        first.Desc = "state must survive replacement";
        first.Aliases = ["saved"];
        first.Contents = [containedId];
        first.Extra["probeState"] = System.Text.Json.JsonSerializer.SerializeToElement("restored");
        var second = GameObjectDto.Create(containedId, "contained base object");
        InsertObjectRow(env.TempPath, first);
        InsertObjectRow(env.TempPath, second);
        var settings = new AtherizSettings
        {
            SavePath = env.TempPath,
            SecretPath = Path.Combine(env.TempPath, "secret"),
            TimeSystemEnabled = false,
            AutosaveMinutes = 0,
            NetworkProtocols = [],
        };

        try
        {
            StartStop.DoStartup(settings: settings, bootstrap: bootstrap);

            var loaded = ObjectRegistry.FilterBy(obj => obj.Id == replacementId).Single();
            Assert.Equal("ReplacementStartup.RestoredObject", loaded.GetType().FullName);
            Assert.Equal("saved base object", loaded.Name);
            Assert.Equal("state must survive replacement", loaded.Desc);
            Assert.Equal("restored", loaded.GetPersisted<string>("probeState"));
            Assert.Equal(1, loaded.GetType().GetProperty("MigrationVersion")?.GetValue(loaded));
            Assert.Equal(true, loaded.GetType().GetProperty("Initialized")?.GetValue(loaded));
            var contained = Assert.Single(ObjectRegistry.Get(loaded.ContentsSnapshot));
            Assert.Equal(containedId, contained.Id);
            Assert.Equal("ReplacementStartup.RestoredObject", contained.GetType().FullName);
        }
        finally
        {
            StartStop.DoShutdown(settings);
        }
    }

    [Fact]
    public void GeneratedBootstrap_RestoresSpecializedBaseRowsAsReplacements()
    {
        using var env = GlobalTestEnv.Enter();
        const int accountId = 920003;
        const int channelId = 920004;
        const int nodeId = 920005;
        var bootstrap = CompileFixture(
            """
            using Atheriz.Core;
            using Atheriz.Core.Objects;
            using Atheriz.Core.Plugins;

            [assembly: EntityReplacement(typeof(Account), typeof(SpecializedStartup.AccountReplacement))]
            [assembly: EntityReplacement(typeof(Channel), typeof(SpecializedStartup.ChannelReplacement))]
            [assembly: EntityReplacement(typeof(Node), typeof(SpecializedStartup.NodeReplacement))]

            namespace SpecializedStartup;

            public sealed class AccountReplacement : Account { }
            public sealed class ChannelReplacement : Channel { }
            public sealed class NodeReplacement : Node
            {
                public NodeReplacement(Coord coord) : base(coord) { }
            }
            """);
        var account = GameObjectDto.Create(accountId, "saved account", "account");
        account.Extra["password"] = System.Text.Json.JsonSerializer.SerializeToElement("saved hash");
        account.Extra["characters"] = System.Text.Json.JsonSerializer.SerializeToElement(new[] { 42 });
        var channel = GameObjectDto.Create(channelId, "saved channel", "channel");
        channel.Extra["history"] = System.Text.Json.JsonSerializer.SerializeToElement(new object[]
        {
            new object[] { 1234L, "sender", "saved message", 7L },
        });
        var node = GameObjectDto.Create(nodeId, "saved node", "node");
        node.IsNode = true;
        node.Location = LocationRef.FromCoord(new Coord("probe-area", 1, 2, 3));
        InsertObjectRow(env.TempPath, account);
        InsertObjectRow(env.TempPath, channel);
        InsertObjectRow(env.TempPath, node);
        var settings = new AtherizSettings
        {
            SavePath = env.TempPath,
            SecretPath = Path.Combine(env.TempPath, "secret"),
            TimeSystemEnabled = false,
            AutosaveMinutes = 0,
            NetworkProtocols = [],
        };

        try
        {
            StartStop.DoStartup(settings: settings, bootstrap: bootstrap);

            var loadedAccount = Assert.IsAssignableFrom<Account>(ObjectRegistry.GetSingle(accountId));
            Assert.Equal("SpecializedStartup.AccountReplacement", loadedAccount.GetType().FullName);
            Assert.Equal("saved hash", loadedAccount.PasswordHash);
            Assert.Equal([42], loadedAccount.Characters);
            var loadedChannel = Assert.IsAssignableFrom<Channel>(ObjectRegistry.GetSingle(channelId));
            Assert.Equal("SpecializedStartup.ChannelReplacement", loadedChannel.GetType().FullName);
            Assert.Equal(["saved message"], loadedChannel.History);
            var loadedNode = Assert.IsAssignableFrom<Node>(ObjectRegistry.GetSingle(nodeId));
            Assert.Equal("SpecializedStartup.NodeReplacement", loadedNode.GetType().FullName);
            Assert.Equal(new Coord("probe-area", 1, 2, 3), loadedNode.Coord);
        }
        finally
        {
            StartStop.DoShutdown(settings);
        }
    }

    private static void InsertObjectRow(string savePath, GameObjectDto dto)
    {
        using var db = AtherizDbContextFactory.Create(savePath);
        db.Database.EnsureCreated();
        db.Objects.Add(new ObjectRow
        {
            Id = dto.Id,
            Type = dto.Type,
            Version = dto.SchemaVersion,
            Data = GameObjectDtoSerializer.ToJson(dto),
        });
        db.SaveChanges();
    }

    private static IGameBootstrap CompileFixture(string source)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(static path =>
            {
                var name = Path.GetFileName(path);
                return !name.StartsWith("Atheriz.", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "Atheriz.Core.dll", StringComparison.OrdinalIgnoreCase);
            })
            .Select(static path => MetadataReference.CreateFromFile(path))
            .ToArray();
        var compilation = CSharpCompilation.Create(
            $"GameFixture_{Guid.NewGuid():N}",
            [CSharpSyntaxTree.ParseText(source)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new PluginBootstrapGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var generatorDiagnostics);
        Assert.Empty(generatorDiagnostics);
        var generated = driver.GetRunResult().Results.Single().GeneratedSources.Single(static source => source.HintName == "GeneratedGameBootstrap.g.cs");
        Assert.DoesNotContain("System.Reflection", generated.SourceText.ToString(), StringComparison.Ordinal);
        using var stream = new MemoryStream();
        var emit = outputCompilation.Emit(stream);
        Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));
        stream.Position = 0;
        var assembly = Assembly.Load(stream.ToArray());
        var type = assembly.GetType("GeneratedGameBootstrap", throwOnError: true)!;
        return (IGameBootstrap)Activator.CreateInstance(type)!;
    }
}

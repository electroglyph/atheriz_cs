using System.Reflection;
using Atheriz.Core;
using Atheriz.Core.Objects;
using Atheriz.Core.Persistence;
using Atheriz.Core.Plugins;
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

using System.Reflection;
using Atheriz.HookGen;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Atheriz.Core.Tests.Features.Objects;

[Collection("Ported")]
public sealed class ScriptHookGeneratorTests
{
    [Theory]
    [InlineData("[Before] void at_pre_move(int destination, string exit) {}", true)]
    [InlineData("[Before] void at_pre_move(object destination, string exit) {}", false)]
    [InlineData("[Replace] string at_pre_move(GameObject destination, string exit) => exit;", true)]
    [InlineData("[After] bool at_pre_move(GameObject destination, string exit, bool allowed) => allowed;", false)]
    [InlineData("[After] void at_post_move(MoveDetails move) {}", false)]
    [InlineData("[After] void at_post_move(GameObject destination, string exit) {}", true)]
    [InlineData("[After] void at_say(string text, bool self) {}", false)]
    [InlineData("[After(HookNames.AtPostMove)] void RecordMove(MoveDetails move) {}", false)]
    [InlineData("[Before(HookNames.AtPreMove)] void Invalid(int destination, string exit) {}", true)]
    [InlineData("[Before] void at_custom(int number) {}", false)]
    public void GameCompilationChecksMarkedHandlersAgainstEngineSignatures(string handler, bool invalid)
    {
        string source = "using Atheriz.Core.Objects; public sealed partial class Probe : Script { " + handler + " }";
        var paths = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(Atheriz.Core.Objects.Script).Assembly.Location).Distinct();
        var compilation = CSharpCompilation.Create("Probe", [CSharpSyntaxTree.ParseText(source)],
            paths.Select(path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new ScriptHookGenerator());
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        Assert.Empty(output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        if (invalid)
        {
            var diagnostic = Assert.Single(diagnostics);
            Assert.Equal("ATH001", diagnostic.Id);
            Assert.True(diagnostic.Location.IsInSource);
        }
        else Assert.Empty(diagnostics);
    }

    [Fact]
    public void PascalCaseHook_EmitsBindingWhenHookMapIsGeneratedInSameCompilation()
    {
        const string source = """
            global using System;
            global using System.Collections.Generic;

            namespace Atheriz.Hooks { internal class HookSignature<T>(T[] args, T result, bool hasResult); }

            namespace Atheriz.Core.Objects
            {
                public class Script
                {
                    protected virtual IReadOnlyList<HookBinding> GetHookBindings() => Array.Empty<HookBinding>();
                    public virtual void AtTick() { }
                }

                public sealed class BeforeAttribute : System.Attribute { }

                [System.AttributeUsage(System.AttributeTargets.Field)]
                public sealed class HookArgsAttribute : System.Attribute
                {
                    public HookArgsAttribute(params Type[] signatures) { }
                }

                public enum HookKind
                {
                    Before,
                    After,
                    Replace,
                }

                public sealed class HookBinding(string name)
                {
                    public string Name { get; } = name;

                    public static HookBinding Create(
                        string name,
                        HookKind kind,
                        Delegate hook,
                        string displayName,
                        int requiredCount,
                        object?[] defaults) => new(name);
                }

                public static class HookNames
                {
                    [HookArgs(typeof(Action))] public const string AtTick = "at_tick";
                }
            }

            namespace Probe
            {
                public sealed partial class TickScript : Atheriz.Core.Objects.Script
                {
                    [Atheriz.Core.Objects.Before]
                    public override void AtTick() { }
                }
            }
            """;

        MetadataReference[] references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(static path => !Path.GetFileName(path).StartsWith("Atheriz.", StringComparison.Ordinal))
            .Select(static path => MetadataReference.CreateFromFile(path))
            .ToArray();
        var compilation = CSharpCompilation.Create(
            "Atheriz.Core",
            [CSharpSyntaxTree.ParseText(source)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new HookMapGenerator(), new ScriptHookGenerator());

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out Compilation outputCompilation, out _);

        GeneratorRunResult scriptResult = Assert.Single(
            driver.GetRunResult().Results,
            static result => result.GeneratedSources.All(static source => source.HintName != "HookName.Generated.cs"));
        GeneratedSourceResult generated = Assert.Single(scriptResult.GeneratedSources);
        Assert.Contains("HookNames.AtTick", generated.SourceText.ToString(), StringComparison.Ordinal);
        Assert.Empty(outputCompilation.GetDiagnostics().Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));

        using var stream = new MemoryStream();
        Assert.True(outputCompilation.Emit(stream).Success, "the generated script binding must compile");
        Assembly assembly = Assembly.Load(stream.ToArray());
        Type scriptType = assembly.GetType("Probe.TickScript", throwOnError: true)!;
        object script = Activator.CreateInstance(scriptType)!;
        MethodInfo getBindings = scriptType.GetMethod("GetHookBindings", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var bindings = (IReadOnlyList<object>)getBindings.Invoke(script, null)!;

        object binding = Assert.Single(bindings);
        PropertyInfo name = binding.GetType().GetProperty("Name", BindingFlags.Instance | BindingFlags.Public)!;
        Assert.Equal("at_tick", name.GetValue(binding));
    }
}

using System.Reflection;
using Atheriz.HookGen;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Atheriz.Core.Tests.Features.Objects;

[Collection("Ported")]
public sealed class ScriptHookGeneratorTests
{
    [Fact]
    public void PascalCaseHook_EmitsBindingWhenHookMapIsGeneratedInSameCompilation()
    {
        const string source = """
            global using System;
            global using System.Collections.Generic;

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
                    public HookArgsAttribute(params int[] counts) { }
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
                    [HookArgs(0)] public const string AtTick = "at_tick";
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

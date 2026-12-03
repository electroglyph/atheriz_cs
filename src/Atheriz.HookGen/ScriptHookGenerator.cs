using Atheriz.Hooks;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Atheriz.HookGen;

/// <summary>
/// Generates typed hook-binding overrides for Script subclasses from their
/// Before, After, and Replace attributes. No type or method metadata is cached at runtime.
/// </summary>
[Generator]
public sealed class ScriptHookGenerator : IIncrementalGenerator
{
    private static readonly SymbolDisplayFormat TypeFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Included,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes
            | SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers
            | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    private static readonly DiagnosticDescriptor InvalidSignature = new(
        "ATH001", "Invalid script hook signature", "Handler '{0}' cannot handle '{1}' ({2}), expected {3}",
        "Atheriz", DiagnosticSeverity.Warning, isEnabledByDefault: true);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var scripts = context.SyntaxProvider.CreateSyntaxProvider(
                static (node, _) => node is ClassDeclarationSyntax { BaseList: not null },
                static (ctx, _) => ToScript(ctx))
            .Where(static script => script is not null)
            .Select(static (script, _) => script!)
            .Collect();

        context.RegisterSourceOutput(scripts.Combine(context.CompilationProvider), static (spc, pair) =>
        {
            // HookNames is visible in the input compilation. HookName is generated
            // in Core and cannot be read by another incremental generator in the same run.
            var hookNamesType = pair.Right.GetTypeByMetadataName("Atheriz.Core.Objects.HookNames");
            var fields = hookNamesType?.GetMembers().OfType<IFieldSymbol>()
                .Where(static field => field.IsConst && field.ConstantValue is string).ToArray() ?? [];
            var contracts = fields.SelectMany(field => new[] { field.Name, (string)field.ConstantValue! }
                .Distinct().Select(name => (name, field))).ToDictionary(pair => pair.name, pair => pair.field);
            foreach (var script in pair.Left.OrderBy(static entry => entry.Order))
            {
                var methods = CollectMethods(script.Type, contracts).ToArray();
                foreach (var hook in methods)
                    if (hook.Field is { } field)
                        CheckSignature(spc, (CSharpCompilation)pair.Right, hook, field);
                string source = BuildScript(script.Type, methods);
                if (source.Length > 0) spc.AddSource(ScriptSourceHint(script.Type), source);
            }
        });
    }

    private static void CheckSignature(SourceProductionContext context, CSharpCompilation compilation, HookMethod hook, IFieldSymbol field)
    {
        var attribute = field.GetAttributes().Single(a => a.AttributeClass?.Name == "HookArgsAttribute");
        var delegates = attribute.ConstructorArguments[0].Values.Select(value => (INamedTypeSymbol)value.Value!).ToArray();
        var shapes = delegates.Select(type =>
        {
            var invoke = type.DelegateInvokeMethod!;
            return new HookSignature<ITypeSymbol>([.. invoke.Parameters.Select(p => p.Type)], invoke.ReturnType, !invoke.ReturnsVoid);
        });
        var method = hook.Method;
        bool valid = CanBind(method) && HookSignature<ITypeSymbol>.Accepts(shapes,
            [.. method.Parameters.Select(p => p.Type)], RequiredCount(method), method.ReturnType, method.ReturnsVoid,
            hook.Kind.HasFlag(HookKindValue.Before), hook.Kind.HasFlag(HookKindValue.After),
            hook.Kind.HasFlag(HookKindValue.Replace), (source, target) =>
            {
                var conversion = compilation.ClassifyConversion(source, target);
                return conversion.IsIdentity || conversion.IsBoxing || conversion.IsImplicit && conversion.IsReference
                    || target is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
                        && SymbolEqualityComparer.Default.Equals(source, nullable.TypeArguments[0]);
            });
        if (!valid)
            context.ReportDiagnostic(Diagnostic.Create(InvalidSignature, method.Locations.FirstOrDefault(),
                method.ToDisplayString(), field.ConstantValue, hook.Kind, string.Join(" or ", delegates.Select(type => type.ToDisplayString()))));
    }

    private static ScriptEntry? ToScript(GeneratorSyntaxContext context)
    {
        if (context.SemanticModel.GetDeclaredSymbol(context.Node) is not INamedTypeSymbol type) return null;
        if (!DerivesFromScript(type)) return null;
        return new ScriptEntry(type, context.Node.SpanStart);
    }

    private static bool DerivesFromScript(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? current = type.BaseType; current is not null; current = current.BaseType)
            if (current.ToDisplayString() == "Atheriz.Core.Objects.Script") return true;
        return false;
    }

    private static IEnumerable<HookMethod> CollectMethods(INamedTypeSymbol type, IReadOnlyDictionary<string, IFieldSymbol> contracts)
    {
        var overridden = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        for (INamedTypeSymbol? current = type; current is not null; current = current.BaseType)
        {
            foreach (var method in current.GetMembers().OfType<IMethodSymbol>())
                if (method.OverriddenMethod is not null) overridden.Add(method.OverriddenMethod);
        }

        for (INamedTypeSymbol? current = type; current is not null; current = current.BaseType)
        {
            if (current.ToDisplayString() == "Atheriz.Core.Objects.Script") break;
            foreach (var method in current.GetMembers().OfType<IMethodSymbol>())
            {
                if (method.MethodKind != MethodKind.Ordinary || method.IsStatic || overridden.Contains(method)) continue;
                if (!ReferenceEquals(current, type) && method.DeclaredAccessibility == Accessibility.Private) continue;
                var sites = new Dictionary<string, HookKindValue>(StringComparer.Ordinal);
                foreach (var attribute in method.GetAttributes())
                {
                    var kind = MarkerKind(attribute);
                    if (kind == HookKindValue.None) continue;
                    var explicitSite = attribute.ConstructorArguments.FirstOrDefault().Value as string;
                    string site = explicitSite ?? method.Name;
                    if (contracts.TryGetValue(site, out var field)) site = (string)field.ConstantValue!;
                    else if (explicitSite is null && !site.StartsWith("at_", StringComparison.OrdinalIgnoreCase)) continue;
                    sites.TryGetValue(site, out var prior);
                    sites[site] = prior | kind;
                }
                foreach (var site in sites)
                {
                    contracts.TryGetValue(site.Key, out var field);
                    yield return new HookMethod(method, site.Value, site.Key, field);
                }
            }
        }
    }

    private static HookKindValue MarkerKind(AttributeData attribute) => attribute.AttributeClass?.ToDisplayString() switch
    {
        "Atheriz.Core.Objects.BeforeAttribute" => HookKindValue.Before,
        "Atheriz.Core.Objects.AfterAttribute" => HookKindValue.After,
        "Atheriz.Core.Objects.ReplaceAttribute" => HookKindValue.Replace,
        _ => HookKindValue.None,
    };

    private static string BuildScript(INamedTypeSymbol type, HookMethod[] methods)
    {
        if (methods.Length == 0) return string.Empty;
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        var lines = new List<string> { "    protected override global::System.Collections.Generic.IReadOnlyList<global::Atheriz.Core.Objects.HookBinding> GetHookBindings()", "    {", "        return [" };
        foreach (var method in methods)
            lines.Add("            " + BuildBinding(method) + ",");
        lines.Add("        ];");
        lines.Add("    }");
        string declaration = BuildDeclaration(type, string.Join("\n", lines));
        INamedTypeSymbol? containing = type.ContainingType;
        while (containing is not null)
        {
            declaration = BuildDeclaration(containing, declaration);
            containing = containing.ContainingType;
        }
        if (!type.ContainingNamespace.IsGlobalNamespace)
            declaration = $"namespace {type.ContainingNamespace.ToDisplayString()}\n{{\n{declaration}\n}}";
        sb.AppendLine(declaration);
        return sb.ToString();
    }

    private static string BuildBinding(HookMethod hook)
    {
        IMethodSymbol method = hook.Method;
        string name = hook.Field is { } field
            ? $"global::Atheriz.Core.Objects.HookNames.{field.Name}"
            : FormatStringLiteral(hook.Site);
        string display = $"$\"{{GetType().Name}}.{method.Name}\"";
        int required = RequiredCount(method);
        int count = method.Parameters.Length;
        string kind = string.Join(" | ", new[]
        {
            (hook.Kind & HookKindValue.Before) != 0 ? "Before" : null,
            (hook.Kind & HookKindValue.After) != 0 ? "After" : null,
            (hook.Kind & HookKindValue.Replace) != 0 ? "Replace" : null,
        }.Where(static value => value is not null)!);
        string kindExpression = $"global::Atheriz.Core.Objects.HookKind.{kind.Replace(" | ", " | global::Atheriz.Core.Objects.HookKind.")}";

        if (!CanBind(method))
            return $"global::Atheriz.Core.Objects.HookBinding.Unbindable({name}, {kindExpression}, {required}, {count}, {display}, \"signature not expressible as Action/Func\")";

        string delegateType = DelegateType(method);
        string defaults = string.Join(", ", method.Parameters.Select(static parameter => DefaultLiteral(parameter)));
        return $"global::Atheriz.Core.Objects.HookBinding.Create({name}, {kindExpression}, ({delegateType})this.{EscapeIdentifier(method.Name)}, {display}, {required}, new global::System.Object?[] {{ {defaults} }})";
    }

    private static bool CanBind(IMethodSymbol method)
    {
        if (method.IsGenericMethod || method.RefKind != RefKind.None || method.ReturnsByRef || method.Parameters.Length > 16) return false;
        if (method.ReturnType.IsRefLikeType || method.ReturnType.TypeKind is TypeKind.Pointer or TypeKind.FunctionPointer) return false;
        return method.Parameters.All(static parameter =>
            parameter.RefKind == RefKind.None
            && !parameter.Type.IsRefLikeType
            && parameter.Type.TypeKind is not (TypeKind.Pointer or TypeKind.FunctionPointer));
    }

    private static string DelegateType(IMethodSymbol method)
    {
        var args = method.Parameters.Select(static parameter => parameter.Type.ToDisplayString(TypeFormat)).ToList();
        if (method.ReturnsVoid)
            return args.Count == 0 ? "global::System.Action" : $"global::System.Action<{string.Join(", ", args)}>";
        args.Add(method.ReturnType.ToDisplayString(TypeFormat));
        return $"global::System.Func<{string.Join(", ", args)}>";
    }

    private static int RequiredCount(IMethodSymbol method)
    {
        int required = 0;
        foreach (var parameter in method.Parameters)
        {
            if (parameter.IsOptional) break;
            required++;
        }
        return required;
    }

    private static string DefaultLiteral(IParameterSymbol parameter)
    {
        if (!parameter.IsOptional) return "null";
        object? value = parameter.ExplicitDefaultValue;
        ITypeSymbol type = parameter.Type;
        ITypeSymbol valueType = type is INamedTypeSymbol
        {
            OriginalDefinition.SpecialType: SpecialType.System_Nullable_T,
            TypeArguments.Length: 1,
        } nullable ? nullable.TypeArguments[0] : type;
        if (value is null)
            return type.IsReferenceType
                || type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
                ? "null"
                : $"default({type.ToDisplayString(TypeFormat)})";
        string literal = FormatLiteral(value)
            ?? $"default({type.ToDisplayString(TypeFormat)})";
        if (valueType.TypeKind == TypeKind.Enum
            || valueType.SpecialType == SpecialType.System_IntPtr
            || valueType.SpecialType == SpecialType.System_UIntPtr)
            return $"({type.ToDisplayString(TypeFormat)}){literal}";
        return literal;
    }

    private static string FormatStringLiteral(string value) => SyntaxFactory.Literal(value).ToFullString();

    private static string? FormatLiteral(object? value) => value switch
    {
        string text => FormatStringLiteral(text),
        char character => SyntaxFactory.Literal(character).ToFullString(),
        bool boolean => boolean ? "true" : "false",
        sbyte signedByte => SyntaxFactory.Literal(signedByte).ToFullString(),
        byte byteValue => SyntaxFactory.Literal(byteValue).ToFullString(),
        short shortValue => SyntaxFactory.Literal(shortValue).ToFullString(),
        ushort ushortValue => SyntaxFactory.Literal(ushortValue).ToFullString(),
        int intValue => SyntaxFactory.Literal(intValue).ToFullString(),
        uint uintValue => SyntaxFactory.Literal(uintValue).ToFullString(),
        long longValue => SyntaxFactory.Literal(longValue).ToFullString(),
        ulong ulongValue => SyntaxFactory.Literal(ulongValue).ToFullString(),
        float floatValue => SyntaxFactory.Literal(floatValue).ToFullString(),
        double doubleValue => SyntaxFactory.Literal(doubleValue).ToFullString(),
        decimal decimalValue => SyntaxFactory.Literal(decimalValue).ToFullString(),
        _ => null,
    };

    private static string BuildDeclaration(INamedTypeSymbol type, string body)
    {
        var sb = new StringBuilder();
        sb.Append(AccessibilityKeyword(type.DeclaredAccessibility)).Append(' ');
        if (type.IsAbstract) sb.Append("abstract ");
        if (type.IsSealed) sb.Append("sealed ");
        sb.Append("partial class ").Append(EscapeIdentifier(type.Name));
        if (type.TypeParameters.Length > 0)
        {
            sb.Append('<').Append(string.Join(", ", type.TypeParameters.Select(TypeParameterDeclaration))).Append('>');
        }
        sb.AppendLine();
        foreach (var parameter in type.TypeParameters.Where(static parameter => HasConstraints(parameter)))
            sb.AppendLine("    " + Constraints(parameter));
        sb.AppendLine("{");
        sb.AppendLine(body);
        sb.Append('}');
        return sb.ToString();
    }

    private static string TypeParameterDeclaration(ITypeParameterSymbol parameter)
        => parameter.Variance switch
        {
            VarianceKind.In => "in " + EscapeIdentifier(parameter.Name),
            VarianceKind.Out => "out " + EscapeIdentifier(parameter.Name),
            _ => EscapeIdentifier(parameter.Name),
        };

    private static bool HasConstraints(ITypeParameterSymbol parameter)
        => parameter.HasReferenceTypeConstraint || parameter.HasValueTypeConstraint
            || parameter.HasUnmanagedTypeConstraint || parameter.HasNotNullConstraint
            || parameter.HasConstructorConstraint || parameter.ConstraintTypes.Length > 0;

    private static string Constraints(ITypeParameterSymbol parameter)
    {
        var values = new List<string>();
        if (parameter.HasReferenceTypeConstraint) values.Add("class");
        if (parameter.HasValueTypeConstraint) values.Add("struct");
        if (parameter.HasUnmanagedTypeConstraint) values.Add("unmanaged");
        if (parameter.HasNotNullConstraint) values.Add("notnull");
        values.AddRange(parameter.ConstraintTypes.Select(static type => type.ToDisplayString(TypeFormat)));
        if (parameter.HasConstructorConstraint) values.Add("new()");
        return $"where {EscapeIdentifier(parameter.Name)} : {string.Join(", ", values)}";
    }

    private static string AccessibilityKeyword(Accessibility accessibility) => accessibility switch
    {
        Accessibility.Public => "public",
        Accessibility.Internal => "internal",
        Accessibility.Protected => "protected",
        Accessibility.Private => "private",
        Accessibility.ProtectedOrInternal => "protected internal",
        Accessibility.ProtectedAndInternal => "private protected",
        _ => "internal",
    };

    private static string EscapeIdentifier(string name)
        => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;

    private static string ScriptSourceHint(INamedTypeSymbol type)
    {
        var sb = new StringBuilder("ScriptHooks.");
        foreach (char c in type.ToDisplayString()) sb.Append(char.IsLetterOrDigit(c) || c is '_' or '.' ? c : '_');
        return sb.Append(".g.cs").ToString();
    }

    private enum HookKindValue
    {
        None = 0,
        Before = 1,
        After = 2,
        Replace = 4,
    }

    private sealed class ScriptEntry(INamedTypeSymbol type, int order)
    {
        public INamedTypeSymbol Type { get; } = type;
        public int Order { get; } = order;
    }

    private sealed class HookMethod(IMethodSymbol method, HookKindValue kind, string site, IFieldSymbol? field)
    {
        public IMethodSymbol Method { get; } = method;
        public HookKindValue Kind { get; } = kind;
        public string Site { get; } = site;
        public IFieldSymbol? Field { get; } = field;
    }
}

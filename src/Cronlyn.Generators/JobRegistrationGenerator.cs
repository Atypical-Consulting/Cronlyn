using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cronlyn.Generators;

/// <summary>
/// Emits one <c>Add&lt;ClassName&gt;Job(this CronlynBuilder, Action&lt;JobBuilder&lt;TPayload&gt;&gt;? configure = null)</c> per
/// <c>[CronlynJob]</c> class, calling <c>CronlynBuilder.AddJob&lt;TJob, TPayload&gt;(name, JsonTypeInfo&lt;TPayload&gt;, configure)</c>
/// with generated JSON metadata (see <see cref="PayloadJson"/>). A job may be a class or a record class. Reports CRN001 (duplicate names),
/// CRN002 (two classes of the same name, whose methods would clash) and CRN030 (payload not serializable).
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class JobRegistrationGenerator : IIncrementalGenerator
{
    private static readonly SymbolDisplayFormat AnnotatedFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var jobs = context.SyntaxProvider.ForAttributeWithMetadataName(
                "Cronlyn.CronlynJobAttribute",
                static (node, _) => node is ClassDeclarationSyntax || node.IsKind(SyntaxKind.RecordDeclaration),
                static (attributeContext, _) => Describe(attributeContext))
            .Where(static job => job is not null)
            .Collect();

        context.RegisterSourceOutput(jobs, static (output, models) => Emit(output, models!));
    }

    private static JobModel? Describe(GeneratorAttributeSyntaxContext context)
    {
        var type = (INamedTypeSymbol)context.TargetSymbol;
        if (context.Attributes.FirstOrDefault()?.ConstructorArguments.FirstOrDefault().Value is not string name)
        {
            return null;
        }

        var compilation = context.SemanticModel.Compilation;
        var job = type.AllInterfaces.FirstOrDefault(i => PayloadJson.FullName(i.OriginalDefinition) == "Cronlyn.IJob`2")
            ?? type.AllInterfaces.FirstOrDefault(i => PayloadJson.FullName(i.OriginalDefinition) == "Cronlyn.IJob`1");
        var payload = job?.TypeArguments[0];
        var result = job?.TypeArguments.Length == 2 ? job.TypeArguments[1] : null;

        var jsonTypes = ImmutableArray<JsonTypeModel>.Empty;
        var serializable = true;
        foreach (var root in new[] { payload, result }.Where(t => t is not null))
        {
            var built = PayloadJson.Build(root!, compilation);
            serializable &= built is not null;
            jsonTypes = jsonTypes.AddRange(built ?? []);
        }

        // A generic, abstract or inaccessible class cannot be registered from generated code.
        var registrable = !type.IsGenericType && !type.IsAbstract && compilation.IsSymbolAccessibleWithin(type, compilation.Assembly)
            && (job is not null || type.AllInterfaces.Any(i => PayloadJson.FullName(i) == "Cronlyn.IJob"));

        return new JobModel(
            name,
            type.Name,
            type.ToDisplayString(PayloadJson.TypeFormat),
            payload?.ToDisplayString(AnnotatedFormat),
            result?.ToDisplayString(AnnotatedFormat),
            registrable,
            serializable,
            new EquatableArray<JsonTypeModel>(jsonTypes),
            LocationInfo.From(type.Locations[0]));
    }

    private static void Emit(SourceProductionContext output, ImmutableArray<JobModel> jobs)
    {
        foreach (var duplicates in jobs.GroupBy(j => j.Name, System.StringComparer.Ordinal).Where(g => g.Count() > 1))
        {
            foreach (var job in duplicates)
            {
                output.ReportDiagnostic(Diagnostic.Create(CronlynDiagnostics.DuplicateJobName, job.Location.ToLocation(), job.Name));
            }
        }

        foreach (var job in jobs.Where(j => !j.Serializable))
        {
            output.ReportDiagnostic(Diagnostic.Create(CronlynDiagnostics.PayloadNotSerializable, job.Location.ToLocation()));
        }

        var registered = jobs.Where(j => j.Registrable && j.Serializable).ToList();

        // The method name comes from the simple name: two classes with one method name (in different namespaces, or Pipeline and PipelineJob) would declare it twice.
        foreach (var clash in registered.GroupBy(j => MethodName(j.ClassName), System.StringComparer.Ordinal).Where(g => g.Count() > 1).ToList())
        {
            var names = clash.Select(j => j.TypeName.Replace("global::", "")).OrderBy(n => n, System.StringComparer.Ordinal).ToList();
            var classes = string.Join(", ", names.Take(names.Count - 1)) + " and " + names[names.Count - 1];
            foreach (var job in clash)
            {
                output.ReportDiagnostic(Diagnostic.Create(CronlynDiagnostics.DuplicateRegistrationMethod, job.Location.ToLocation(), classes, MethodName(job.ClassName)));
                registered.Remove(job);
            }
        }

        if (registered.Count == 0)
        {
            return;
        }

        var methods = new StringBuilder();
        var taken = new System.Collections.Generic.HashSet<string>(registered.Select(j => MethodName(j.ClassName)), System.StringComparer.Ordinal);
        foreach (var job in registered)
        {
            var method = MethodName(job.ClassName);
            var name = SymbolDisplay.FormatLiteral(job.Name, quote: true);
            methods.Append($"        /// <summary>Registers the <c>{job.Name}</c> job ({job.ClassName}).</summary>\n");
            if (job.PayloadType is null)
            {
                methods.Append($"        public static global::Cronlyn.CronlynBuilder {method}(this global::Cronlyn.CronlynBuilder builder, global::System.Action<global::Cronlyn.JobBuilder>? configure = null)\n");
                methods.Append($"            => builder.AddJob<{job.TypeName}>({name}, configure);\n");
                AppendForwarder(methods, taken, job.ClassName, "global::Cronlyn.JobBuilder");
                continue;
            }

            var arguments = job.ResultType is null ? $"{job.TypeName}, {job.PayloadType}" : $"{job.TypeName}, {job.PayloadType}, {job.ResultType}";
            var metadata = job.ResultType is null
                ? $"global::Cronlyn.Generated.CronlynJsonMetadata.Get<{job.PayloadType}>()"
                : $"global::Cronlyn.Generated.CronlynJsonMetadata.Get<{job.PayloadType}>(), global::Cronlyn.Generated.CronlynJsonMetadata.Get<{job.ResultType}>()";
            methods.Append($"        public static global::Cronlyn.CronlynBuilder {method}(this global::Cronlyn.CronlynBuilder builder, global::System.Action<global::Cronlyn.JobBuilder<{job.PayloadType}>>? configure = null)\n");
            methods.Append($"            => builder.AddJob<{arguments}>({name}, {metadata}, configure);\n");
            AppendForwarder(methods, taken, job.ClassName, $"global::Cronlyn.JobBuilder<{job.PayloadType}>");
        }

        var types = registered.SelectMany(j => j.JsonTypes).GroupBy(t => t.TypeName, System.StringComparer.Ordinal).Select(g => g.First()).ToList();
        var resolve = string.Concat(types.Select(t => $"        if (type == typeof({t.TypeName})) return Create_{t.Id}(options);\n"));

        output.AddSource("CronlynJobs.g.cs", $$"""
            // <auto-generated/>
            #nullable enable
            namespace Microsoft.Extensions.DependencyInjection
            {
                /// <summary>Registers the [CronlynJob] classes of this project.</summary>
                [global::System.CodeDom.Compiler.GeneratedCode("Cronlyn.Generators", "1.0.0")]
                internal static class CronlynGeneratedJobExtensions
                {
            {{methods}}    }
            }

            namespace Cronlyn.Generated
            {
            #nullable disable
                /// <summary>System.Text.Json metadata for the payloads and results of this project's jobs: no reflection, NativeAOT-safe.</summary>
                [global::System.CodeDom.Compiler.GeneratedCode("Cronlyn.Generators", "1.0.0")]
                internal sealed class CronlynJsonMetadata : global::System.Text.Json.Serialization.Metadata.IJsonTypeInfoResolver
                {
                    private static readonly global::System.Text.Json.JsonSerializerOptions s_options =
                        new(global::System.Text.Json.JsonSerializerDefaults.Web) { TypeInfoResolver = new CronlynJsonMetadata() };

                    public static global::System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> Get<T>()
                        => (global::System.Text.Json.Serialization.Metadata.JsonTypeInfo<T>)s_options.GetTypeInfo(typeof(T));

                    public global::System.Text.Json.Serialization.Metadata.JsonTypeInfo GetTypeInfo(global::System.Type type, global::System.Text.Json.JsonSerializerOptions options)
                    {
            {{resolve}}            return null;
                    }

            {{string.Join("\n", types.Select(t => t.Members))}}    }
            }

            """);
    }

    /// <summary>The registration method of a class: <c>Add{ClassName}Job</c>, counting a trailing <c>Job</c> once (a class named exactly <c>Job</c> keeps <c>AddJobJob</c>, never <c>AddJob</c>).</summary>
    internal static string MethodName(string className)
        => className.Length > 3 && className.EndsWith("Job", System.StringComparison.Ordinal) ? $"Add{className}" : $"Add{className}Job";

    // Before 0.4 every class got Add{ClassName}Job; keep that name callable for one release, pointing at the new one.
    private static void AppendForwarder(StringBuilder methods, System.Collections.Generic.HashSet<string> taken, string className, string builderType)
    {
        var method = MethodName(className);
        var old = $"Add{className}Job";
        // No forwarder when the old name is a real method of another job (FooJob and FooJobJob): that one wins.
        if (method == old || taken.Contains(old))
        {
            return;
        }

        methods.Append($"        /// <summary>Use <c>{method}</c>.</summary>\n");
        methods.Append($"        [global::System.Obsolete(\"Use {method}; {old} will be removed in a later version.\")]\n");
        methods.Append("        [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]\n");
        methods.Append($"        public static global::Cronlyn.CronlynBuilder {old}(this global::Cronlyn.CronlynBuilder builder, global::System.Action<{builderType}>? configure = null)\n");
        methods.Append($"            => {method}(builder, configure);\n");
    }
}

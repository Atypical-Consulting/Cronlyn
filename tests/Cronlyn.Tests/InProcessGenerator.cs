using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Cronlyn.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Cronlyn.Tests;

/// <summary>
/// Runs the Cronlyn generator loaded in this process (not the build-time copy), so a mutated generator is caught: Stryker swaps the
/// generator assembly but cannot rebuild the test project. Shared with Cronlyn.Properties.
/// </summary>
internal static class InProcessGenerator
{
    private static readonly CSharpParseOptions ParseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);

    private static readonly CSharpCompilationOptions CompilationOptions = new(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable);

    private static readonly MetadataReference[] References = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator)
        .Where(path => path != typeof(InProcessGenerator).Assembly.Location)
        .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
        .ToArray();

    private static readonly Lazy<Assembly> PayloadsAssembly = new(() =>
    {
        using var stream = typeof(InProcessGenerator).Assembly.GetManifestResourceStream("Payloads.cs")!;
        var (output, diagnostics) = Generate(new StreamReader(stream).ReadToEnd());
        diagnostics.ShouldBeEmpty();
        using var image = new MemoryStream();
        var emitted = output.Emit(image);
        emitted.Success.ShouldBeTrue(string.Join("\n", emitted.Diagnostics));
        image.Position = 0;
        return new AssemblyLoadContext("payloads").LoadFromStream(image);
    });

    /// <summary>Payloads.cs compiled with the in-process generator.</summary>
    public static Assembly Payloads => PayloadsAssembly.Value;

    /// <summary>Web defaults with the metadata the in-process generator wrote for Payloads.cs.</summary>
    public static JsonSerializerOptions GeneratedOptions { get; } = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new DeferredResolver(),
    };

    public static Type PayloadType(Type compiledHere) => Payloads.GetType(compiledHere.FullName!)!;

    public static (IReadOnlyList<Diagnostic> Diagnostics, string Generated) Run(string source)
    {
        var (output, diagnostics) = Generate(source);
        return (diagnostics, string.Concat(output.SyntaxTrees.Skip(1).Select(t => t.ToString())));
    }

    private static (Compilation Output, IReadOnlyList<Diagnostic> Diagnostics) Generate(string source)
    {
        var compilation = CSharpCompilation.Create("InProcess", [CSharpSyntaxTree.ParseText(source, ParseOptions)], References, CompilationOptions);
        CSharpGeneratorDriver.Create(new JobRegistrationGenerator().AsSourceGenerator()).WithUpdatedParseOptions(ParseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        return (output, diagnostics);
    }

    private sealed class DeferredResolver : IJsonTypeInfoResolver
    {
        private readonly Lazy<IJsonTypeInfoResolver> _inner = new(() =>
            (IJsonTypeInfoResolver)Activator.CreateInstance(Payloads.GetType("Cronlyn.Generated.CronlynJsonMetadata")!, nonPublic: true)!);

        public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options) => _inner.Value.GetTypeInfo(type, options);
    }
}

using System.Collections.Immutable;
using Cronlyn.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Cronlyn.Specs.Support;

// Owned by the GEN work package.
public sealed partial class CronlynTestContext
{
    /// <summary>The C# sources of the project "the project is compiled" compiles (Given steps add to it).</summary>
    public List<string> Sources { get; } = [];

    public CompilationOutcome? Compilation { get; set; }
}

/// <summary>The result of compiling test sources with the Cronlyn generator and analyzers, against the Cronlyn assemblies.</summary>
public sealed record CompilationOutcome(Compilation Compilation, ImmutableArray<Diagnostic> Diagnostics, GeneratorDriverRunResult GeneratorResult)
{
    public bool Succeeded => !Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);

    /// <summary>Diagnostics formatted as in a build log: "CRN001: Duplicate job name 'send-welcome-email'".</summary>
    public IEnumerable<string> Messages => Diagnostics.Select(d => $"{d.Id}: {d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)}");
}

public static class CompilationHarness
{
    private const string GlobalUsings = """
        global using System;
        global using System.Collections.Generic;
        global using System.IO;
        global using System.Linq;
        global using System.Threading;
        global using System.Threading.Tasks;
        global using Cronlyn;
        """;

    public static async Task<CompilationOutcome> CompileAsync(IEnumerable<string> sources)
    {
        var parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);
        var trees = sources.Append(GlobalUsings).Select(s => CSharpSyntaxTree.ParseText(s, parseOptions));
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create(
            "TestProject",
            trees,
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        var assembly = typeof(JobRegistrationGenerator).Assembly;
        var generators = assembly.GetTypes()
            .Where(t => typeof(IIncrementalGenerator).IsAssignableFrom(t) && !t.IsAbstract)
            .Select(t => ((IIncrementalGenerator)Activator.CreateInstance(t)!).AsSourceGenerator());
        var analyzers = assembly.GetTypes()
            .Where(t => typeof(DiagnosticAnalyzer).IsAssignableFrom(t) && !t.IsAbstract)
            .Select(t => (DiagnosticAnalyzer)Activator.CreateInstance(t)!)
            .ToImmutableArray();

        GeneratorDriver driver = CSharpGeneratorDriver.Create(generators, parseOptions: parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var generatorDiagnostics);

        var diagnostics = analyzers.IsEmpty
            ? output.GetDiagnostics()
            : await output.WithAnalyzers(analyzers).GetAllDiagnosticsAsync();

        return new CompilationOutcome(output, generatorDiagnostics.AddRange(diagnostics), driver.GetRunResult());
    }
}

using System.Collections.Immutable;
using Cronlyn.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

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

    private static readonly CSharpParseOptions ParseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);

    private static readonly CSharpCompilationOptions Options = new(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable);

    private static readonly MetadataReference[] References = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator)
        .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
        .ToArray();

    private static readonly System.Reflection.Assembly GeneratorAssembly = typeof(JobRegistrationGenerator).Assembly;

    private static ImmutableArray<DiagnosticAnalyzer> Analyzers { get; } = [.. GeneratorAssembly.GetTypes()
        .Where(t => typeof(DiagnosticAnalyzer).IsAssignableFrom(t) && !t.IsAbstract)
        .Select(t => (DiagnosticAnalyzer)Activator.CreateInstance(t)!)];

    public static async Task<CompilationOutcome> CompileAsync(IEnumerable<string> sources)
    {
        var trees = sources.Append(GlobalUsings).Select(s => CSharpSyntaxTree.ParseText(s, ParseOptions));
        var compilation = CSharpCompilation.Create("TestProject", trees, References, Options);

        var generators = GeneratorAssembly.GetTypes()
            .Where(t => typeof(IIncrementalGenerator).IsAssignableFrom(t) && !t.IsAbstract)
            .Select(t => ((IIncrementalGenerator)Activator.CreateInstance(t)!).AsSourceGenerator());

        GeneratorDriver driver = CSharpGeneratorDriver.Create(generators, parseOptions: ParseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var generatorDiagnostics);

        var diagnostics = await output.WithAnalyzers(Analyzers).GetAllDiagnosticsAsync();
        return new CompilationOutcome(output, generatorDiagnostics.AddRange(diagnostics), driver.GetRunResult());
    }

    /// <summary>
    /// Opens <paramref name="sources"/> in a workspace, applies the first code fix the Cronlyn code fix providers offer for the first
    /// <paramref name="diagnosticId"/>, and returns the sources after the fix (as an IDE or a coding assistant would).
    /// </summary>
    public static async Task<IReadOnlyList<string>> ApplyCodeFixAsync(IReadOnlyList<string> sources, string diagnosticId)
    {
        using var workspace = new AdhocWorkspace();
        var project = workspace.AddProject(ProjectInfo.Create(
            ProjectId.CreateNewId(), VersionStamp.Default, "TestProject", "TestProject", LanguageNames.CSharp,
            compilationOptions: Options, parseOptions: ParseOptions, metadataReferences: References));
        var documentIds = new List<DocumentId>();
        foreach (var source in sources.Append(GlobalUsings))
        {
            var added = project.AddDocument($"Source{documentIds.Count}.cs", SourceText.From(source));
            documentIds.Add(added.Id);
            project = added.Project;
        }

        var solution = project.Solution;

        var compilation = (await solution.GetProject(project.Id)!.GetCompilationAsync())!;
        var diagnostic = (await compilation.WithAnalyzers(Analyzers).GetAnalyzerDiagnosticsAsync()).First(d => d.Id == diagnosticId);
        var document = solution.GetDocument(diagnostic.Location.SourceTree)!;

        var actions = new List<CodeAction>();
        foreach (var provider in GeneratorAssembly.GetTypes()
            .Where(t => typeof(CodeFixProvider).IsAssignableFrom(t) && !t.IsAbstract)
            .Select(t => (CodeFixProvider)Activator.CreateInstance(t)!)
            .Where(p => p.FixableDiagnosticIds.Contains(diagnosticId)))
        {
            await provider.RegisterCodeFixesAsync(new CodeFixContext(document, diagnostic, (action, _) => actions.Add(action), CancellationToken.None));
        }

        var operation = (await actions.First().GetOperationsAsync(CancellationToken.None)).OfType<ApplyChangesOperation>().Single();
        var fixedSources = new List<string>();
        foreach (var id in documentIds.Take(sources.Count))
        {
            fixedSources.Add((await operation.ChangedSolution.GetDocument(id)!.GetTextAsync()).ToString());
        }

        return fixedSources;
    }
}

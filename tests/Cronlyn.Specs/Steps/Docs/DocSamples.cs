using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cronlyn.Specs.Steps.Docs;

/// <summary>A <c>```csharp</c> block of a docs page. <paramref name="Line"/> is the line of its opening fence (1-based).</summary>
public sealed record DocSample(string File, int Line, string Code, string? SkipReason);

/// <summary>A block that does not compile, with its errors mapped to lines of the docs page.</summary>
public sealed record DocSampleFailure(DocSample Sample, IReadOnlyList<string> Errors)
{
    public override string ToString() => $"{Sample.File}:{Sample.Line}\n    {string.Join("\n    ", Errors)}";
}

/// <summary>
/// Compiles the C# blocks of <c>docs/*.md</c>, one compilation per block, with the Cronlyn source generator and analyzers
/// (<see cref="CompilationHarness"/>). Fragments are wrapped: type declarations stay at the top level, statements go into the body
/// of an async method of <c>Snippet</c>, whose fields stand for the variables the pages assume (<c>builder</c>, <c>cronlyn</c>, <c>jobs</c>...).
/// The stub types the pages assume (<c>AppDbContext</c>, <c>IEmailSender</c>, jobs such as <c>GeneratePdf</c>) live in
/// <c>DocSampleHarness.cs.txt</c>; a stub is left out of a block's compilation when the block declares a type of the same name.
/// A block opts out with <c>&lt;!-- snippet: skip &lt;reason&gt; --&gt;</c> on the line before its fence; keep that for content that
/// is genuinely not C# that compiles (pseudo-code, a deliberate error).
/// </summary>
public static partial class DocSamples
{
    public static IReadOnlyList<DocSample> Extract(string docsFolder) =>
        Extract(Directory.GetFiles(docsFolder, "*.md").Order(StringComparer.Ordinal));

    public static async Task<IReadOnlyList<DocSampleFailure>> CompileAsync(IEnumerable<DocSample> samples)
    {
        var harness = CSharpSyntaxTree.ParseText(await File.ReadAllTextAsync(HarnessPath)).GetCompilationUnitRoot();
        var outcomes = await Task.WhenAll(samples.Where(s => s.SkipReason is null).Select(s => CompileAsync(s, harness)));
        return [.. outcomes.OfType<DocSampleFailure>()];
    }

    private static string HarnessPath => Path.Combine(Dotnet.RepositoryRoot, "tests", "Cronlyn.Specs", "Steps", "Docs", "DocSampleHarness.cs.txt");

    private static async Task<DocSampleFailure?> CompileAsync(DocSample sample, CompilationUnitSyntax harness)
    {
        var (wrapped, declared) = Wrap(sample);
        var stubs = harness.RemoveNodes(
            harness.Members.OfType<BaseTypeDeclarationSyntax>().Where(t => declared.Contains(t.Identifier.ValueText)),
            SyntaxRemoveOptions.KeepNoTrivia)!;

        var outcome = await CompilationHarness.CompileAsync([stubs.ToFullString(), wrapped]);
        var errors = outcome.Diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d =>
            {
                var span = d.Location.GetMappedLineSpan();
                var where = span.HasMappedPath ? $"{span.Path}:{span.StartLinePosition.Line + 1}" : "(harness)";
                return $"{where}: {d.Id}: {d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)}";
            })
            .Distinct()
            .ToList();
        return errors.Count == 0 ? null : new DocSampleFailure(sample, errors);
    }

    /// <summary>Wraps a block into a compilation unit whose <c>#line</c> directives map back to the page.</summary>
    public static (string Source, HashSet<string> DeclaredTypes) Wrap(DocSample sample)
    {
        var tree = CSharpSyntaxTree.ParseText(sample.Code, CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview));
        var root = tree.GetCompilationUnitRoot();
        var firstLine = sample.Line + 1;

        string Mapped(SyntaxNode node) =>
            $"\n#line {firstLine + tree.GetLineSpan(node.FullSpan).StartLinePosition.Line} \"{sample.File}\"\n{node.ToFullString()}\n";

        var source = new StringBuilder();
        foreach (var usingDirective in root.Usings)
        {
            source.Append(Mapped(usingDirective));
        }

        var declared = new HashSet<string>(StringComparer.Ordinal);
        var statements = new StringBuilder();
        foreach (var member in root.Members)
        {
            if (member is GlobalStatementSyntax)
            {
                statements.Append(Mapped(member));
            }
            else
            {
                if (member is BaseTypeDeclarationSyntax type)
                {
                    declared.Add(type.Identifier.ValueText);
                }

                // A job declared inside a namespace (the tutorial's Jobs/*.cs files) still clashes with the stub of the same
                // name: job names and the generated Add<Name>Job methods are global, whatever the namespace.
                declared.UnionWith(member.DescendantNodes().OfType<ClassDeclarationSyntax>()
                    .Where(c => c.AttributeLists.SelectMany(l => l.Attributes).Any(a => a.Name.ToString() is "CronlynJob" or "CronlynJobAttribute"))
                    .Select(c => c.Identifier.ValueText));
                source.Append(Mapped(member));
            }
        }

        source.Append("\n#line default\npublic sealed partial class Snippet\n{\n    public async Task RunAsync()\n    {\n");
        source.Append(statements);
        source.Append("\n#line default\n    }\n}\n");
        return (source.ToString(), declared);
    }

    [GeneratedRegex(@"^\s*<!--\s*snippet:\s*skip\s+(\S.*?)\s*-->\s*$")]
    private static partial Regex SkipMarker();

    public static IReadOnlyList<DocSample> Extract(IEnumerable<string> markdownFiles)
    {
        var samples = new List<DocSample>();
        foreach (var path in markdownFiles)
        {
            var file = Path.GetRelativePath(Dotnet.RepositoryRoot, path).Replace('\\', '/');
            var lines = File.ReadAllLines(path);
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i].Trim() != "```csharp")
                {
                    continue;
                }

                var start = i;
                var code = new StringBuilder();
                for (i++; i < lines.Length && lines[i].Trim() != "```"; i++)
                {
                    code.AppendLine(lines[i]);
                }

                var previous = lines.Take(start).LastOrDefault(l => l.Trim().Length > 0) ?? "";
                var skip = SkipMarker().Match(previous);
                samples.Add(new DocSample(file, start + 1, code.ToString(), skip.Success ? skip.Groups[1].Value.Trim() : null));
            }
        }

        return samples;
    }
}

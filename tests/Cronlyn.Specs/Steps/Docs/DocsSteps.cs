using System.IO.Compression;
using System.Text.RegularExpressions;

namespace Cronlyn.Specs.Steps.Docs;

/// <summary>DOCS work package: AIReadableDocumentation. See STEPS.md.</summary>
[Binding]
public sealed partial class DocsSteps : IDisposable
{
    private string _docsFolder = Path.Combine(Dotnet.RepositoryRoot, "docs");
    private string? _packOutput;
    private string? _package;
    private IReadOnlyList<DocSample> _samples = [];
    private IReadOnlyList<DocSampleFailure> _failures = [];

    [Given(@"^the repository's ""([^""]+)"" folder$")]
    public void GivenTheRepositorysFolder(string folder)
    {
        _docsFolder = Path.Combine(Dotnet.RepositoryRoot, folder);
        Directory.Exists(_docsFolder).ShouldBeTrue($"{_docsFolder} does not exist.");
    }

    [Then(@"^""([^""]+)"" follows the llmstxt\.org format: an H1 title, a blockquote summary and sections of Markdown links$")]
    public void ThenFollowsTheLlmstxtFormat(string file)
    {
        var lines = File.ReadAllLines(Path.Combine(Dotnet.RepositoryRoot, file)).Where(l => l.Trim().Length > 0).ToList();

        lines.ShouldNotBeEmpty($"{file}: the first line must be an H1 title (\"# Name\").");
        H1().IsMatch(lines[0]).ShouldBeTrue($"{file}: the first line must be an H1 title (\"# Name\").");
        var firstSection = lines.FindIndex(l => l.StartsWith("## ", StringComparison.Ordinal));
        firstSection.ShouldBeGreaterThan(0, $"{file}: no \"## \" section.");
        lines.Skip(1).Take(firstSection - 1).ShouldContain(l => l.StartsWith("> ", StringComparison.Ordinal), $"{file}: no blockquote summary (\"> ...\") before the first section.");

        var bad = lines.Skip(firstSection).Where(l => !l.StartsWith("## ", StringComparison.Ordinal) && !LinkItem().IsMatch(l)).ToList();
        bad.ShouldBeEmpty($"{file}: lines in sections must be \"- [title](url)\" or \"- [title](url): description\":\n{string.Join('\n', bad)}");
    }

    [Then(@"^every page in ""([^""]+)"" is linked from ""([^""]+)"" with a one-line description$")]
    public void ThenEveryPageIsLinkedWithADescription(string folder, string file)
    {
        var described = Links(file).Where(l => l.Description.Length > 0).Select(l => TargetPath(l.Url)).ToHashSet(StringComparer.Ordinal);
        var missing = Directory.GetFiles(Path.Combine(Dotnet.RepositoryRoot, folder), "*.md")
            .Select(Path.GetFileName)
            .Where(page => !described.Contains(page!))
            .ToList();
        missing.ShouldBeEmpty($"Pages not linked from {file} with a description: {string.Join(", ", missing)}");
    }

    [Then(@"^every link in ""([^""]+)"" points to an existing page in ""([^""]+)""$")]
    public void ThenEveryLinkPointsToAnExistingPage(string file, string folder)
    {
        var root = Path.Combine(Dotnet.RepositoryRoot, folder);
        var broken = Links(file)
            .Where(l => l.Url.Contains("://", StringComparison.Ordinal) || !File.Exists(Path.Combine(root, TargetPath(l.Url))))
            .Select(l => l.Url)
            .ToList();
        broken.ShouldBeEmpty($"Links in {file} that do not point to a page in {folder}: {string.Join(", ", broken)}");
    }

    [When(@"^the ""([^""]+)"" package is packed$")]
    public async Task WhenThePackageIsPacked(string project)
    {
        _packOutput = Dotnet.NewTempDirectory("cronlyn-pack");
        await Dotnet.PackAsync(project, _packOutput);
        _package = Directory.GetFiles(_packOutput, $"{project}.*.nupkg").Single(p => !p.EndsWith(".symbols.nupkg", StringComparison.Ordinal));
    }

    [Then(@"^the package contains an ""([^""]+)"" file at its root$")]
    public void ThenThePackageContainsAFileAtItsRoot(string fileName)
    {
        using var zip = ZipFile.OpenRead(_package!);
        zip.Entries.ShouldContain(e => e.FullName == fileName);
    }

    [When(@"^every C# code block in the ""([^""]+)"" folder is compiled against the current Cronlyn source$")]
    public async Task WhenEveryCodeBlockIsCompiled(string folder)
    {
        _samples = DocSamples.Extract(Path.Combine(Dotnet.RepositoryRoot, folder));
        _failures = await DocSamples.CompileAsync(_samples);
    }

    [Then(@"^every block compiles$")]
    public void ThenEveryBlockCompiles()
    {
        _samples.ShouldNotBeEmpty();
        var skipped = _samples.Where(s => s.SkipReason is not null).Select(s => $"{s.File}:{s.Line} ({s.SkipReason})").ToList();
        _failures.ShouldBeEmpty($"{_failures.Count} of {_samples.Count} C# blocks do not compile ({skipped.Count} skipped: {string.Join(", ", skipped)}):\n{string.Join('\n', _failures)}");
    }

    public void Dispose()
    {
        if (_packOutput is not null)
        {
            Directory.Delete(_packOutput, recursive: true);
        }
    }

    private static IEnumerable<(string Url, string Description)> Links(string file) =>
        File.ReadLines(Path.Combine(Dotnet.RepositoryRoot, file))
            .Select(l => LinkItem().Match(l))
            .Where(m => m.Success)
            .Select(m => (m.Groups["url"].Value, m.Groups["description"].Value.Trim()));

    /// <summary>The page a link points to, without its anchor.</summary>
    private static string TargetPath(string url) => url.Split('#')[0];

    [GeneratedRegex(@"^# \S")]
    private static partial Regex H1();

    [GeneratedRegex(@"^- \[[^\]]+\]\((?<url>[^)\s]+)\)(?::\s*(?<description>\S.*))?$")]
    private static partial Regex LinkItem();

    [Then(@"^the package contains every page of the ""([^""]+)"" folder and its ""([^""]+)"" under ""([^""]+)""$")]
    public void ThenThePackageContainsTheDocs(string folder, string index, string packagePath)
    {
        using var zip = ZipFile.OpenRead(_package!);
        var packed = zip.Entries.Select(e => e.FullName).ToHashSet(StringComparer.Ordinal);
        var missing = Directory.GetFiles(Path.Combine(Dotnet.RepositoryRoot, folder), "*.md")
            .Select(Path.GetFileName)
            .Append(index)
            .Select(page => packagePath + page)
            .Where(entry => !packed.Contains(entry))
            .ToList();
        missing.ShouldBeEmpty($"Missing from {Path.GetFileName(_package)}: {string.Join(", ", missing)}");
    }
}

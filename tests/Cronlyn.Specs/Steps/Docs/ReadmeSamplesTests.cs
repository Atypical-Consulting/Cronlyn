namespace Cronlyn.Specs.Steps.Docs;

/// <summary>
/// The C# blocks of the root README.md and of every package README (src/*/README.md, shown on nuget.org) compile against the
/// current source, with the same harness as docs/*.md (AIReadableDocumentation.feature, "Keep code samples compilable").
/// </summary>
public sealed class ReadmeSamplesTests
{
    [Fact]
    public async Task Every_readme_code_block_compiles()
    {
        var readmes = Directory.GetDirectories(Path.Combine(Dotnet.RepositoryRoot, "src"))
            .Select(project => Path.Combine(project, "README.md"))
            .Where(File.Exists)
            .Prepend(Path.Combine(Dotnet.RepositoryRoot, "README.md"))
            .Order(StringComparer.Ordinal);

        var samples = DocSamples.Extract(readmes);
        var failures = await DocSamples.CompileAsync(samples);

        samples.ShouldNotBeEmpty();
        failures.ShouldBeEmpty($"{failures.Count} of {samples.Count} README C# blocks do not compile:\n{string.Join('\n', failures)}");
    }
}

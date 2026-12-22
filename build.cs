#!/usr/bin/env dotnet
#:package Isotope
#:package Isotope.DotNet
// Cronlyn's build (Isotope): `dotnet run build.cs` lists the targets, `dotnet run build.cs -- test` runs one.
// CI and the release run these same targets. Independent targets named together run in parallel, and most of these write the same
// obj/ folders: name one at a time, as CI does.
using System.Text.Json.Nodes;
using Isotope;

return await new CronlynBuild(args).Run();

internal sealed partial class CronlynBuild(string[] args) : IsotopeBuild(args)
{
    private const string Solution = "Cronlyn.slnx";
    private const string Specs = "tests/Cronlyn.Specs";
    private const string Net10 = "-p:CronlynTargetFramework=net10.0";

    // --timeout: a test application still running after that long (a hung scenario) is stopped, and the target fails at once.
    private static readonly string[] Fast = ["--filter-not-trait", "Category=infra", "--filter-not-trait", "Category=slow", "--timeout", "10m"];

    [Target]
    private static Cmd Restore() => DotNet.Restore(Solution);

    [Target, After(nameof(Restore))]
    private static Cmd Compile() => DotNet.Build(Solution, noRestore: true, extra: ["-warnaserror"]);

    // v1 and v2, without Docker and the slow suites.
    [Target, After(nameof(Compile))]
    private static Cmd Test() => DotNet.Test(noBuild: true, extra: ["--", .. Fast]);

    // Testcontainers starts PostgreSQL, SQL Server, MySQL and Redis: needs Docker.
    [Target, After(nameof(Compile))]
    private static Cmd TestInfra() =>
        DotNet.Test(noBuild: true, extra: ["--", "--filter-trait", "Category=infra", "--filter-not-trait", "Category=slow", "--timeout", "15m"]);

    // E2E, chaos and the demo: needs Docker, Google Chrome, Node.js and uv, and takes many minutes.
    [Target, After(nameof(Compile))]
    private static Cmd TestSlow() => DotNet.Test(noBuild: true, extra: ["--", "--filter-trait", "Category=slow"]);

    // The unit tests and the specs on .NET 10, against the net10.0 build of the packages: needs the .NET 10 runtime.
    [Target]
    private static Cmd[] TestNet10() =>
    [
        new("dotnet", "test", "--project", "tests/Cronlyn.Tests", Net10, "--", "--timeout", "10m"),
        new("dotnet", ["test", "--project", Specs, Net10, "--", .. Fast]),
    ];

    // .editorconfig: whitespace, code style and analyzer rules. The build enforces them too; this reports every file at once.
    // The source generator is built first: without its output, the usings its generated extension methods need look unnecessary (IDE0005).
    [Target]
    private static Cmd[] Format() =>
    [
        DotNet.Build("src/Cronlyn.Generators/Cronlyn.Generators.csproj"),
        new("dotnet", "format", Solution, "--verify-no-changes"),
    ];

    // markdownlint-cli2, gherklin, ESLint and Stylelint (package.json), then the factory floor's pure layout, checked with Node's assert.
    [Target]
    private static Cmd[] Lint() => [new("npm", "ci"), new("npm", "run", "lint"), new("node", "tests/js/scene-layout.check.mjs")];

    // EnablePackageValidation (Directory.Build.props) fails the pack on an invalid package. Each package holds lib/net10.0 and lib/net11.0.
    [Target]
    private static Cmd Pack() => DotNet.Pack(Solution, "Release", output: "artifacts/packages");

    // Fails on a high or critical vulnerability in a direct or transitive package; lists the others.
    [Target, After(nameof(Restore))]
    private static async Task<Step> Audit(CancellationToken ct)
    {
        using var json = new StringWriter();
        var list = await Sh.Run("dotnet", ["list", Solution, "package", "--vulnerable", "--include-transitive", "--format", "json"], ct, output: json);
        if (list is not Ok)
        {
            return list;
        }

        var projects = JsonNode.Parse(json.ToString())?["projects"]?.AsArray() ?? [];
        if (projects.Count == 0)
        {
            return new CheckFailed("dotnet list package named no project, so nothing was audited");
        }

        var found = (
            from project in projects
            from framework in Items(project, "frameworks")
            from package in Items(framework, "topLevelPackages").Concat(Items(framework, "transitivePackages"))
            from vulnerability in Items(package, "vulnerabilities")
            select $"{vulnerability?["severity"]} {package?["id"]} {package?["resolvedVersion"]} {vulnerability?["advisoryurl"]}")
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        found.ForEach(Console.WriteLine);

        var blocking = found.Where(line => line.StartsWith("High ", StringComparison.OrdinalIgnoreCase) || line.StartsWith("Critical ", StringComparison.OrdinalIgnoreCase)).ToList();
        return blocking.Count == 0 ? new Ok() : new CheckFailed("High or critical vulnerability in a dependency: " + string.Join("; ", blocking));
    }

    // Informational: never fails on an old package.
    [Target, After(nameof(Restore))]
    private static Cmd Outdated() => new("dotnet", "list", Solution, "package", "--outdated");

    private static JsonArray Items(JsonNode? node, string name) => node?[name]?.AsArray() ?? [];
}

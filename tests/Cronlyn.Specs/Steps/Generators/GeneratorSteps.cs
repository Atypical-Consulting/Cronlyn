using System.Globalization;
using System.Runtime.Loader;
using System.Text.Json;
using Cronlyn.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Specs.Steps.Generators;

/// <summary>
/// GEN work package: JobDefinitionAndRegistration (source generator, duplicate names) and RoslynAnalyzersAndCodeFixes.
/// Given steps add C# sources to <see cref="CronlynTestContext.Sources"/>; the shared "the project is compiled" compiles them. See STEPS.md.
/// </summary>
[Binding]
public sealed class GeneratorSteps(CronlynTestContext context)
{
    private static readonly string[] WelcomeTags = ["welcome"];

    private const string Usings = "using Microsoft.Extensions.DependencyInjection;\n";

    private readonly Dictionary<string, string> _classOfJob = [];
    private string _kind = "class";
    private string? _className;
    private string? _payloadName;

    // ---- Job definition and registration ----

    [Given(@"^a (class|record) ""([^""]+)"" implementing IJob<(\w+)>$")]
    public void GivenAClassImplementingIJob(string kind, string className, string payload)
    {
        _kind = kind;
        _className = className;
        _payloadName = payload;
    }

    [Given(@"^the (?:class|record) is marked with \[CronlynJob\(""([^""]+)""\)\]$")]
    public void GivenTheClassIsMarkedWithCronlynJob(string name) => context.Sources.Add($$"""
        public sealed record {{_payloadName}}(int UserId, string Email, IReadOnlyList<string> Tags);

        [CronlynJob("{{name}}")]
        public sealed {{_kind}} {{_className}} : IJob<{{_payloadName}}>
        {
            public Task ExecuteAsync({{_payloadName}} payload, JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
        }
        """);

    [Then(@"^a generated method ""([^""]+)"" exists on the Cronlyn builder$")]
    public void ThenAGeneratedMethodExistsOnTheCronlynBuilder(string methodName)
    {
        var outcome = Compiled();
        outcome.Succeeded.ShouldBeTrue(string.Join("\n", outcome.Messages));
        var method = outcome.Compilation.GetSymbolsWithName(methodName, SymbolFilter.Member).OfType<IMethodSymbol>().SingleOrDefault();
        method.ShouldNotBeNull();
        method.IsExtensionMethod.ShouldBeTrue();
        method.Parameters[0].Type.ToDisplayString().ShouldBe("Cronlyn.CronlynBuilder");

        // Run it: the job is registered under its name, and its payload round-trips through the generated JSON metadata.
        using var image = new MemoryStream();
        var emitted = outcome.Compilation.Emit(image);
        emitted.Success.ShouldBeTrue(string.Join("\n", emitted.Diagnostics));
        var loadContext = new AssemblyLoadContext("generated", isCollectible: true);
        try
        {
            var assembly = loadContext.LoadFromStream(new MemoryStream(image.ToArray()));
            var extensions = assembly.GetType($"{method.ContainingType.ContainingNamespace}.{method.ContainingType.Name}")!;
            var services = new ServiceCollection();
            CronlynBuilder? builder = null;
            services.AddCronlyn(cronlyn =>
            {
                builder = cronlyn;
                extensions.GetMethod(methodName)!.Invoke(null, [cronlyn, null]);
            });

            var job = builder!.Jobs.ShouldHaveSingleItem();
            job.JobType.ShouldBe(assembly.GetType(_className!));
            var payload = Activator.CreateInstance(assembly.GetType(_payloadName!)!, 42, "ada@example.com", WelcomeTags)!;
            var json = job.SerializePayload(payload);
            json.ShouldBe("""{"userId":42,"email":"ada@example.com","tags":["welcome"]}""");
            JsonSerializer.Serialize(JsonSerializer.Deserialize(json!, job.PayloadTypeInfo!), job.PayloadTypeInfo!).ShouldBe(json);
        }
        finally
        {
            loadContext.Unload();
        }
    }

    [Then(@"^the generated method ""([^""]+)"" is obsolete with the message ""([^""]+)""$")]
    public void ThenTheGeneratedMethodIsObsolete(string methodName, string message)
    {
        var outcome = Compiled();
        var method = outcome.Compilation.GetSymbolsWithName(methodName, SymbolFilter.Member).OfType<IMethodSymbol>().SingleOrDefault();
        method.ShouldNotBeNull();
        var obsolete = method.GetAttributes().SingleOrDefault(a => a.AttributeClass?.Name == "ObsoleteAttribute");
        obsolete.ShouldNotBeNull();
        obsolete.ConstructorArguments[0].Value.ShouldBe(message);
    }

    [Given(@"^two job classes both declare the name ""([^""]+)""$")]
    public void GivenTwoJobClassesBothDeclareTheName(string name) => context.Sources.Add($$"""
        [CronlynJob("{{name}}")]
        public sealed class SendWelcomeEmail : IJob
        {
            public Task ExecuteAsync(JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
        }

        [CronlynJob("{{name}}")]
        public sealed class SendWelcomeEmailV2 : IJob
        {
            public Task ExecuteAsync(JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
        }
        """);

    [Given(@"^a job class ""(\w+)"" in the namespace ""(\w+)"" named ""([^""]+)""$")]
    public void GivenAJobClassInTheNamespace(string className, string ns, string name) => context.Sources.Add($$"""
        namespace {{ns}}
        {
            [CronlynJob("{{name}}")]
            public sealed class {{className}} : IJob
            {
                public Task ExecuteAsync(JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
            }
        }
        """);

    [Then(@"^no generated code fails to compile$")]
    public void ThenNoGeneratedCodeFailsToCompile()
        => Compiled().Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldAllBe(d => d.Id.StartsWith("CRN", StringComparison.Ordinal));

    // ---- Analyzers and code fixes ----

    [Given(@"^the code registers a job with cron ""([^""]+)""$")]
    public void GivenTheCodeRegistersAJobWithCron(string cron) => context.Sources.Add(Usings + $$"""
        [CronlynJob("nightly-report")]
        public sealed class NightlyReport : IJob
        {
            public Task ExecuteAsync(JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
        }

        public static class Registration
        {
            public static void Register(IServiceCollection services)
                => services.AddCronlyn(cronlyn => cronlyn.AddNightlyReportJob(job => job.RunOn("{{cron}}")));
        }
        """);

    [Given(@"^the code registers a job with the schedule (new RecurringSchedule \{.*\})$")]
    public void GivenTheCodeRegistersAJobWithTheSchedule(string schedule) => context.Sources.Add(Usings + $$"""
        [CronlynJob("nightly-report")]
        public sealed class NightlyReport : IJob
        {
            public Task ExecuteAsync(JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
        }

        public static class Registration
        {
            public static void Register(IServiceCollection services)
                => services.AddCronlyn(cronlyn => cronlyn.AddNightlyReportJob(job => job.RunOn({{schedule}})));
        }
        """);

    [Then(@"^the build succeeds without ""([^""]+)""$")]
    public void ThenTheBuildSucceedsWithout(string id)
    {
        var outcome = Compiled();
        outcome.Diagnostics.Where(d => d.Id == id).ShouldBeEmpty();
        outcome.Succeeded.ShouldBeTrue(string.Join("\n", outcome.Messages));
    }

    [Given(@"^a job's ExecuteAsync calls an async method that accepts a CancellationToken without passing it$")]
    public void GivenAJobCallsAnAsyncMethodWithoutTheToken() => context.Sources.Add("""
        public interface IEmailSender
        {
            Task SendWelcomeAsync(int userId, CancellationToken cancellationToken = default);
        }

        [CronlynJob("send-welcome-email")]
        public sealed class SendWelcomeEmail(IEmailSender email) : IJob
        {
            public async Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
            {
                await email.SendWelcomeAsync(42);
            }
        }
        """);

    [Given(@"^a job payload contains a property of type Stream$")]
    public void GivenAJobPayloadContainsAStream() => context.Sources.Add("""
        public sealed record ImportPayload(string FileName, Stream Content);

        [CronlynJob("import-file")]
        public sealed class ImportFile : IJob<ImportPayload>
        {
            public Task ExecuteAsync(ImportPayload payload, JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
        }
        """);

    [Given(@"^""([^""]+)"" takes a (\w+)$")]
    public void GivenJobTakesAPayload(string name, string payload)
    {
        var className = string.Concat(name.Split('-').Select(part => char.ToUpperInvariant(part[0]) + part[1..]));
        _classOfJob[name] = className;
        context.Sources.Add($$"""
            public sealed record {{payload}}(int UserId);

            [CronlynJob("{{name}}")]
            public sealed class {{className}} : IJob<{{payload}}>
            {
                public Task ExecuteAsync({{payload}} payload, JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
            }
            """);
    }

    [Given(@"^the code enqueues ""([^""]+)"" with an? (\w+)$")]
    public void GivenTheCodeEnqueuesWith(string name, string payload) => context.Sources.Add($$"""
        public sealed record {{payload}}(int OrderId);

        public sealed class Signup(IJobScheduler jobs)
        {
            public Task<JobId> CompleteAsync() => jobs.EnqueueAsync<{{_classOfJob[name]}}>(new {{payload}}(7));
        }
        """);

    [Given(@"^the code adds ""([^""]+)"" to its DbContext with an? (\w+)$")]
    public void GivenTheCodeAddsToItsDbContextWith(string name, string payload) => context.Sources.Add($$"""
        public sealed record {{payload}}(int OrderId);

        public sealed class Checkout(IJobScheduler jobs)
        {
            public Task<JobId> SaveAsync() => jobs.AddToDbContextAsync<{{_classOfJob[name]}}>(new {{payload}}(7));
        }
        """);

    [Given(@"^the code adds the recurring job ""([^""]+)"" of ""([^""]+)"" with an? (\w+)$")]
    public void GivenTheCodeAddsTheRecurringJobWith(string recurringJobName, string name, string payload) => context.Sources.Add($$"""
        public sealed record {{payload}}(int OrderId);

        public sealed class Customers(IJobScheduler jobs)
        {
            public Task<RecurringJobChange> AddAsync()
                => jobs.AddOrUpdateRecurringAsync<{{_classOfJob[name]}}>("{{recurringJobName}}", new RecurringSchedule { Cron = "0 6 * * *" }, new {{payload}}(7));
        }
        """);

    [Given(@"^the code builds a batch request for ""([^""]+)"" with an? (\w+)$")]
    public void GivenTheCodeBuildsABatchRequestWith(string name, string payload) => context.Sources.Add($$"""
        public sealed record {{payload}}(int OrderId);

        public sealed class Import(IJobScheduler jobs)
        {
            public Task<IReadOnlyList<JobId>> RunAsync() => jobs.EnqueueManyAsync([JobRequest.Create<{{_classOfJob[name]}}>(new {{payload}}(7))]);
        }
        """);

    [Then(@"^the build fails with diagnostic ""([^""]+)""$")]
    public void ThenTheBuildFailsWithDiagnostic(string message)
    {
        var outcome = Compiled();
        outcome.Succeeded.ShouldBeFalse();
        outcome.Messages.ShouldContain(message);
        outcome.Diagnostics.ShouldContain(d => d.Severity == DiagnosticSeverity.Error && $"{d.Id}: {d.GetMessage(CultureInfo.InvariantCulture)}" == message);
    }

    [Then(@"^warning ""([^""]+)"" is reported$")]
    public void ThenWarningIsReported(string message)
    {
        var outcome = Compiled();
        outcome.Diagnostics.ShouldContain(d => d.Severity == DiagnosticSeverity.Warning && $"{d.Id}: {d.GetMessage(CultureInfo.InvariantCulture)}" == message);
    }

    [Then(@"^a code fix adds the token to the call$")]
    public async Task ThenACodeFixAddsTheTokenToTheCall()
    {
        var fixedSources = await CompilationHarness.ApplyCodeFixAsync(context.Sources, CronlynDiagnostics.PassCancellationToken.Id);
        fixedSources[0].ShouldContain("await email.SendWelcomeAsync(42, cancellationToken);", Case.Sensitive);

        var recompiled = await CompilationHarness.CompileAsync(fixedSources);
        recompiled.Succeeded.ShouldBeTrue(string.Join("\n", recompiled.Messages));
        recompiled.Diagnostics.ShouldNotContain(d => d.Id == CronlynDiagnostics.PassCancellationToken.Id);
    }

    private CompilationOutcome Compiled() => context.Compilation ?? throw new InvalidOperationException("The project was not compiled.");
}

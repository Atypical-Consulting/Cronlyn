using System.Text.Json;
using Cronlyn.Generated;
using Cronlyn.Tests.Payloads;

namespace Cronlyn.Tests;

/// <summary>
/// The generator's System.Text.Json metadata (NativeAOT payloads) must produce the JSON reflection-based System.Text.Json produces
/// with <see cref="JsonSerializerOptions.Web"/>, and read it back. Random shapes: Cronlyn.Properties/PayloadJsonProperties.cs.
/// </summary>
public class PayloadJsonTests
{
    private static readonly JsonSerializerOptions Reflection = JsonSerializerOptions.Web;

    /// <summary>Every supported shape, with values that need escaping, nulls and empty collections.</summary>
    private static Envelope Sample() => new(
        new Order(Guid.Parse("8c5b7f3e-1b2a-4c3d-9e8f-0a1b2c3d4e5f"), "Zoë \"quoted\" <tag> \\ \u2028", -12.3450m, Priority.Urgent,
            new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.FromHours(5.5)), null, ["a", ""], [new Address("Rue 1", "Liège", null)],
            new Dictionary<string, int> { ["x"] = 1, ["é"] = -2 }, [3L, long.MaxValue], [], TimeSpan.FromMinutes(-90), new Uri("https://example.com/hook?x=1"),
            [0, 255, 7], true, -1.5e-7, new DateOnly(2027, 2, 28), '"', long.MinValue, 3.25f, short.MinValue, 200),
        new Settings
        {
            Name = "n", Secret = "s", Note = null, Retries = 0, Always = null, Labels = new Dictionary<string, string> { ["k"] = "v" },
            Weights = new Dictionary<string, double> { ["w"] = 0.5 }, Levels = [Priority.Low, Priority.High], Bag = [1, 2], Sequence = ["s"], Keys = [Guid.Empty],
        },
        new Point { X = -1, Y = int.MaxValue, Label = null },
        new Point { X = 1, Y = 2, Label = "p" },
        null,
        new Ticket("T-1", 7, Priority.Low, "label", false, -0.25, 'z', "note"),
        new Dog { Name = "Rex", Legs = 3, GoodBoy = true },
        [Priority.High, Priority.Low],
        [new Money(1.10m, "EUR"), new Money(0m, "")],
        new Dictionary<string, List<Address>> { ["home"] = [new Address("a", "b", "c")], ["none"] = [] });

    [Fact]
    public void The_build_time_metadata_writes_the_same_JSON_as_reflection_and_reads_it_back()
    {
        var expected = JsonSerializer.Serialize(Sample(), Reflection);
        var metadata = CronlynJsonMetadata.Get<Envelope>();
        JsonSerializer.Serialize(Sample(), metadata).ShouldBe(expected);
        JsonSerializer.Serialize(JsonSerializer.Deserialize(expected, metadata)!, metadata).ShouldBe(expected);
    }

    [Fact]
    public void The_generator_run_in_process_writes_and_reads_the_same_JSON_as_reflection()
    {
        var expected = JsonSerializer.Serialize(Sample(), Reflection);
        var type = InProcessGenerator.PayloadType(typeof(Envelope));
        var copy = JsonSerializer.Deserialize(expected, type, Reflection)!;
        JsonSerializer.Serialize(copy, type, InProcessGenerator.GeneratedOptions).ShouldBe(expected);
        JsonSerializer.Serialize(JsonSerializer.Deserialize(expected, type, InProcessGenerator.GeneratedOptions), type, Reflection).ShouldBe(expected);

        var ticketType = InProcessGenerator.PayloadType(typeof(Ticket));
        var ticket = JsonSerializer.Deserialize("{\"code\":\"T-1\"}", ticketType, InProcessGenerator.GeneratedOptions)!;
        JsonSerializer.Serialize(ticket, ticketType, Reflection).ShouldBe(JsonSerializer.Serialize(new Ticket("T-1"), Reflection));
    }

    [Fact]
    public void Attributes_rename_skip_and_conditionally_skip_properties()
    {
        var options = CronlynJsonMetadata.Get<Envelope>().Options;
        var json = JsonSerializer.Serialize(new Settings { Name = "n", Secret = "s", Note = null, Retries = 0, Always = null }, options);
        json.ShouldContain("\"display_name\":\"n\"");
        json.ShouldNotContain("Secret", Case.Insensitive);
        json.ShouldNotContain("note");
        json.ShouldNotContain("retries");
        json.ShouldContain("\"always\":null");
        json.ShouldContain("\"nameLength\":1");
        json.ShouldNotContain("shared");
        json.ShouldNotContain("hidden");

        var read = JsonSerializer.Deserialize<Settings>("{\"display_name\":\"x\",\"secret\":\"leak\",\"retries\":2,\"levels\":[2]}", options)!;
        (read.Name, read.Secret, read.Retries).ShouldBe(("x", "", 2));
        read.Levels.ShouldBe([Priority.Urgent]);
    }

    [Fact]
    public void A_JsonConstructor_uses_the_parameter_defaults_for_missing_properties()
    {
        var ticket = JsonSerializer.Deserialize("{\"code\":\"T-1\"}", CronlynJsonMetadata.Get<Ticket>())!;
        (ticket.Code, ticket.Level, ticket.Priority, ticket.Label, ticket.Open, ticket.Score, ticket.Mark, ticket.Note)
            .ShouldBe(("T-1", 3, Priority.High, "a \"quoted\" label", true, 1.5, 'x', (string?)null));
    }

    [Fact]
    public void Results_get_metadata_too()
    {
        var receipt = new Receipt("R-1", new Money(12.5m, "EUR"));
        JsonSerializer.Serialize(receipt, CronlynJsonMetadata.Get<Receipt>()).ShouldBe(JsonSerializer.Serialize(receipt, Reflection));
    }

    [Fact]
    public void A_payload_that_is_not_serializable_is_reported_and_gets_no_registration()
    {
        var (diagnostics, generated) = InProcessGenerator.Run("""
            using System.IO;
            using System.Threading;
            using System.Threading.Tasks;
            namespace Bad;
            public sealed record StreamPayload(Stream Body);
            [Cronlyn.CronlynJob("bad")]
            public sealed class BadJob : Cronlyn.IJob<StreamPayload>
            {
                public Task ExecuteAsync(StreamPayload payload, Cronlyn.JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
            }
            """);
        diagnostics.ShouldContain(d => d.Id == "CRN030");
        generated.ShouldNotContain("AddBadJob");
    }

    [Fact]
    public void A_class_ending_in_Job_registers_once_with_an_obsolete_doubled_forwarder()
    {
        var (_, generated) = InProcessGenerator.Run("""
            using System.Threading;
            using System.Threading.Tasks;
            namespace Good;
            public sealed record Payload(int Id);
            [Cronlyn.CronlynJob("pipeline")]
            public sealed class PipelineJob : Cronlyn.IJob<Payload>
            {
                public Task ExecuteAsync(Payload payload, Cronlyn.JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
            }
            """);
        generated.ShouldContain("AddPipelineJob(this");
        generated.ShouldContain("""[global::System.Obsolete("Use AddPipelineJob; AddPipelineJobJob will be removed in a later version.")]""");
        generated.ShouldContain("AddPipelineJobJob(this");
    }

    [Fact]
    public void A_forwarder_is_dropped_when_another_job_owns_the_doubled_name()
    {
        var (diagnostics, generated) = InProcessGenerator.Run("""
            using System.Threading;
            using System.Threading.Tasks;
            namespace Good;
            [Cronlyn.CronlynJob("foo")]
            public sealed class FooJob : Cronlyn.IJob
            {
                public Task ExecuteAsync(Cronlyn.JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
            }
            [Cronlyn.CronlynJob("foo-job")]
            public sealed class FooJobJob : Cronlyn.IJob
            {
                public Task ExecuteAsync(Cronlyn.JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
            }
            """);
        diagnostics.ShouldNotContain(d => d.Id == "CRN002");
        generated.Split("AddFooJobJob(this").Length.ShouldBe(2);
        generated.ShouldNotContain("Use AddFooJob;");
    }
}

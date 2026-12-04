// The payload shapes the source generator supports (docs/jobs.md). Compiled into this project, where the generator runs at build time,
// and compiled again in-process by PayloadJsonTests (embedded resource), so mutation testing reaches the generator code.
using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Cronlyn.Tests.Payloads;

public enum Priority
{
    Low,
    High,
    Urgent,
}

public sealed record Address(string Street, string City, string? Zip);

public sealed record Order(
    Guid Id,
    string Customer,
    decimal Amount,
    Priority Priority,
    DateTimeOffset PlacedAt,
    int? Quantity,
    IReadOnlyList<string> Tags,
    List<Address> Addresses,
    Dictionary<string, int> Counts,
    HashSet<long> Ids,
    int[] Scores,
    TimeSpan Window,
    Uri? Callback,
    byte[] Blob,
    bool Express,
    double Ratio,
    DateOnly Day,
    char Grade,
    long Big,
    float Weight,
    short Small,
    byte Tiny);

public sealed class Settings
{
    [JsonPropertyName("display_name")]
    public string Name { get; set; } = "";

    [JsonIgnore]
    public string Secret { get; set; } = "";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Note { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int Retries { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? Always { get; set; }

    public int NameLength => Name.Length;

    public IDictionary<string, string> Labels { get; set; } = new Dictionary<string, string>();

    public IReadOnlyDictionary<string, double> Weights { get; set; } = new Dictionary<string, double>();

    public IList<Priority> Levels { get; init; } = [];

    public ICollection<int> Bag { get; set; } = [];

    public IEnumerable<string> Sequence { get; set; } = [];

    public IReadOnlyCollection<Guid> Keys { get; set; } = [];

    public static int Shared { get; set; }

    internal int Hidden { get; set; }

    public int this[int index] => index;
}

public struct Point
{
    public int X { get; set; }

    public int Y { get; init; }

    public string? Label { get; set; }
}

public readonly record struct Money(decimal Amount, string Currency);

public sealed class Ticket
{
    public Ticket()
        : this("none")
    {
    }

    [JsonConstructor]
    public Ticket(string code, int level = 3, Priority priority = Priority.High, string label = "a \"quoted\" label", bool open = true, double score = 1.5, char mark = 'x', string? note = null)
    {
        Code = code;
        Level = level;
        Priority = priority;
        Label = label;
        Open = open;
        Score = score;
        Mark = mark;
        Note = note;
    }

    public string Code { get; }

    public int Level { get; }

    public Priority Priority { get; }

    public string Label { get; }

    public bool Open { get; }

    public double Score { get; }

    public char Mark { get; }

    public string? Note { get; }
}

public class Animal
{
    public string Name { get; set; } = "";

    public virtual int Legs { get; set; }
}

public sealed class Dog : Animal
{
    public bool GoodBoy { get; set; }

    public override int Legs { get; set; } = 4;
}

public sealed record Envelope(
    Order Order,
    Settings Settings,
    Point Point,
    Point? MaybePoint,
    Money? Money,
    Ticket Ticket,
    Dog Dog,
    Priority[] History,
    List<Money> Payments,
    Dictionary<string, List<Address>> Book);

public sealed record Receipt(string Number, Money Total);

[CronlynJob("process-envelope")]
public sealed class ProcessEnvelope : IJob<Envelope, Receipt>
{
    public Task<Receipt> ExecuteAsync(Envelope payload, JobContext context, CancellationToken cancellationToken)
        => Task.FromResult(new Receipt(payload.Order.Id.ToString(), new Money(payload.Order.Amount, "EUR")));
}

[CronlynJob("ping")]
public sealed class Ping : IJob<Ticket>
{
    public Task ExecuteAsync(Ticket payload, JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}

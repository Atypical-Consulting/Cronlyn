using System.Text.Json;
using Cronlyn.Generated;
using Cronlyn.Tests;
using Cronlyn.Tests.Payloads;

namespace Cronlyn.Properties;

/// <summary>
/// The generator's System.Text.Json metadata (NativeAOT payloads) must produce the JSON reflection-based System.Text.Json produces
/// with <see cref="JsonSerializerOptions.Web"/>, and read it back, for every supported shape.
/// </summary>
public class PayloadJsonProperties
{
    private static readonly JsonSerializerOptions Reflection = JsonSerializerOptions.Web;

    private static readonly Gen<string> Text = Gen.String[Gen.Char, 0, 12];
    private static readonly Gen<DateTimeOffset> Instants = Gen.Select(Gen.Long[0, DateTime.MaxValue.Ticks / 2], Gen.Int[-14 * 60, 14 * 60],
        (ticks, minutes) => new DateTimeOffset(ticks, TimeSpan.FromMinutes(minutes)));

    private static readonly Gen<Address> Addresses = Gen.Select(Text, Text, Text.Null(), (s, c, z) => new Address(s, c, z));
    private static readonly Gen<Money> Monies = Gen.Select(Gen.Decimal, Text, (a, c) => new Money(a, c));

    private static readonly Gen<Order> Orders = Gen.Select(
        Gen.Select(Gen.Guid, Text, Gen.Decimal, Gen.Enum<Priority>(), Instants, Gen.Int.Nullable(), Text.List[0, 3]),
        Gen.Select(Addresses.List[0, 2], Gen.Dictionary(Text, Gen.Int)[0, 3], Gen.Long.HashSet[0, 3], Gen.Int.Array[0, 3], Gen.Long[TimeSpan.MinValue.Ticks / 2, TimeSpan.MaxValue.Ticks / 2], Gen.OneOf<Uri?>(null, new Uri("https://example.com/hook?x=1"))),
        Gen.Select(Gen.Byte.Array[0, 8], Gen.Bool, Gen.Double[-1e9, 1e9], Gen.Int[1, 3_000_000], Gen.Char['a', 'z'], Gen.Long, Gen.Single[-1e6f, 1e6f]),
        Gen.Select(Gen.Short, Gen.Byte),
        (a, b, c, d) => new Order(a.Item1, a.Item2, a.Item3, a.Item4, a.Item5, a.Item6, a.Item7, b.Item1, b.Item2, b.Item3, b.Item4, TimeSpan.FromTicks(b.Item5), b.Item6,
            c.Item1, c.Item2, c.Item3, DateOnly.FromDayNumber(c.Item4), c.Item5, c.Item6, c.Item7, d.Item1, d.Item2));

    private static readonly Gen<Settings> SettingsGen = Gen.Select(
        Gen.Select(Text, Text, Text.Null(), Gen.Int[0, 3], Text.Null()),
        Gen.Select(Gen.Dictionary(Text, Text)[0, 3], Gen.Dictionary(Text, Gen.Double[-10, 10])[0, 2], Gen.Enum<Priority>().List[0, 3], Gen.Int.List[0, 3], Text.List[0, 2], Gen.Guid.List[0, 2]),
        (a, b) => new Settings
        {
            Name = a.Item1, Secret = a.Item2, Note = a.Item3, Retries = a.Item4, Always = a.Item5,
            Labels = b.Item1, Weights = b.Item2, Levels = b.Item3, Bag = b.Item4, Sequence = b.Item5, Keys = b.Item6,
        });

    private static readonly Gen<Point> Points = Gen.Select(Gen.Int, Gen.Int, Text.Null(), (x, y, l) => new Point { X = x, Y = y, Label = l });

    private static readonly Gen<Ticket> Tickets = Gen.Select(
        Gen.Select(Text, Gen.Int, Gen.Enum<Priority>(), Text),
        Gen.Select(Gen.Bool, Gen.Double[-100, 100], Gen.Char['A', 'Z'], Text.Null()),
        (a, b) => new Ticket(a.Item1, a.Item2, a.Item3, a.Item4, b.Item1, b.Item2, b.Item3, b.Item4));

    private static readonly Gen<Dog> Dogs = Gen.Select(Text, Gen.Int[0, 8], Gen.Bool, (n, l, g) => new Dog { Name = n, Legs = l, GoodBoy = g });

    private static readonly Gen<Envelope> Envelopes = Gen.Select(
        Gen.Select(Orders, SettingsGen, Points, Points.Nullable(), Monies.Nullable()),
        Gen.Select(Tickets, Dogs, Gen.Enum<Priority>().Array[0, 3], Monies.List[0, 2], Gen.Dictionary(Text, Addresses.List[0, 2])[0, 2]),
        (a, b) => new Envelope(a.Item1, a.Item2, a.Item3, a.Item4, a.Item5, b.Item1, b.Item2, b.Item3, b.Item4, b.Item5));

    [Fact]
    public void Generated_metadata_writes_the_same_JSON_as_reflection_and_reads_it_back() =>
        Envelopes.Sample(envelope =>
        {
            var expected = JsonSerializer.Serialize(envelope, Reflection);
            var metadata = CronlynJsonMetadata.Get<Envelope>();
            var json = JsonSerializer.Serialize(envelope, metadata);
            json.ShouldBe(expected);

            var back = JsonSerializer.Deserialize(json, metadata)!;
            (JsonSerializer.Serialize(back, metadata)).ShouldBe(json);
            (JsonSerializer.Serialize(JsonSerializer.Deserialize<Envelope>(json, Reflection), Reflection)).ShouldBe(expected);
        }, iter: 200);

    /// <summary>The same check with the generator loaded from this process, so a mutated generator is caught.</summary>
    [Fact]
    public void The_generator_run_in_process_produces_metadata_equivalent_to_reflection() =>
        Envelopes.Sample(envelope =>
        {
            var envelopeType = InProcessGenerator.PayloadType(typeof(Envelope));
            var generated = InProcessGenerator.GeneratedOptions;

            var expected = JsonSerializer.Serialize(envelope, Reflection);
            var copy = JsonSerializer.Deserialize(expected, envelopeType, Reflection)!;
            (JsonSerializer.Serialize(copy, envelopeType, generated)).ShouldBe(expected);
            (JsonSerializer.Serialize(JsonSerializer.Deserialize(expected, envelopeType, generated), envelopeType, Reflection)).ShouldBe(expected);

            var ticketType = InProcessGenerator.PayloadType(typeof(Ticket));
            var ticket = JsonSerializer.Deserialize("{\"code\":\"T-1\"}", ticketType, generated)!;
            (JsonSerializer.Serialize(ticket, ticketType, Reflection)).ShouldBe(JsonSerializer.Serialize(new Ticket("T-1"), Reflection));
        }, iter: 50);

    [Fact]
    public void A_JsonConstructor_reads_back_what_reflection_writes() =>
        Tickets.Sample(t => JsonSerializer.Serialize(JsonSerializer.Deserialize(JsonSerializer.Serialize(t, Reflection), CronlynJsonMetadata.Get<Ticket>()), Reflection)
            .ShouldBe(JsonSerializer.Serialize(t, Reflection)));
}

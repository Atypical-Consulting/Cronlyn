using System.Globalization;
using System.Text.Json;

namespace Cronlyn.Properties;

/// <summary>docs/jobs.md "Payload versioning": a stored payload runs iff some chain of registered migrations leads to the current version.</summary>
public class PayloadMigrationProperties
{
    private static readonly Gen<(int Stored, int Current, (int From, int To)[] Migrations)> Cases = Gen.Select(
        Gen.Int[1, 5], Gen.Int[1, 5], Gen.Select(Gen.Int[1, 5], Gen.Int[1, 3]).Select(t => (t.Item1, t.Item1 + t.Item2)).Array[0, 6]);

    [Fact]
    public async Task A_payload_runs_iff_a_chain_of_migrations_leads_to_the_current_version() =>
        await Cases.SampleAsync(async c =>
        {
            var job = await Versioned.RunAsync(c.Stored, c.Current, c.Migrations);
            if (!Reachable(c.Stored, c.Current, c.Migrations))
            {
                (job.State, job.ErrorCode, job.Attempt).ShouldBe((JobState.DeadLettered, CronlynErrorCodes.PayloadNoMigration, 1));
                return;
            }

            job.State.ShouldBe(JobState.Succeeded);
            var version = c.Stored;
            foreach (var step in JsonSerializer.Deserialize<Trail>(job.Result!, JsonSerializerOptions.Web)!.Path)
            {
                var (from, to) = (int.Parse(step.Split('-')[0], CultureInfo.InvariantCulture), int.Parse(step.Split('-')[1], CultureInfo.InvariantCulture));
                c.Migrations.ShouldContain((from, to));
                from.ShouldBe(version);
                version = to;
            }

            version.ShouldBe(c.Current);
        }, iter: 150);

    private static bool Reachable(int from, int to, (int From, int To)[] migrations) =>
        from == to || migrations.Any(m => m.From == from && m.To <= to && Reachable(m.To, to, migrations));
}

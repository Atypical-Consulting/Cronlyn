using System.Text.Json;
using Cronlyn.AI;
using Cronlyn.Storage;
using Cronlyn.Tests.Payloads;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Properties;

/// <summary>docs/llm-jobs.md: token budgets and daily cost limits.</summary>
public class LlmCostProperties
{
    private static readonly string ValidReceipt = JsonSerializer.Serialize(new Receipt("R-1", new Money(1, "EUR")), JsonSerializerOptions.Web);

    private static Task<TestHost> StartAsync(FakeChatClient chat, Action<CronlynAIBuilder> ai, Action<JobBuilder<Ticket>>? job = null)
        => TestHost.StartAsync(
            cronlyn => cronlyn.AddSummarizeJob(j => job?.Invoke(j)).AddAI(ai),
            services => services.AddChatClient(chat));

    private static async Task<long> SpentAsync(TestHost host, string queue)
    {
        var day = LlmRuntime.UtcDay(host.Clock.GetUtcNow());
        return await host.Storage.IncrementCounterAsync(LlmRuntime.CostKey(queue, day), 0, day.AddDays(2));
    }

    [Fact]
    public void Micros_round_to_the_nearest_millionth() =>
        Gen.Select(Gen.Long[-1_000_000_000_000, 1_000_000_000_000], Gen.Int[0, 999]).Sample((micros, thousandths) =>
        {
            (LlmRuntime.ToMicros(micros / 1_000_000m)).ShouldBe(micros);
            var amount = micros / 1_000_000m + thousandths / 1_000_000_000m;
            (LlmRuntime.ToMicros(amount) - amount * 1_000_000m).ShouldBeInRange(-0.5m, 0.5m);
        });

    [Fact]
    public void The_cost_day_is_the_UTC_day() =>
        Gen.Select(Gen.Long[0, 3_000_000_000_000_000], Gen.Int[-14 * 60, 14 * 60]).Sample((ticks, offset) =>
        {
            var now = new DateTimeOffset(DateTime.UnixEpoch.Ticks + ticks, TimeSpan.Zero).ToOffset(TimeSpan.FromMinutes(offset));
            var day = LlmRuntime.UtcDay(now);
            day.Offset.ShouldBe(TimeSpan.Zero);
            day.TimeOfDay.ShouldBe(TimeSpan.Zero);
            (now - day).ShouldBeInRange(TimeSpan.Zero, TimeSpan.FromDays(1) - TimeSpan.FromTicks(1));
            (LlmRuntime.CostKey("emails", day)).ShouldBe($"cronlyn.ai:cost:emails:{now.UtcDateTime:yyyyMMdd}");
        });

    [Fact]
    public async Task Each_call_adds_its_estimated_cost_to_the_queue_counter_of_the_UTC_day()
    {
        var gen = Gen.Select(Gen.Long[0, 200_000], Gen.Long[0, 200_000], Gen.Int[0, 30_000], Gen.Int[0, 90_000]);
        foreach (var (input, output, inputPrice, outputPrice) in gen.Array[12].Single())
        {
            var price = new ModelPrice(inputPrice / 1000m, outputPrice / 1000m, "USD");
            var chat = new FakeChatClient(_ => FakeChatClient.Answer(ValidReceipt, input, output));
            await using var host = await StartAsync(chat, ai => ai.AddModel("default", configure: m => m.Price = price).CostLimit("default", 1000m, "USD"));

            await host.Jobs.EnqueueAsync<Summarize>(new Ticket("T"));
            await host.RunUntilDoneAsync();

            var expected = LlmRuntime.ToMicros((input * price.InputPerMillionTokens + output * price.OutputPerMillionTokens) / 1_000_000m);
            (await SpentAsync(host, "default")).ShouldBe(expected);
        }
    }

    [Fact]
    public async Task A_queue_over_its_daily_limit_holds_its_jobs_until_the_next_UTC_day()
    {
        foreach (var (limitCents, spentMicros) in Gen.Select(Gen.Int[1, 500], Gen.Long[0, 10_000_000]).Array[10].Single())
        {
            var limit = limitCents / 100m;
            var chat = new FakeChatClient(_ => FakeChatClient.Answer(ValidReceipt, 0, 0));
            await using var host = await StartAsync(chat, ai => ai.AddModel("default").CostLimit("default", limit, "USD"));
            var day = LlmRuntime.UtcDay(host.Clock.GetUtcNow());
            await host.Storage.IncrementCounterAsync(LlmRuntime.CostKey("default", day), spentMicros, day.AddDays(2));

            var id = await host.Jobs.EnqueueAsync<Summarize>(new Ticket("T"));
            await host.RunUntilDoneAsync(maxClockMoves: 0);

            var job = (await host.Storage.GetJobAsync(id))!;
            if (spentMicros >= LlmRuntime.ToMicros(limit))
            {
                chat.Calls.ShouldBeEmpty();
                ((job.State, job.DueAt)).ShouldBe((JobState.Scheduled, day.AddDays(1)));
                await host.RunUntilDoneAsync();
                ((await host.Storage.GetJobAsync(id))!.State).ShouldBe(JobState.Succeeded);
            }
            else
            {
                chat.Calls.ShouldHaveSingleItem();
                job.State.ShouldBe(JobState.Succeeded);
            }
        }
    }

    [Fact]
    public async Task The_token_budget_caps_each_call_and_stops_the_execution_once_used()
    {
        foreach (var (budget, perCall) in Gen.Select(Gen.Int[1, 5000], Gen.Int[1, 2000]).Array[12].Single())
        {
            // Every answer is invalid, so the job keeps calling (up to 10 structured-output retries) until the budget stops it.
            var chat = new FakeChatClient(_ => FakeChatClient.Answer("not json", perCall / 2, perCall - perCall / 2));
            await using var host = await StartAsync(chat, ai => ai.AddModel("default"), job =>
            {
                job.TokenBudget = budget;
                job.StructuredOutputRetries = 10;
            });

            var id = await host.Jobs.EnqueueAsync<Summarize>(new Ticket("T"));
            await host.RunUntilDoneAsync();

            var callsToSpendIt = (budget + perCall - 1) / perCall;
            var expectedCalls = Math.Min(callsToSpendIt, 11);
            chat.Calls.Count.ShouldBe(expectedCalls);
            (chat.Calls.Select(c => c!.MaxOutputTokens)).ShouldBe(Enumerable.Range(0, expectedCalls).Select(i => (int?)(budget - i * perCall)));

            var job = (await host.Storage.GetJobAsync(id))!;
            var attempt = (await host.Storage.GetAttemptsAsync(id)).ShouldHaveSingleItem();
            job.State.ShouldBe(JobState.DeadLettered);
            attempt.ErrorCode.ShouldBe(callsToSpendIt <= 10 ? CronlynErrorCodes.LlmBudgetExceeded : CronlynErrorCodes.LlmInvalidOutput);
        }
    }
}

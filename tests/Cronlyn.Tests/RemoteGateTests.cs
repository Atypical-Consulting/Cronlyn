using System.Security.Claims;
using System.Text.Json;
using Cronlyn.Remote;
using Cronlyn.Storage;
using Cronlyn.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Tests;

/// <summary>
/// The gate every MCP and HTTP API call goes through (docs/security.md): who calls, what the call does, the permission it needs and the
/// changes per minute it may make.
/// </summary>
public class RemoteGateTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 10, 0, 20, TimeSpan.Zero);

    [Theory]
    [InlineData("alice", "key-1", "alice")]
    [InlineData(null, "api-key:ci", "api-key:ci")]
    [InlineData(null, null, "anonymous")]
    public void The_caller_is_the_user_name_else_its_identifier(string? name, string? identifier, string caller)
    {
        var claims = new List<Claim>();
        if (name is not null)
        {
            claims.Add(new Claim(ClaimTypes.Name, name));
        }

        if (identifier is not null)
        {
            claims.Add(new Claim(ClaimTypes.NameIdentifier, identifier));
        }

        RemoteGate.CallerOf(new ClaimsPrincipal(new ClaimsIdentity(claims, "test"))).ShouldBe(caller);
    }

    [Theory]
    [InlineData("schedule_jobs", null, CronlynAction.Schedule)]
    [InlineData("schedule_recurring_job", null, CronlynAction.Schedule)]
    [InlineData("pause_queue", null, CronlynAction.Pause)]
    [InlineData("pause_job", """{"resume":true}""", CronlynAction.Resume)]
    [InlineData("pause_job", """{"resume":false}""", CronlynAction.Pause)]
    [InlineData("list_jobs", null, CronlynAction.Read)]
    public void Each_operation_has_its_action(string operation, string? arguments, CronlynAction action)
        => RemoteGate.ActionOf(operation, Args(arguments)).ShouldBe(action);

    [Theory]
    [InlineData("schedule_job", """{"jobName":"report","recurringJobName":"nightly","schedule":{}}""", CronlynAction.ChangeSchedule)]
    [InlineData("schedule_job", """{"jobName":"nightly","schedule":{}}""", CronlynAction.ChangeSchedule)]
    [InlineData("schedule_job", """{"jobName":"report","recurringJobName":"other","schedule":{}}""", CronlynAction.Schedule)]
    [InlineData("schedule_job", """{"jobName":"nightly"}""", CronlynAction.Schedule)]
    [InlineData("schedule_recurring_job", """{"name":"nightly","jobName":"report","schedule":{}}""", CronlynAction.ChangeSchedule)]
    [InlineData("schedule_jobs", """{"jobName":"nightly","schedule":{}}""", CronlynAction.Schedule)]
    public async Task A_schedule_call_changes_the_schedule_of_a_recurring_job_that_exists(string operation, string arguments, CronlynAction action)
    {
        var services = Services(out var storage, out _);
        var nightly = new RecurringJob { Name = "nightly", JobName = "report", Schedule = new RecurringSchedule { Cron = "0 2 * * *" }, CreatedAt = Now, UpdatedAt = Now };
        await storage.SaveRecurringJobAsync(new RecurringJobWrite { Job = nightly, ExpectedRevision = 0 });

        (await RemoteGate.ActionOfAsync(services, operation, Args(arguments), default)).ShouldBe(action);
    }

    [Fact]
    public void Reading_the_audit_log_needs_audit_read()
        => (RemoteGate.PermissionOf("list_audit", CronlynAction.Read), RemoteGate.PermissionOf("list_jobs", CronlynAction.Read))
            .ShouldBe((CronlynPermissions.AuditRead, CronlynAuthorization.RequiredPermission(CronlynAction.Read)));

    [Theory]
    [InlineData("""{"jobId":"1","name":"nightly","jobName":"report","queue":"q"}""", "1")]
    [InlineData("""{"name":"nightly","jobName":"report"}""", "nightly")]
    [InlineData("""{"queue":"q"}""", "q")]
    [InlineData("{}", null)]
    public void The_target_of_a_call_is_its_most_specific_argument(string arguments, string? target)
        => RemoteGate.Target(Args(arguments)).ShouldBe(target);

    [Theory]
    [InlineData("cancel_job", """{"limit":20}""", 1)]
    [InlineData("cancel_jobs", """{"limit":20}""", 20)]
    [InlineData("delete_jobs", """{"limit":500}""", 50)]
    [InlineData("retry_jobs", """{"limit":0}""", 1)]
    [InlineData("retry_jobs", "{}", 50)]
    public void A_bulk_call_reserves_its_limit_in_changes(string operation, string arguments, int changes)
        => RemoteGate.ChangesOf(operation, Args(arguments)).ShouldBe(changes);

    [Fact]
    public async Task A_change_over_the_minute_limit_is_refused_and_not_counted()
    {
        var services = Services(out _, out _);
        await RemoteGate.TakeChangesAsync(services, "alice", 3, 2, default);
        await RemoteGate.TakeChangesAsync(services, "alice", 3, 1, default);

        var refusal = await Should.ThrowAsync<CronlynException>(() => RemoteGate.TakeChangesAsync(services, "alice", 3, 1, default));
        await RemoteGate.TakeChangesAsync(services, "bob", 3, 3, default);

        (refusal.Code, refusal.Message).ShouldBe((CronlynErrorCodes.RateLimited, "'alice' made 3 changes this minute, the limit (MaxChangesPerMinute); call again from 2026-12-04T10:01:00.0000000+00:00."));
        refusal.Fix.ShouldBe("Wait for the next minute, or raise MaxChangesPerMinute in cronlyn.AddSecurity(...).");
    }

    [Fact]
    public async Task A_bulk_call_over_what_is_left_is_refused_with_its_own_hint_and_its_changes_given_back()
    {
        var services = Services(out _, out _);
        await RemoteGate.TakeChangesAsync(services, "alice", 10, 8, default);

        var refusal = await Should.ThrowAsync<CronlynException>(() => RemoteGate.TakeChangesAsync(services, "alice", 10, 5, default));

        refusal.Message.ShouldBe("This call may make 5 changes, more than 'alice' has left this minute under the limit of 10 (MaxChangesPerMinute).");
        refusal.Fix.ShouldStartWith("Pass a lower limit");
        await RemoteGate.TakeChangesAsync(services, "alice", 10, 2, default);
    }

    [Fact]
    public async Task Changes_a_bulk_call_did_not_make_are_given_back()
    {
        var services = Services(out _, out _);
        await RemoteGate.TakeChangesAsync(services, "alice", 10, 10, default);

        await RemoteGate.GiveBackChangesAsync(services, "alice", 4);
        await RemoteGate.GiveBackChangesAsync(services, "alice", 0);

        await RemoteGate.TakeChangesAsync(services, "alice", 10, 4, default);
        await Should.ThrowAsync<CronlynException>(() => RemoteGate.TakeChangesAsync(services, "alice", 10, 1, default));
    }

    [Fact]
    public void A_refused_caller_waits_until_the_next_minute() => RemoteGate.UntilNextMinute(Services(out _, out _)).ShouldBe(TimeSpan.FromSeconds(40));

    private static ServiceProvider Services(out IJobStorage storage, out TestClock clock)
    {
        storage = new InMemoryJobStorage();
        clock = new TestClock(Now);
        return new ServiceCollection().AddSingleton(storage).AddSingleton<TimeProvider>(clock).BuildServiceProvider();
    }

    private static Dictionary<string, JsonElement> Args(string? json)
        => json is null ? [] : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;
}

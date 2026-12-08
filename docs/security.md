# Security

The dashboard, the MCP server, the HTTP API and `ApprovalService` share one permission model. You map your users' roles, OAuth scopes or claims to Cronlyn permissions, from any ASP.NET Core authentication scheme (cookies, JWT bearer, OpenID Connect...). Apps without authentication of their own get two turnkey schemes: API keys for agents and automation, and an OpenID Connect sign-in for the dashboard. A rule of your own can refuse any action on any job, and the server enforces it everywhere.

```csharp
builder.Services.AddCronlyn(cronlyn => cronlyn.AddSecurity(s =>
{
    s.MapRole("ops-admin", CronlynPermissions.All);                              // any ASP.NET Core scheme
    s.MapScope("cronlyn.read", CronlynPermissions.JobsRead);                     // OAuth scope of a JWT
    s.MapClaim("groups", "sre", CronlynPermissions.JobsRead | CronlynPermissions.JobsWrite);
    s.AddApiKeys(builder.Configuration.GetSection("Cronlyn:ApiKeys"));          // agents and automation (Cronlyn.Api)
    s.AddOidc("Entra", o =>                                                      // dashboard sign-in (Cronlyn.Dashboard)
    {
        o.Authority = "https://login.microsoftonline.com/<tenant-id>/v2.0";
        o.ClientId = "<client-id>";
        o.ClientSecret = builder.Configuration["Entra:ClientSecret"];
    });
    s.Authorize((user, action, job) => job.Queue is not (null or "billing") || user.IsInRole("finance"));
}));
```

## Permissions

`CronlynPermissions` is a flags enum. In configuration (API keys) and in error messages, each permission has a name.

| Permission | Name | Grants |
| --- | --- | --- |
| `JobsRead` | `jobs:read` | Open the dashboard; see jobs, executions, logs, failure explanations, diagnoses, queues, nodes and health; the MCP read tools and the API's `GET` routes (the audit log excepted) |
| `JobsWrite` | `jobs:write` | Schedule, update, retry (one or in bulk), cancel (one or in bulk), trigger, pause and resume jobs, change and remove recurring jobs |
| `JobsDelete` | `jobs:delete` | Delete jobs (one or in bulk) |
| `ApprovalsDecide` | `approvals:decide` | Approve or reject approval requests, in the dashboard or with `ApprovalService` |
| `AuditRead` | `audit:read` | Read the dashboard's [audit page](dashboard.md#audit-log) and `GET /v1/audit` |
| `All` | | Every permission above |

Each action needs one permission:

| `CronlynAction` | Permission | Dashboard | MCP tool | HTTP API |
| --- | --- | --- | --- | --- |
| `Read` | `jobs:read` | lists and pages | `list_jobs`, `get_job`, `get_execution_logs`, `explain_failure`, `diagnose_job`, `list_job_types`, `list_queues`, `list_nodes`, `get_health`, `list_approvals`, `list_recurring_jobs` | every `GET` but the audit log, `POST /v1/recurring-jobs/{name}/preview` |
| `Schedule` | `jobs:write` | | `schedule_job` | `POST /v1/jobs`, `PUT /v1/recurring-jobs/{name}` |
| `Update` | `jobs:write` | | `update_job` | `PATCH /v1/jobs/{id}` |
| `Retry` | `jobs:write` | Retry, Run again, Retry all, bulk Retry | `retry_job`, `retry_jobs` | `.../retry` |
| `Cancel` | `jobs:write` | Cancel, bulk Cancel | `cancel_job`, `cancel_jobs` | `.../cancel` |
| `Trigger` | `jobs:write` | Trigger, Backfill | `trigger_job`, `backfill_job` | `.../trigger`, `.../backfill` |
| `Pause`, `Resume` | `jobs:write` | Pause, Resume (a recurring job or a queue) | `pause_job`, `pause_queue` (`resume: true`) | `.../pause`, `.../resume` |
| `ChangeSchedule` | `jobs:write` | Change schedule | `schedule_job` on an existing recurring job | `PUT /v1/recurring-jobs/{name}` on an existing one |
| `Unschedule` | `jobs:write` | Remove a recurring job | `remove_recurring_job` | `DELETE /v1/recurring-jobs/{name}` |
| `Delete` | `jobs:delete` | Delete | `delete_job` | `DELETE /v1/jobs/{id}`, `POST /v1/jobs/delete` |
| `Approve`, `Reject` | `approvals:decide` | Approve, Reject | | `.../approve`, `.../reject`; in code, `ApprovalService.ApproveAsync`, `RejectAsync` |

## Where permissions come from

A user has the union of the permissions of every rule they match. Only authenticated identities count: an anonymous user has no permission.

| Rule | Matches |
| --- | --- |
| `MapRole(role, permissions)` | `user.IsInRole(role)`: the role claim type of the identity's scheme |
| `MapScope(scope, permissions)` | A `scope`, `scp` or `http://schemas.microsoft.com/identity/claims/scope` claim containing `scope`, space-separated or one claim each |
| `MapClaim(type, value, permissions)` | A claim of that type with exactly that value |
| An [API key](#api-keys) | The permissions configured for the key |

`CronlynAuthorization`, a singleton, answers the same questions in your own code: `GetPermissions(user)`, `IsAllowed(user, action, job)` and `CronlynAuthorization.RequiredPermission(action)`.

## Defaults

Without `cronlyn.AddSecurity(...)`, Cronlyn behaves as it always has:

| Where | Without `AddSecurity` | With `AddSecurity` |
| --- | --- | --- |
| Dashboard | [Local requests](dashboard.md#authorization) only, which can do every job action and read the audit log; any other request gets HTTP 403 | An authenticated user with `jobs:read`; anyone else is challenged (anonymous) or gets HTTP 403. The local-only shortcut is off, whatever address the request comes from |
| MCP endpoint and HTTP API | Any authenticated caller has `jobs:read`, nothing more | The caller's mapped permissions, nothing more |
| Approvals | Users in the role `CronlynApprover` (`ApprovalService.DefaultApproverRole`) | Users with `approvals:decide` |

Once `AddSecurity` is called, nothing is implicit: a signed-in user who matches no rule can do nothing. To keep approvers in their usual role, map it: `s.MapRole("CronlynApprover", CronlynPermissions.ApprovalsDecide)`.

A local app with no sign-in of its own that adds an API key for an agent would lose its dashboard to the table's second column. `s.KeepLocalDashboard = true` (default `false`) keeps the dashboard answering [local requests](dashboard.md#authorization) with every job action and the audit log, as without `AddSecurity`; remote requests still get HTTP 403. The MCP endpoint and the HTTP API keep their own authentication: a local request without a key has no permission there. Combining it with a dashboard sign-in (`AddOidc`) stops the app at startup with `KeepLocalDashboard cannot be combined with a dashboard sign-in`.

## API keys

`AddApiKeys` (in `Cronlyn.Api`, which `Cronlyn.Mcp` references) lets agents, CI pipelines and scripts call the MCP endpoint and the [HTTP API](api.md) with a key. Each key has a name, the SHA-256 of the key (never the key itself) and its permissions:

```json
{
  "Cronlyn": {
    "ApiKeys": {
      "ci-2026-12": { "Hash": "<64 hex digits>", "Permissions": [ "jobs:read", "jobs:write" ] },
      "claude-desktop": { "Hash": "<64 hex digits>", "Permissions": "jobs:read" }
    }
  }
}
```

`Permissions` is an array or one comma- or space-separated string of the names in [Permissions](#permissions). A key with a missing or malformed hash, or an unknown permission, stops the app at startup with a message that names the key.

Generate a key and its hash with `CronlynApiKeys`:

```csharp
string key = CronlynApiKeys.NewKey();    // crn_ + 32 random bytes, base64url: give it to the client once
string hash = CronlynApiKeys.Hash(key);  // SHA-256, 64 lowercase hex digits: put it in the configuration
```

or from a shell:

```bash
key="crn_$(openssl rand -base64 32 | tr '+/' '-_' | tr -d '=')"
printf %s "$key" | shasum -a 256 | cut -d' ' -f1
```

```powershell
$key = "crn_" + [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)).TrimEnd('=').Replace('+','-').Replace('/','_')
[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($key))).ToLower()
```

Use random keys like these: a SHA-256 is safe to store for a 32-byte random key, not for a password a human chose.

A client sends the key as `Authorization: Bearer <key>` or `X-Api-Key: <key>`. A bearer token that is not a configured key is left to your app's own scheme, so JWT callers and API keys share the endpoint. The presented key is hashed and compared with every configured hash in constant time. A wrong, revoked or malformed key gets HTTP 401 with the same answer whatever was wrong.

The key is never logged or audited. The audit log records the caller as `api-key:<name>`, for example `api-key:ci-2026-12`, so you can tell when each key was last used.

**Rotate** a key by adding the new one next to the old, moving the client, then removing the old entry: several keys can be active at once. **Revoke** a key by removing its entry. The section is read again whenever the configuration reloads (`reloadOnChange` files, Azure App Configuration, Key Vault refresh), so neither needs a restart; a reload with an invalid entry accepts no key at all until it is fixed.

`AddApiKeys` adds the authentication scheme `CronlynApiKey` (`CronlynApiKeys.Scheme`). If your app had a single scheme of its own and no default scheme, that scheme stays the default. Only the MCP endpoint, the HTTP API and the [webhooks](integrations.md#verify-the-sender) of `hook.RequireApiKey()` accept API keys: the dashboard and your app's own endpoints do not, even when API keys are your app's only scheme (ASP.NET Core then makes `CronlynApiKey` the default scheme, but it authenticates nobody outside those endpoints).

## OpenID Connect sign-in for the dashboard

`AddOidc` (in `Cronlyn.Dashboard`) signs dashboard users in with an OpenID Connect provider (Microsoft Entra ID, Auth0, Keycloak, Google...) for apps that have no sign-in of their own. It is a thin preset over ASP.NET Core's `OpenIdConnect` and cookie handlers:

- the authorization code flow with PKCE, under the scheme name you give (`Entra`);
- a cookie named `cronlyn.<scheme>`, HTTP-only, `SameSite=Lax`, valid 8 hours with sliding expiration;
- the claims keep the names of the token (`MapInboundClaims = false`): the role claim is `roles`, so `MapRole` matches app roles, and `MapClaim("groups", ...)` and `MapScope` work as written;
- the dashboard authenticates with that cookie only, so your app's own default scheme is untouched; a signed-in user without `jobs:read` gets HTTP 403.

Set at least `Authority`, `ClientId` and `ClientSecret` in the delegate, and register `https://<your app>/signin-oidc` as the redirect URI at the provider. The preset needs the `Microsoft.AspNetCore.Authentication.OpenIdConnect` package, which is not part of the ASP.NET Core shared framework: `Cronlyn.Dashboard` references it. An app that already signs users in does not need the preset: map its roles and claims instead.

## Rules for single jobs

`Authorize` adds a rule that every action must pass on top of its permission: `(ClaimsPrincipal user, CronlynAction action, JobTarget job) => bool`. With several rules, all must allow the action.

`JobTarget` describes the job:

| Member | Content |
| --- | --- |
| `Name` | The job's name; for a workflow's approval request, the workflow's name; `*` when a whole queue is paused or resumed |
| `Queue` | The execution's queue, or for a job type or a recurring job the queue of its registration (`default` when none is set). Null when unknown: a recurring job that never ran, seen from an app that does not register it (a dashboard hosted apart from the workers), or a deleted execution in the audit log |
| `Id` | The execution's id, when the action is about one execution |
| `RecurringJobName` | The recurring job's name, when the action is about one recurring job (schedule, change, remove, pause, resume, trigger, backfill) |
| `Tenant` | The execution's [tenant](execution.md#share-the-workers-between-tenants), when the action is about one execution that has one |

Write rules that fail closed: treat a null `Queue` as the most protected queue, as `job.Queue is not (null or "billing")` does above. `job.Queue != "billing"` would let anyone act on a billing recurring job whose queue Cronlyn cannot resolve.

The rules run on the server, wherever an action happens: every dashboard action, every MCP tool, every API route, and `ApprovalService.ApproveAsync` and `RejectAsync` called from your code. For an approval, the job is the one the request is about: the execution or recurring job an agent's call names, or the workflow.

A job the rules refuse for `CronlynAction.Read` is left out of lists: the dashboard's executions (Runs, Dead letters, a job's page, the running jobs of a worker), recurring jobs, history, approval list, audit page (the entries about that job) and command palette, and the MCP and API lists; its pages and its `?run=` sheet show "not found". The dashboard passes the same `JobTarget` as the MCP server and the API, `Tenant` included, so a tenant rule hides the same executions everywhere. The lists are filtered after paging, so a page can hold fewer items than its size. Bulk calls (**Retry all**, the selection bar's **Retry** and **Cancel**, `retry_jobs`, `cancel_jobs`, the API's bulk routes) only change, and only count, the jobs the rules let the user act on. An MCP refusal names the job id or name the caller gave, never the name of a job it resolves to.

A refusal keeps the usual answer: `CRN-FORBIDDEN` for an MCP tool or an API route (HTTP 403), `CRN-APPROVAL-FORBIDDEN` for an approval, an error on the dashboard page. Every refusal is recorded in the audit log as a failed action, with the user's identity.

## Agents and automation

Three settings limit what remote callers (the MCP server and the HTTP API, never the dashboard or your own code) may do, whatever their permissions. They sit here, not on one endpoint, so a caller held back on one endpoint is held back the same way on the other:

```csharp
cronlyn.AddSecurity(s =>
{
    s.ExposeJobs("send-reminder", "generate-pdf");            // the job types remote callers may schedule
    s.RequireApproval(CronlynAction.Delete, CronlynAction.Retry); // a person approves these first
    s.MaxChangesPerMinute = 20;                                 // per caller, MCP and API together
});
```

- `ExposeJobs`: `schedule_job` and `POST /v1/jobs` accept these job types only, and `update_job` and `PATCH /v1/jobs/{id}` change the payload of these types only; any other is refused with `CRN-JOB-NOT-EXPOSED`. None by default. The list is the same for every remote caller: to let a backend service schedule a type that agents may not, add an `Authorize` rule on the caller's name, for example `api-key:billing-service`. See [Exposed job types](mcp.md#exposed-job-types).
- `RequireApproval`: a call that performs one of these actions creates an approval request instead, whatever tool or route performs it (bulk ones included). See [Human approval](mcp.md#human-approval).
- `MaxChangesPerMinute`: see [Cap changes per caller](mcp.md#cap-changes-per-caller).

These three settings alone do not turn the permission model on: `cronlyn.AddSecurity(s => s.ExposeJobs("heartbeat"))` keeps the [defaults](#defaults), so the dashboard still answers local requests and agents still have `jobs:read` only. Any other setting (a role, a scope, a claim, an API key, a rule, a dashboard sign-in) turns it on.

## Four-eyes approvals

An approval request needs a second person: whoever asked for it cannot approve it, even with `approvals:decide`. Cronlyn compares the approver's name (`Identity.Name`) and the `NameIdentifier` claim with the request's `RequestedBy`, ignoring case, so an agent whose identity is also mapped to `approvals:decide` (or a user signed in under the same name as the agent) is refused with `CRN-APPROVAL-FORBIDDEN`. The request stays pending, and the refusal is in the audit log. Rejecting your own request is allowed: it only withdraws it.

## Open dashboards

A Blazor dashboard keeps the user of the request that opened it: its circuit never sees the cookie again. So that a revoked user does not keep an open tab working, the dashboard revalidates its user:

- the expiry of the sign-in cookie, on every action: Cronlyn stamps it on the user of every cookie scheme (the [OpenID Connect preset](#openid-connect-sign-in-for-the-dashboard) and your app's own), so a tab stops working when its cookie expires;
- your own checks, every `DashboardRevalidationInterval` (1 minute by default):

```csharp
cronlyn.AddSecurity(s =>
{
    s.DashboardRevalidationInterval = TimeSpan.FromMinutes(1);
    // IUserDirectory is your user store (ASP.NET Core Identity's UserManager, your database...), resolved from the circuit's services.
    s.RevalidateDashboardUser((user, services, cancellationToken) =>
        services.GetRequiredService<IUserDirectory>().IsActiveAsync(user.Identity?.Name, cancellationToken));
});
```

A check returns false for a user who is no longer valid: disabled, role revoked, security stamp changed. Once a check fails or the cookie expires, the dashboard refuses every action of that user, and the page reloads, so the next request authenticates again (and signs the user in again or refuses them). A user whose roles changed but who is still valid keeps the claims of their sign-in until the cookie is renewed: return false to force it.

## Secrets

Secrets in logs, exception messages and audit entries are replaced by `[REDACTED]` before they leave Cronlyn, for every user, admins included: in the dashboard's pages, the MCP tools, the facts sent to an LLM, and the exceptions Cronlyn records on spans and in its own logs (see [Observability](observability.md#traces)). See [Secret redaction](mcp.md#secret-redaction).

## Payloads

A job's payload often holds personal data: an email address, an order, a customer id. Only users with `jobs:write` see it, on an execution's dashboard page and in the MCP tool `get_job`, with its secrets redacted as above. Users without it, read-only viewers and agents with `jobs:read`, see `[REDACTED]` in place of the whole payload. Without `cronlyn.AddSecurity`, MCP callers have `jobs:read` only, so agents never see payloads, while local dashboard requests do.

```csharp
cronlyn.AddSecurity(s => s.PayloadPermission = CronlynPermissions.JobsRead); // every reader sees payloads
```

## Tags

[Tags](jobs.md#tags) are shown to every user with `jobs:read` and to every agent, in lists, on job pages, in `list_jobs` and `get_job`, and in [job events](execution.md#job-events). They are made to find jobs (an order number, a customer id), not to hold personal data: that goes in the payload, which `PayloadPermission` protects. A tag whose `key=value` the secret redactor recognizes as a secret is refused with `CRN-INVALID-REQUEST`, so a secret never reaches the storage through a tag.

## Webhook triggers

The endpoint of [`app.MapCronlynWebhooks()`](integrations.md#trigger-a-job-from-a-webhook) takes requests from other systems, so every webhook must verify its sender: a webhook without a verifier stops the app at startup, and there are no anonymous webhooks. On each request, in this order:

- the body is read up to `hook.MaxBodySize` (1 MiB by default) and no further: a larger one is refused with `413` before it is read in full;
- the signature is checked before the body is parsed, and compared in constant time (`CryptographicOperations.FixedTimeEquals`), so its timing tells nothing about the expected value;
- a Standard Webhooks timestamp more than 5 minutes away from now is refused, so a captured request cannot be replayed later; a replay within the window has the same `webhook-id`, so it returns the same job and runs nothing again;
- under `RequireApiKey`, the key needs `jobs:write`, and the `Authorize` rules apply to the job.

A webhook never goes through `RequireApproval`: a verified request enqueues its job at once, even when `CronlynAction.Schedule` needs an approval on the MCP server and the API. Limit what a webhook may start by the job it maps to, and by `Authorize` rules under `RequireApiKey`.

Webhook secrets stay in memory: they are never stored, logged, written to the audit log or put in a job, an exception or a ProblemDetails. A refusal says what was wrong (a missing header, a signature that does not match, a timestamp outside the window), never the expected signature. Read secrets from configuration or a secret store, and add `RequireRateLimiting` to the route group to limit what a flood of unsigned requests costs.

## Alert webhooks

Slack and Teams webhook URLs carry their secret in their path, and a webhook channel can have a signing secret. Cronlyn keeps them in memory only: never stored, logged, shown in the dashboard, written to the audit log or recorded in a trace (with a parent-based sampler); only HTTPS is accepted outside loopback, and redirects are never followed. See [Alerts](alerts.md#webhook-urls-are-secrets).

## Migrating from earlier versions

The settings that moved into `AddSecurity` in 0.2, and those the previews before 0.1 used, are listed in [Upgrading](upgrading.md).

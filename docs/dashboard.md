# Dashboard

`Cronlyn.Dashboard` is a real-time Blazor dashboard, included in the open-source package. Operators see every job, retry or cancel it, and follow executions live, without writing code.

```csharp
builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.AddDashboard();
    cronlyn.AddSecurity(s =>
    {
        s.MapRole("ops-admin", CronlynPermissions.All);
        s.MapRole("ops-viewer", CronlynPermissions.JobsRead | CronlynPermissions.AuditRead);
    });
});

var app = builder.Build();
app.MapCronlynDashboard();
```

The dashboard is mapped at `/cronlyn` by default; pass a path to change it: `app.MapCronlynDashboard("/ops/jobs")`. To show it in your application's colours and theme, pass its options: see [Your colours and theme](#your-colours-and-theme).

`app.MapCronlynDashboard()` without `cronlyn.AddDashboard()` stops the app at startup with `The Cronlyn dashboard is not registered: call cronlyn.AddDashboard() in AddCronlyn.`, and without `AddCronlyn` at all with `Cronlyn is not registered: call builder.Services.AddCronlyn(...) before app.MapCronlynDashboard().`

## Authorization

The dashboard uses your application's authentication, and the permissions of [Security](security.md): the same model as the MCP server.

| Who | Access |
| --- | --- |
| A user with `jobs:read` | The dashboard: jobs, executions, logs, failure explanations, approval requests |
| ... and `jobs:write` | Retry (one or all), cancel, trigger, pause, resume, change schedules, remove recurring jobs added at runtime, send test alerts |
| ... and `jobs:delete` | Delete |
| ... and `approvals:decide` | Approve and reject |
| ... and `audit:read` | The audit page |
| An authenticated user without `jobs:read` | HTTP 403 |
| An anonymous user | A challenge: HTTP 401 or a sign-in redirect, depending on your authentication scheme |
| No `cronlyn.AddSecurity` configured | Requests from the local machine only, which can do every job action; every remote request gets HTTP 403 |
| `s.KeepLocalDashboard = true` | The same, next to the permission model of the MCP endpoint and the HTTP API; not with `AddOidc` ([Defaults](security.md#defaults)) |

"Local" means the connection comes from a loopback address (or none: Unix socket, named pipe), the `Host` is `localhost` or a loopback IP, and the request carries no forwarding header (`X-Forwarded-For`, `X-Forwarded-Host`, `X-Original-For`, `X-Real-IP`, `Forwarded`). A request relayed by a reverse proxy, even one on the same machine, is therefore refused, and so is a web page that reaches the dashboard through DNS rebinding. Do not rely on it to protect a deployed app: configure `cronlyn.AddSecurity` before you deploy. Once it is configured, the local-only shortcut is off.

The dashboard authenticates with your app's default scheme. An app without a sign-in of its own can use the [OpenID Connect preset](security.md#openid-connect-sign-in-for-the-dashboard): `s.AddOidc("Entra", o => ...)`.

An open dashboard revalidates its user: once the sign-in cookie expires, or a check of your own says the user was revoked (every minute by default), it refuses the user's actions and reloads the page. See [Open dashboards](security.md#open-dashboards).

Every action a user may not do (retry, cancel, delete, trigger, pause, resume, change schedule, remove a recurring job, approve, reject) is hidden **and** refused by the server, so calling it directly does not work either; the refusal is recorded in the audit log. [Rules for single jobs](security.md#rules-for-single-jobs) apply too: a job a rule hides from a user is not listed, and its page shows "not found".

## Pages and navigation

Every page has its own address under the dashboard's path, and the sidebar groups them:

| Group | Page | Address | What it shows |
| ----- | ---- | ------- | ------------- |
| Monitor | Overview | `/cronlyn` | The [health, the load and what runs next](#overview) |
| Monitor | Factory floor | `/cronlyn/floor` | The [factory floor](#factory-floor) full size: queues, workers, shipped jobs and dead letters, with a camera |
| Monitor | Runs | `/cronlyn/runs` | Every execution, newest first, with [state tabs and a filter bar](#runs-and-dead-letters) |
| Monitor | Dead letters | `/cronlyn/dead-letters` | Only the dead-lettered executions, [by execution or by error](#by-error), with **Retry all** |
| Monitor | LLM usage | `/cronlyn/llm` | What the [LLM calls](#llm-usage) cost today and on the 6 days before, by job and by model |
| Configure | Schedules | `/cronlyn/schedules` | The [recurring jobs](#schedules), soonest first, and **Run now** |
| Configure | Queues | `/cronlyn/queues` | The [queues](#queues), highest priority first, what waits in each; pause or resume one |
| Configure | Workers | `/cronlyn/workers` | The live [workers](#workers) and those lost in the last 24 hours, and what each runs |
| Configure | Alerts | `/cronlyn/alerts` | The [alert channels](#alerts) and **Send test alert** |
| Govern | Approvals | `/cronlyn/approvals` | The pending [approval requests](#actions) |
| Govern | Audit log | `/cronlyn/audit` | Every action, newest first; see [Audit log](#audit-log) |

A job keeps its page at `/cronlyn/jobs/<job name>` and a request at `/cronlyn/approvals/<id>`. An execution opens in a [side sheet](#execution-sheet) over the page it was opened from, with `?run=<id>` in the address; `/cronlyn/executions/<id>` shows the execution's job page with its sheet open.

The executions list used to be the dashboard's root. An old link still works: `/cronlyn?state=DeadLettered` answers a redirect to `/cronlyn/dead-letters` (the other criteria kept, the state dropped), and any other root address with a filter (`name`, `state`, `queue`, `tag`, `from`, `to`, `cursor`) to `/cronlyn/runs` with the same query. The redirect comes after the sign-in, so it never shows a signed-out user where a link leads.

The sidebar counts what each page lists, live: runs and dead letters (left out when [rules for single jobs](security.md#rules-for-single-jobs) are set, since a count would reveal the jobs a rule hides), schedules, queues, live workers and alert channels, and a badge with the pending approval requests you may see. From 1 000 up, a count is written in metric form with one decimal (`1.2k`, `490.2k`) and its exact value shows on hover (`1 200`); a dead-letter count above zero is in the Dead-lettered colour. A user without `jobs:write` reads "Read only: you lack jobs:write" at the foot of the sidebar.

The top bar holds **Search jobs, pages**: the command palette, also opened with ⌘K (Ctrl+K off Apple platforms). It lists the pages first, then the jobs (the registered job types, the recurring jobs and the jobs of the newest 50 executions, without the jobs a rule hides from you), matching what you type in any case, 8 results at most. ↑ and ↓ move the selection, Enter opens it and Escape closes the palette, giving the focus back to the search button. On a page with a name filter, `/` puts the cursor in it.

On a phone, a tab bar at the bottom reaches Overview, Runs, Dead letters (with a dot that counts the dead letters, `99+` past 99) and Schedules; **More** opens the full page list. Between a phone and a desktop, the sidebar becomes a strip with a **Menu** button.

## Overview

The dashboard's root answers "is the scheduler fine, and if not, what do I do" on one page.

[![The Overview page of the dashboard in the dark theme: tiles for running, succeeded and dead-lettered executions and the LLM spend today, the factory floor of the queues, and Needs attention with a Retry button per failing job and an approval waiting for review.](images/dashboard-overview.webp)](images/dashboard-overview.webp)

**Headline.** Under the title: "1 job failing · 312 dead-lettered" when a job's alert rule is broken, "2 items need attention" when something else is, or "All clear · 3 running".

**KPI tiles.** Four tiles, each a link to its page:

| Tile | Value | Caption | Sparkline | Opens |
| ---- | ----- | ------- | --------- | ----- |
| Running | Executions running now | "on 2 workers · 4 waiting" | Attempts running per minute, last 60 min | `runs?state=Running` |
| Succeeded | Succeeded executions in storage | "97.5 % success rate" (succeeded over succeeded and dead-lettered) | Succeeded per minute, last 60 min | `runs?state=Succeeded` |
| Dead-lettered | Dead-lettered executions, in the Dead-lettered colour above zero | "across 2 jobs", or "Nothing to retry" with no sparkline | Dead-lettered per minute, last 60 min | `dead-letters` |
| LLM spend today | Today's estimated amount per currency, written as on [LLM usage](#llm-usage) ("0.3066 EUR"), the exact amount on hover | "estimated · yesterday 0.1200 EUR", or "No priced LLM call yet" | One point per UTC day, last 7 days | `llm` |

Every count from 1 000 up is written in metric form with one decimal (`490.2k`), the exact value on hover (`490 163`).

**Queues.** The [factory floor](#factory-floor): at most 5 belts, 4 machines and 3 pallets. **All queues** opens the Queues page and the corner button, "Open the factory floor", the floor page. On a phone (below 600 px) the panel lists the queues instead: each with its status (Active, or Paused with who paused it, when and why), the executions waiting in it and one action, **Pause** or **Resume**; the first 12, then **Show N more queues**.

**Needs attention.** One row per subject: a glyph, the subject (a link to its page) over a meta line, and one action. A failing job shows its newest error code and how long it has been failing ("HttpRequestException · 6 min") and carries its dead letters: **Retry 3** replays them. A paused queue or recurring job offers **Resume**, a pending approval request **Review**. Failing jobs come first, then the approval requests, the other items most serious first, and the jobs that only have dead letters; 6 rows, then **View all N**. Without `jobs:write` the actions are hidden ("3 dead" stands in for **Retry 3**), and the server refuses them and records the refusal in the [audit log](#audit-log). The items are the answer of `IJobScheduler.GetHealthAsync()`, the same as the MCP tool [`get_health`](mcp.md#health) and `GET /cronlyn/api/v1/health`: jobs whose alert rules are broken (failing, slow, a missed deadline, no success within their `RequireSuccessWithin` window), waiting jobs no live node can run, dead-lettered jobs per job name, paused recurring jobs and queues, and nodes that died in the last 24 hours. With nothing to report, the panel says "Nothing needs attention."

**Throughput.** The executions that finished, per minute over the last 60 minutes, per hour over the last 24 hours or per UTC day over the last 7 days (the **1 h**, **24 h** and **7 d** control, kept in the address as `range=1h`, `24h` or `7d`), stacked as Succeeded, "Skipped, expired, cancelled" and Dead-lettered. Times are UTC; the last bar is the current minute, hour or day. The counts come from the scheduler's [throughput series](observability.md#throughput).

**Next runs.** The 6 recurring jobs that run soonest, in plain words: "Every 10 seconds · Brussels", "in 7 s", and the local date and time when the run is 12 hours away or more ("Sat 5 Dec, 02:00"). The cron expression and the time zone are in the tooltip. Paused and ended jobs are left out; **All N** opens the Schedules page.

While [rules for single jobs](security.md#rules-for-single-jobs) are set, the Running, Succeeded and Dead-lettered tiles show "–", the headline carries no count of them, Throughput is hidden (a count would reveal the jobs a rule hides), and Needs attention, Queues and Next runs list only what you may see.

When the page is too narrow for four tiles beside a side column, the tiles go in pairs and every panel takes the full width; a tile too narrow for its sparkline drops it, and a value too long for its tile ends in an ellipsis, the exact value on hover. On a phone, Needs attention comes first, the tiles go in pairs without their sparklines, and every panel takes the full width. No page scrolls sideways, from a phone to a wide screen: state tabs wrap onto a second line and long ids wrap in their cell.

## Factory floor

The scheduler drawn as a working floor, from what the storage says. It fills the Overview's Queues panel and the Queues page's first panel, and the **Factory floor** page (`<dashboard path>/floor`, in the sidebar under **Monitor**, in the command palette, and behind the panels' "Open the factory floor" button) shows it full size.

| Object | Is | Label |
| ------ | -- | ----- |
| Belt | A queue, highest priority at the back; it stops and turns translucent while the queue is paused. Its waiting jobs pack against the gate at the machine end, two rows past 12, 24 at most drawn | The queue's name (opens the [queue sheet](#queues)), "14 waiting" or a **Paused** chip whose tooltip says who paused it, when and why, and **Pause** or **Resume** for users who may |
| Machine | A live worker, or one lost in the last 24 hours (translucent, its lamp in the warning colour); its running jobs sit on top, 6 at most drawn | The worker's id (opens the [worker sheet](#workers)) and "3 running", or "Lost 3 h ago". With more than 3 machines, one label: "6 live workers" (a link to the Workers page), "12 running · 1 lost" |
| Shipping belt | Where succeeded jobs leave the floor | "Shipped" (a link to the succeeded runs) and "2.3k succeeded" |
| Pallet | One per error code: the attempt's error code, else the short name of the exception its last attempt threw, else "Unknown". A pallet holds 50, one Retry page; a full one is wrapped and a new one goes on top, three wrapped high at most | The code and its count; past the limit the smallest codes share one "Other (4 codes)" pallet (an error code that is itself `Other` keeps a pallet of its own) |
| Tray | Stands in for the dock while nothing is dead-lettered | "Dead-lettered 18" (opens the tray sheet), and **Retry all** (to Dead letters) for users with `jobs:write` |

The overview and the Queues page draw at most 5 belts, 4 machines and 3 pallets (the top two codes and Other); the floor page 12, 12 and 9. The other queues are behind a "+3 queues" link to the Queues page.

**Sheets.** Each label is a button over a drawing hidden from assistive technology, so the floor is reachable with the keyboard; a click on the object opens the same sheet as its label. A pallet's sheet shows its count, "2 wrapped pallets of 50, 37 on the open one", the jobs it holds (each linking to its job page) and **Retry N**, which retries each of its executions still dead-lettered (each checked and audited as `retry`) and whose toast says how many ("6 retried") and offers **Cancel them**, which cancels only those. An action the server refuses (a permission lost since the page loaded, a rule) shows its reason above the floor. The tray sheet lists the dead letters by job, each with **Retry N**, or says "The tray is empty.". The dead letters are grouped from the newest 1 000; past that the sheets say "Grouped from the newest 1.0k of 1.2k dead letters." (not while rules for single jobs are set: the total would count the jobs a rule hides). They are grouped again when their count or the newest of them changes.

**Motion is real.** Every second the page reads the storage again and compares it with the previous read. Each execution dead-lettered since moves one crate to its pallet, at most 2 per belt per second. Successes set the flow: crates drop onto the belts that shipped in the last minute, in proportion to what each shipped, ride to the gate (or join the back of the waiting line, whose front crate leaves for the machine), pass through a live machine and leave on the shipping belt. The flow follows the last minute's successes, at least 0.4 and at most 3 crates a second while anything shipped, and stops when nothing did: a crate stands for the rate, not for one execution, and the counts in the labels stay exact. Nothing moves on the first read after the page opens. A crate rides through a live machine serving its queue, which is not necessarily the worker that ran it: the path is illustrative.

**Camera.** On the floor page, drag to turn, right-drag to move and scroll to zoom, or use the toolbar in the scene's corner: **Turn left**, **Turn right**, **Zoom in**, **Zoom out** and **Reset the view**. A drag of more than 5 px never opens a sheet. The labels follow the camera, and one that would cover another or leave the scene waits hidden until the view clears; at the reset view every label fits (below 520 px wide, colliding labels hide until you zoom).

**Fallbacks.** Without WebGL, the scene draws a 2D plan of the same floor, with the same labels and sheets and no camera toolbar. Under `prefers-reduced-motion` it draws still frames and moves no crate, and the counts still update. While the live connection is down, the floor stills and dims. If the 3D renderer cannot start (a lost context, a blocked GPU), the scene falls back to the 2D plan. On phones the overview hides its scene and shows the queue table: the hidden scene reads nothing and draws nothing until it shows again. The 3D floor uses three.js 0.160.0 and its OrbitControls (MIT), shipped inside the package and loaded only when a scene is on screen: the dashboard makes no CDN request.

While [rules for single jobs](security.md#rules-for-single-jobs) are set, the belts carry no waiting count, the machines no running count and the shipping belt no succeeded count, and the pallets hold only the dead letters you may see.

## Live activity

When a job starts, succeeds or fails, the dashboard shows the new state without a page reload. An open page reads the storage again every second, so it also shows jobs run by other nodes or by another app. A refresh keeps the scroll position, the focus and what you are typing in a form. The top bar shows **Live** while the page is connected (**Reconnecting** while the connection is retried, **Offline** once it gives up or the session is paused), and the sidebar the number of pending approval requests you may see next to **Approvals**. When the live connection drops (the app stops or restarts), a banner under the top bar says so and the page tries again on its own, while it stays readable; if it gives up, **Retry** tries once more, and after a server restart **Reload the page** opens a fresh session.

## Reading the pages

- Each of the 8 states has its colour, its icon and a plain name: Scheduled, Enqueued, Running, Succeeded, Skipped, Expired, Cancelled, Dead-lettered. Running is the only one that moves, and it stops moving when the system asks for reduced motion.
- Times are relative ("2 min ago", "in 4 h 32 min"); hover one to see the exact UTC time. Log lines keep their UTC clock time. Every execution shows how long it ran, or has been running.
- Every page below a page of the sidebar has a breadcrumb (**Runs › job**, **Approvals › Request #3**), and the browser tab names the page.
- An execution's payload is folded under **Payload**, shown only to users with `jobs:write` (others see `[REDACTED]`); see [Payloads](security.md#payloads).
- An execution's sheet shows its tags, and the latest [run report](jobs.md#run-report): the summary and the named metrics the job recorded, secrets in the summary redacted.
- A stack trace is folded under **Stack trace**, with redacted secrets and file paths cut to their last folder (`…/Billing/Invoices.cs:line 42`). **Show full file paths** reveals the paths as the exception recorded them.
- The dashboard follows the system's light or dark setting. The button at the right of the top bar switches theme; the choice is kept in the browser (`localStorage`). A host application can [set the theme itself](#your-colours-and-theme), and the button is then gone.
- The pages work on a phone: tables become one card per row, and buttons and fields are large enough to tap.
- A queue or an execution opens in a side sheet at the right edge: a dialog that takes the focus, closed by its **Close** button, Escape or a click beside it, which gives the focus back to what opened it.
- After an action, a toast at the bottom says what happened for 6 seconds and offers the real inverse action when there is one, never an undo: pausing `emails` says "Paused emails. Running jobs finish; nothing new is claimed." with **Resume**, and resuming it offers **Pause again**. The inverse is an action of its own, recorded in the audit log, with a toast of its own ("Resumed queue: emails.").

## Runs and dead letters

**Runs** (`/cronlyn/runs`) lists every execution in storage, newest first. **Dead letters** (`/cronlyn/dead-letters`) is the same list pinned to the dead-lettered ones, the executions that used every attempt; `/cronlyn/runs?state=DeadLettered` is a valid Runs view of them too.

[![The Dead letters page: the dead-lettered executions listed by job, among them charge-legacy-gateway, with their state, error code, queue, attempts and age.](images/dashboard-dead-letters.webp)](images/dashboard-dead-letters.webp)

Above the list, one tab per state, after **All**, shows how many executions are in it within the rest of the filter, written in metric form from 1 000 up (`2.4k`, the exact `2 400` on hover). The counts are left out when [rules for single jobs](security.md#rules-for-single-jobs) are set, since a count would reveal the jobs a rule hides. **Dead-lettered** opens Dead letters; every other tab opens `runs?state=<State>`; every tab keeps the rest of the filter.

The filter bar holds the job name (**/** focuses it), a queue select ("All queues", then the queues you may read), [tags](jobs.md#tags) and a creation range (`from` inclusive, `to` exclusive). The criteria combine, and the name, queue and tags match exactly. A tag is written `key:value`, for example `order:981`; the filter can hold several, and a job must carry them all. Enter in a text field, or a change of the queue or a date, applies the filter. Each row shows its job's tags, and clicking one adds it to the filter. The filter is the page's query string, for example `/cronlyn/runs?queue=bulk&from=2026-12-05T09:00&to=2026-12-05T10:00` or `/cronlyn/runs?tag=order:981&tag=customer:42`, so a filtered list is a link you can share: a viewer who opens it sees the same executions. Times without an offset are UTC.

Each row shows the job name (a link to its page), the short execution id (`01a2465b…9b8a`, the full id on hover, which opens the execution in its [sheet](#execution-sheet)), the state with its Cronlyn error code, the queue, the attempt, when it was created and how long its last attempt ran. The list shows 50 executions a page: the footer reads "Showing 50 of 120" (without rules, "Showing 50" with them) and has an **Older** link to the next page.

### By error

On Dead letters, **By execution** and **By error** switch between the list and the view by error (`/cronlyn/dead-letters?view=errors`), which keeps the page's filter. It groups the matching dead letters by the error of each job's newest dead letter: its Cronlyn code (`CRN-LLM-INVALID-OUTPUT`) or, without one, the short exception type of its last attempt (`HttpRequestException`, the full name on hover), otherwise `Unknown`. Each group shows how many dead letters it holds, the newest one's message verbatim (secrets redacted), the jobs, since when (the first of its dead letters to finish), and **Retry N**, which replays every matching dead letter of those jobs, whatever its own error ("Retried 4 dead-lettered of the jobs last failing with HttpRequestException."). The footer reads "2 errors · 6 dead-lettered".

A job whose dead letters carry two different errors sits in the group of its newest one, and its group's retry replays all of its matching dead letters. Only the jobs registered in this app are grouped (a dashboard hosted apart from the workers lists the others under By execution only), and a job a rule hides never shows up. With rules set, the counts are left out and the button reads **Retry**.

### Bulk retry and cancel

A user with `jobs:write` gets a checkbox per row. Once every row of the page is ticked, "Select all 120 that match this filter" turns the selection into "All 120 matching executions selected". **Retry** and **Cancel** in the selection bar then change the ticked rows, or every execution that matches the filter, the ones created after the click left out. Whenever the list is pinned to Dead-lettered, the banner "120 dead-lettered match this filter, not only this page." offers **Retry all 120**, which starts the same run.

A run over every match goes a page of 50 at a time, oldest first. The toast shows "Retrying 120 · 50 done", a progress bar and **Stop**, which is checked between two pages: up to 50 changes land after the click, and every later page stays as it was. Leaving the page stops the run the same way. A job the action does not apply to (retry takes dead-lettered, cancelled, expired or skipped jobs; cancel takes scheduled, waiting or running ones), or that someone else changed meanwhile, is skipped and reported: "Retried 1 execution; 1 could not be retried." Each job changed writes its own `retry` or `cancel` entry in the audit log, with the operator's identity.

When the run ends, its toast ("Retried 120 executions in 3 pages of 50.", "Stopped after 50 of 120. The other 70 are unchanged.") offers the real inverse for exactly the jobs it changed: **Cancel them** after a retry, **Retry them** after a cancel ("Cancelled the 4 retried: sync-invoices, charge-card."). It never offers an undo, and the inverse changes only the jobs still in a state it applies to. The changed jobs are kept on the open page only.

A user without `jobs:write` sees no checkbox, no **Retry all** and no group **Retry**, and the dashboard refuses a bulk call from that user and records the refusal in the audit log. With rules set, a bulk run skips every job a rule refuses.

## Audit log

The audit page, at `<dashboard path>/audit`, lists the audit log newest first: every action taken from code, the dashboard, the MCP server, the HTTP API or a [webhook](integrations.md#trigger-a-job-from-a-webhook), with its time, the actor's identity, the source (`code`, `dashboard`, `mcp`, `api` or `webhook`), the action, the target, the result and the arguments. It shows 50 entries a page, with an **Older** link to the next page.

It has the same kind of filter as the executions list, also carried by the query string: actor, source, action, target and a time range, for example `/cronlyn/audit?actor=alice@example.com&source=dashboard`. Actor, source, action and target match exactly.

It needs `audit:read`. [Rules for single jobs](security.md#rules-for-single-jobs) apply: an entry about a job the rules hide from the user is left out. The jobs a page's entries name are read in one storage call. Secrets in the arguments and results (passwords, keys and tokens in connection strings, headers or JSON) are replaced by `[REDACTED]` with the same redactor as failure explanations before the page is rendered.

## Logs and progress

Open a running execution to see its `ILogger` lines and its progress (reported with `await context.ReportProgressAsync(40)`) as they happen; see [Execution sheet](#execution-sheet).

Secrets in log lines, logged exceptions and attempt errors (passwords, keys and tokens in connection strings, headers or JSON) are replaced by `[REDACTED]` on the server, before the page is rendered, for every user, admins included; no permission reveals them. Add your own patterns with `cronlyn.Redaction`; see [Secret redaction](mcp.md#secret-redaction).

## Schedules

[![The Schedules page: the table of recurring jobs with its schedule in words and as written, its time zone, its next run and a Run now button per row.](images/dashboard-schedules.webp)](images/dashboard-schedules.webp)

A job type can have several [recurring jobs](scheduling.md#recurring-jobs-and-their-names), one per customer for example. The Schedules page (`<dashboard path>/schedules`) lists every recurring job you may see (the first 500): those with a next run first, soonest first, then the paused ones, then the ended ones, each group by name. Each row shows:

- **Job**: the recurring job's name, which opens its page, and under it the job type when it differs from the name, then where it comes from: **Declared in code**, **From configuration** or **Added at runtime**;
- **Runs**: the schedule in words ("Every 5 minutes", "Every day at 03:00"), with the schedule as written and its time zone on hover (`0 3 * * * (Europe/Paris)`); a cron expression the dashboard cannot phrase shows as written;
- **Expression**: the cron expression, or the interval (`every 00:45:00`), and **Time zone**: the schedule's own, `UTC` when it has none;
- **Next run**: relative ("in 5 min"), with the exact UTC time on hover; when it is an hour or more away, the local time in the schedule's zone under it ("Sat 5 Dec, 03:00"). A paused recurring job shows **Paused**, with who paused it, when and why on hover ("Paused by `alice@example.com` 2 h ago: Waiting for the schema migration"); one past its end or its maximum number of occurrences shows **Ended**.

With `jobs:write`, **Run now** triggers the recurring job at once ([`TriggerRecurringAsync`](scheduling.md#manage-recurring-jobs-at-runtime)): its next scheduled run does not move. The toast says "Triggered crm-sync now." and offers **Cancel it**, which cancels that execution. Both are recorded in the audit log, as `trigger` and `cancel`. Without `jobs:write` the button is hidden, and the server refuses the call and records the refusal. On a phone, the Expression and Time zone columns and **Run now** are hidden; a recurring job's page has them all.

`<dashboard path>/schedules?name=<job name>` keeps the recurring jobs of that name and those of that job type, so `/cronlyn/schedules?name=sync-customer` also lists `sync-customer-42`. The filter shows as a chip, "name: sync-customer", whose × button clears it. A recurring job an [Authorize rule](security.md#rules-for-single-jobs) hides from you is not listed. Pause, resume, change schedule, backfill and remove are on the recurring job's page.

## Recurring jobs

A job's page, `<dashboard path>/jobs/<job name>`, has a **Schedule** panel per recurring job of the job type (the first 100), each with:

- **Runs**: its schedule in words and its time zone ("Every day at 02:00 · UTC"), and **As written**: the cron expression, or the interval;
- **Source**: **Declared in code**, **From configuration** or **Added at runtime**;
- **Next run**, **Paused** or **Ended**; when it is paused, a **Paused** chip, and who paused it, when, and the reason;
- **Last occurrence**, **Calendar** ("Skips on be-holidays", "Postponed on …" or "None"), and how many occurrences it has had (of its maximum, when it has one), its start and end, when it has them;
- its actions, **Trigger now** first (see [Actions](#actions)). A change to a recurring job declared in code says it lasts "until the next deploy that changes the code" (for one from configuration, the configuration).

The page of a recurring job whose name is not a job type's, such as `<dashboard path>/jobs/sync-customer-42`, shows that recurring job alone, with its own executions. The **Recent runs** table shows which recurring job created each execution when the job type has several.

## Job page

A job's page answers, top to bottom: is it fine, what holds it back, how is it scheduled, and how did its last runs go.

- **The header**: the job's name and a chip, **Healthy** or **Failing for 6 min** (since the first dead-lettered execution of the current streak, as in [Needs attention](#overview)); under it, the schedule in words with its time zone and queue ("Every day at 02:00 · UTC · queue default"), or "Runs on demand · queue payments". At its right, the page's actions, the main one first: **Retry 3 dead-lettered** (only the executions the [rules](security.md#rules-for-single-jobs) let you retry are counted; from 1 000 up the count reads `1.2k`, with the exact value on hover), **Explain** while the job is failing, and **Run now** for a job with no recurring job (see [Actions](#actions)).
- **The last error**, while the job is failing: the error code, when there is one, and the message of the latest dead-lettered execution's last failed attempt, secrets redacted. **Explain** writes a summary, the probable cause and suggested fixes for that execution, as on the execution's page.
- **Four tiles** on the last 48 executions: **Last run** (its state, when and how long), **Success rate** (Succeeded out of Succeeded and Dead-lettered, "last 5 runs"), **Duration p50** with the p95 under it, then **Next run** for a recurring job, or **Dead-lettered** ("waiting for a retry", "nothing to retry") for an on-demand one.
- **Why it does not run**: a verdict ("Nothing holds it back.", "Held back: queue emails is paused.", "Nothing holds it back: it runs, and its executions fail.") above six checks, each with its value: **Job paused**, **Queue … paused**, **Calendar**, **A worker that can run it** ("1 live"), **Concurrency and rate limits** ("None reached") and **Due** ("in 12 h 16 min", or "Runs when enqueued"). A check that holds the job back gives the scheduler's explanation; see [Why didn't a job run?](execution.md#why-didnt-a-job-run).
- **Schedule**: the panel described in [Recurring jobs](#recurring-jobs).
- **Last 48 runs and the next 12**: one bar per execution, oldest first, its height the duration and its colour the state, then dashed slots for the next 12 scheduled occurrences of a recurring job that is neither paused nor ended. Each bar is a button named after its execution ("Succeeded, 44 min ago, 30 s") that opens its [sheet](#execution-sheet).
- **Recent runs**: the 10 newest executions, each with its actions behind its **…** button, and **All runs**, which opens the Runs page filtered by the job's name. An execution's short id (`01a2465b…9b8a`, the full id on hover) opens its [sheet](#execution-sheet).

## Execution sheet

[![The execution sheet of a dead-lettered charge-legacy-gateway execution after Explain: the summary, the probable cause and the suggested fixes, above the timeline of its three failed attempts.](images/dashboard-explain.webp)](images/dashboard-explain.webp)

An execution opens in a side sheet over the page it was opened from: from its id in a job's **Recent runs**, a bar of its **Last 48 runs**, the Runs and Dead letters lists, and the factory floor's lists. The address carries the open sheet as `?run=<id>` (`/cronlyn/jobs/charge-order?run=0193a4f2c1d84e6f9b2a7c3d5e8f9c1d`), so Back closes it and the address can be shared. `/cronlyn/executions/<id>` stays a working address: it shows the execution's job page with the sheet open over it. Closing the sheet (its **Close** button, Escape or a click beside it) removes `run` from the address; from `/cronlyn/executions/<id>` it goes to the job's page.

From top to bottom, the sheet shows:

- **The header**: `charge-order · execution` (the job's name links to its page) over the short id, `0193a4f2…9c1d`, then the state and the error: the execution's error code (`CRN-PAY-DECLINED`), else the short exception type of its latest failed attempt (`IOException`).
- **The facts**: Execution id, Queue, Worker (the node that ran it), Created and Duration, then Due, Finished, Skipped, Expires and Tags when they apply. A tag links to the Runs list filtered by it; on the Runs list, it adds itself to the tags already in the filter.
- **The actions**, right after the facts: **Retry** (**Run again** on a succeeded execution), **Cancel**, **Delete**, **Explain** (on a failed execution) and **Open job**. An action that does not apply stays visible, disabled, with the reason on hover ("A running execution cannot be retried", "A dead-lettered execution has nothing left to cancel"); one the user may not do is hidden, and the server refuses it. Retry, Run again and Cancel keep the sheet open and show a toast with their real inverse; Delete asks first, then closes the sheet and says what it deleted. See [Actions](#actions).
- **Progress**, while the execution runs and reports it: `Progress` and `40 %` over a bar.
- **Timeline**: `Waiting in queue` from its creation to its first attempt, then each attempt (`Attempt 1 · failed`, `Attempt 3 · running`) with its duration, and `Backoff` between two attempts, drawn on one time axis.
- **LLM usage**, for an execution whose attempts called a model: one row per attempt with the model, the input and output tokens and the estimated cost, and their total ("1.8k in · 500 out", the exact count on hover). Storage keeps no timing per call, so the calls inside an attempt are not drawn. See [LLM usage](#llm-usage).
- **Run report**: the summary and the metrics of the latest attempt that recorded one.
- **Logs**: each line with its UTC clock time, its level (`Info`, `Warn`, `Error`...) and its message, secrets redacted, marked `live` while the execution runs. The list follows new lines, and holds still once you scroll up.
- **Stack trace**, folded: the latest failed attempt's, with file paths cut to their last folder until **Show full file paths** (then **Cut file paths**).
- **Payload**, folded, `[REDACTED]` without `jobs:write`, and **Result**, folded.

## Actions

- **Retry** a dead-lettered, cancelled, expired or skipped job: a new attempt is enqueued. **Run again** a succeeded job: a new execution of the same job is enqueued with the same payload, and the succeeded one stays as it was. **Retry all** replays every dead-lettered job that matches the filter; see [Bulk retry and cancel](#bulk-retry-and-cancel).
- **Cancel** a running or waiting job.
- From an execution's [sheet](#execution-sheet), Retry, Run again and Cancel offer their inverse in the toast: "Retried execution 0193a4f2 of sync-invoices." with **Cancel it** (Run again's **Cancel it** cancels the new execution), and "Cancelled execution 0193a4f2 of sync-invoices." with **Retry it**. On a succeeded execution, **Run again** takes the place of Retry.
- **Delete** a job. Delete asks first, in the page: **Delete for good** or **Keep it** (Escape keeps it too). From a sheet, the sheet then closes and a toast says "Deleted execution 0193a4f2 of sync-invoices.".
- **Trigger now** a recurring job, **pause** or **resume** it, or **change its schedule**; see [Scheduling](scheduling.md#manage-recurring-jobs-at-runtime). **Pause…** opens a form with an optional reason and **Pause job**; a paused job's page shows "Paused by `alice@example.com` 2 h ago: Waiting for the schema migration". **Change schedule…** opens a form that sets a new cron expression and time zone, and keeps the payload, the calendars, the start, the end and the maximum number of occurrences ([`AddOrUpdateRecurringAsync`](scheduling.md#add-or-update)). It edits a cron schedule only: a recurring job with an interval (with or without `AfterCompletion`) shows its schedule read-only, with "Only a cron schedule can be changed here: change this one in the code or configuration that declares it, with the MCP tool schedule_job, or with AddOrUpdateRecurringAsync.", and the server refuses to change it from the dashboard with `CRN-SCHED-INVALID`, so an interval never silently becomes a cron.
- **Remove** a recurring job added at runtime. Remove asks first, in the page: **Remove for good** or **Keep it**. It needs `jobs:write` (the action `Unschedule`); the scheduler records it in the audit log as `remove-recurring`. A recurring job declared in code or configuration has no Remove button: the next start would bring it back; see [Code, configuration and runtime](scheduling.md#code-configuration-and-runtime).
- **Run now** a job with no recurring job, from its page's header: a new execution is enqueued on the job's queue, without a payload. It needs `jobs:write` (the action `Schedule`) and is recorded in the audit log as `run-now`. A job that takes a payload shows **Run now** disabled, with "This job takes a payload: open one of its executions and use Run again or Retry." on hover, and the server refuses it with the same message.
- **Why it does not run**: a job's page lists what holds it back (paused, queue paused, missed occurrence, skipped or postponed by a calendar, ended, no node with its role, a limit, not due yet), checked every second; see [Job page](#job-page) and [Why didn't a job run?](execution.md#why-didnt-a-job-run). Read-only.
- **Backfill…** a past range of a recurring job from its page: times in UTC, **Preview** says how many occurrences the range holds, and **Backfill**, disabled with "Preview the range first" until the range shown was previewed, creates the missing executions; see [Backfill a past range](scheduling.md#backfill-a-past-range).
- **Pause** or **resume** a whole queue from the [Queues page](#queues), its sheet, or its belt's label on the [factory floor](#factory-floor); see [Pause a queue](execution.md#pause-a-queue).
- **Approve or reject** an approval request: an agent's destructive call, see [MCP server](mcp.md#human-approval), or a workflow's approval step, see [Workflows](workflows.md#wait-for-human-approval). The approval list shows the pending requests, newest first, and each request has its page at `<dashboard path>/approvals/<id>`. Only a user with `approvals:decide` (without `cronlyn.AddSecurity`: a user in the role `CronlynApprover`) sees the **Approve** and **Reject** buttons, with an optional comment, and the server refuses anyone else with `CRN-APPROVAL-FORBIDDEN`.
- **Explain** a failure, from a failed or dead-lettered execution's sheet: its summary, probable cause and suggested fixes, written by the registered `IFailureExplainer` (an LLM with `Cronlyn.AI`, rules otherwise, secrets redacted); see [Failure diagnosis](mcp.md#failure-diagnosis). It changes nothing, so `jobs:read` is enough.

Every action that changes a job is recorded in the audit log with the operator's identity; see [Audit log](#audit-log).

Retry and Trigger now are the main actions of their page or panel; an action that does not apply (Retry on a running job, Cancel on a finished one, Run now on a job that takes a payload) stays visible, disabled, with the reason on hover. In a job's **Recent runs**, each execution's actions are behind its **…** button, so a list that moves every second never puts a button under the pointer by accident.

## Queues

The Queues page (`<dashboard path>/queues`) opens on the [factory floor](#factory-floor), then lists every queue the app knows, in the order workers claim from them (`IJobScheduler.GetQueuesAsync`: highest priority first), 12 rows and then **Show N more queues**. Each row says whether the queue is **Active** or **Paused**, never "Running", which is a word for executions; a paused queue reads "Paused by `alice@example.com` 2 h ago: Mail provider outage" (without the author or the reason when the pause has none). **Waiting** counts the queue's waiting (`Enqueued`) jobs, read from the storage's backlog without scanning the jobs: scheduled jobs that are not due yet are not counted. From 1 000 up it reads "1.5k waiting", with the exact value on hover (`1 500`). A queue's name opens its side sheet: its status, its priority, and a link to its runs.

With `jobs:write`, **Pause** opens a form in the row, with "Reason (optional)" (500 characters at most) and **Pause queue**: running jobs finish, nothing new is claimed. Its toast offers **Resume**. **Resume** acts at once, and its toast, "Resumed emails.", offers **Pause again**. Both are recorded in the audit log as `pause-queue` and `resume-queue`. Without `jobs:write` the buttons are hidden, and the server refuses both calls and records the refusal.

A queue an [Authorize rule](security.md#rules-for-single-jobs) hides from you is not listed. While rules for single jobs are set, the waiting counts are left out, since a count would reveal the jobs a rule hides.

## Workers

The Workers page (`<dashboard path>/workers`, in the sidebar under **Configure** after Queues, and in the command palette as "Workers") lists the processes that claim and run jobs: one row per live node, then each node lost in the last 24 hours, the window [Needs attention](#overview) uses. A node that stopped on purpose (a graceful shutdown) is not listed. Each row shows the worker's id, **Live** or **Lost**, how many jobs it runs now, and its last heartbeat ("5 s ago"; a lost worker's in the warning colour). A worker that stops sending heartbeats is marked lost and its running jobs are requeued; a lost worker that heartbeats again is live again. With no node, the page says "No worker has sent a heartbeat yet.".

A worker's id opens its sheet. A live worker's sheet shows "Live · heartbeat 5 s ago", its running count and **Running now**: up to 8 of the executions it runs, each linking to its job and to its execution, then "+N more on the Runs page." or "Nothing running on this worker.", and **All running executions**, which opens the runs filtered on Running. A lost worker's sheet says "This worker stopped sending heartbeats. Cronlyn requeued what it was running; nothing is lost."

The executions an Authorize rule hides from you are not listed, and while rules for single jobs are set the running counts are left out. Storage keeps only each node's last heartbeat, so the page shows no heartbeat history.

## Alerts

The Alerts page (`<dashboard path>/alerts`) lists the [alert](alerts.md) channels in the order they were registered, by name and type (Slack, Teams, Webhook). Webhook URLs are secrets: no URL, host or path of a channel ever reaches the page. **Alerts for** says which jobs a channel alerts: "every job (default channel)" for a channel in `DefaultChannels` (a job that names its own channels uses those instead), else the jobs that name it in `AlertChannels`, by name ("fraud-check, ledger-close"), or "No job". A job an [Authorize rule](security.md#rules-for-single-jobs) hides from you is left out.

With `jobs:write`, **Send test alert** posts a test message to the channel at once. The toast says "Test alert posted to pager."; a channel that refuses it shows its answer verbatim ("The alert channel 'pager' answered HTTP 500."). Either way it is recorded in the audit log as `send-test-alert`, with the channel's name as its target. Without `jobs:write` the button is hidden, and the server refuses the call and records the refusal. With no channel, the page shows how to add one with `AddAlerts`.

The page lists channels, not incidents: what is wrong right now ("sync-invoices is failing") shows in the Overview's **Needs attention** panel, which the page links to, with the other [health items](alerts.md#what-alerts), each with when it started and a link to the job's page.

## LLM usage

For [LLM jobs](llm-jobs.md#cost-per-execution-and-per-day), the LLM usage page (`<dashboard path>/llm`, in the sidebar under **Monitor** after Dead letters, and in the command palette as "LLM usage") shows what the calls cost. Its head says: "Estimated from the token counts providers return and the prices you configured with `ai.AddModel`. Check the provider's invoice for the real figure."

[![The LLM usage page: the spend of today and of the last days, by model, and the table of spend by job with summarize-ticket listed.](images/dashboard-llm-usage.webp)](images/dashboard-llm-usage.webp)

| Tile | Value | Caption |
| ---- | ----- | ------- |
| Spend today | Today's estimated spend (UTC day), per currency | "estimated · yesterday 0.0042 EUR" |
| Calls today | The provider calls made today, structured-output retries included | "from 7 jobs" |
| Tokens today | Input plus output tokens of today's calls | "prompt and completion" |
| Over budget | How many jobs stopped at their token budget today | "summarize-thread stopped at its token budget", linking to that job's page, or "No job hit its budget" |

- **Spend per UTC day**: a bar chart of today and the 6 days before ("Sun 29" ... "Fri 4", "Today"), one series per currency; a table hidden from sight gives screen readers the same figures.
- **By model today**: each model alias, as registered with `ai.AddModel` (after a fallback, the fallback's alias), with its share of today's spend and its estimated cost, most expensive first.
- **By job today**, most expensive first: Job (a link to its page), Model, Calls, Tokens, Est. cost, Share and Budget. Budget reads "Exceeded: 1.7k of 600 tokens" when an execution of the job stopped at its [token budget](llm-jobs.md#token-budget-per-execution) today, "Queue ai-capped: daily limit of 0.004 EUR reached" when the job's queue reached its [daily cost limit](llm-jobs.md#daily-cost-limit) today, otherwise "–". On a phone, only Job and Est. cost show.

Amounts under 1 show 4 decimals ("0.0090 EUR"), from 1 up 2 decimals ("41.20 EUR"), zero "0 EUR"; the exact amount is on hover ("0.009 EUR"). Several currencies are joined: "0.0090 EUR + 0.0021 USD", and the share bars are left out. Counts from 1 000 up read "3.9k", the exact value on hover. Calls, tokens and cost per job and model are kept for today only; the 6 days before show the day totals. Every node writes them without overwriting another's, whatever characters a job or model alias holds (`llama3:8b`). They are only shown: if storage fails to record them, the job goes on and the warning `LlmUsageNotRecorded` is logged, so a paid call is never billed twice by a retry. Before any LLM call today and any priced call in the last 7 days, the page says "No priced LLM call yet. Give a model a price with `ai.AddModel` to see estimated spend per day, per job and per model."

The page has no action, so `jobs:read` is enough. A job an [Authorize rule](security.md#rules-for-single-jobs) hides from you is left out of By job today, By model today, Calls, Tokens and Over budget; Spend today and the spend per UTC day stay the day's total.

An execution's sheet shows each attempt's model, input and output tokens and estimated cost, and their total. The Overview's "LLM spend today" tile links to this page.

The amounts are estimates, from the token counts the provider returns and the prices you configured: check your provider's invoice for the real figure.

## Your colours and theme

An application that maps the dashboard next to its own pages can show it in its own palette, and in the light or dark theme its user picked:

```csharp
app.MapCronlynDashboard(o =>
{
    o.Stylesheets.Add("/css/dashboard.css");
    o.ThemeStorageKey = "daisy-theme";
    o.ThemeMap["acme"] = CronlynDashboardTheme.Light;
    o.ThemeMap["acme-dark"] = CronlynDashboardTheme.Dark;
});
```

| Option (`CronlynDashboardOptions`, in `Cronlyn.Dashboard`) | Default | What it does |
| --- | --- | --- |
| `Path` | `/cronlyn` | The dashboard's path, as in `MapCronlynDashboard("/ops/jobs")` |
| `Stylesheets` | None | Stylesheets linked after the dashboard's own, in order |
| `ThemeStorageKey` | None | The `localStorage` key your application keeps its theme's name under |
| `ThemeMap` | `light` and `dark` | Which of your theme names are light, and which are dark |

**Colours.** A stylesheet of yours overrides the `--cr-*` tokens of [`tokens.css`](https://github.com/Atypical-Consulting/Cronlyn/blob/dev/brand/tokens.css), and every component follows. Only the tokens are supported: the dashboard's class names change without notice. With `ThemeStorageKey`, `data-theme` is always set on `<html>`, so two blocks are enough:

```css
:root[data-theme="light"] { --cr-color-primary: #6D28D9; --cr-color-primary-hover: #5B21B6; }
:root[data-theme="dark"] { --cr-color-primary: #C4B5FD; --cr-color-primary-hover: #DDD6FE; --cr-color-on-primary: #1E1B4B; }
```

Keep `:root` in the selector: `[data-theme="dark"]` alone loses to the dashboard's own rule when the system setting is dark. Without `ThemeStorageKey`, `data-theme` is missing until the operator uses the toggle, so write the selectors of `tokens.css`: `:root, [data-theme="light"]`, then `:root:not([data-theme="light"])` inside `@media (prefers-color-scheme: dark)`, then `:root[data-theme="dark"]`. An address that starts with `/` is resolved from the root of the site, and a relative one from the dashboard's path: behind a path base, `../css/dashboard.css` reaches your application's `css` folder. Your application serves the file.

**Theme.** The dashboard reads the key before the first paint, on a first visit too. A name that is not in `ThemeMap`, such as `system` or a theme you removed, follows the system setting, and so does a browser with nothing stored. The key above is the one [DaisyBlazor](https://www.nuget.org/packages/DaisyBlazor.Components) uses by default; the value must be the plain name of the theme. `localStorage` belongs to an origin: the dashboard cannot read the key of an application on another host or port.

With `ThemeStorageKey` set, your application owns the theme. The dashboard has no toggle, ignores a choice its toggle kept before, and never writes your key. An open page follows a theme picked in another tab.

## Hosting

The dashboard runs on Blazor Server, which is not compatible with NativeAOT. It serves Blazor's script and its stylesheet below its own path, from the app's static web assets: host it in a project that uses the `Microsoft.NET.Sdk.Web` SDK. If that project has no `.razor` file of its own, add `<RequiresAspNetWebAssets>true</RequiresAspNetWebAssets>` to its `PropertyGroup`, or Blazor's script is not part of the app and the dashboard never becomes interactive. ASP.NET Core serves static web assets from the build output only in the `Development` environment, and from the published output otherwise: a `dotnet run` in `Production` gets a dashboard without its stylesheet that never becomes interactive. To use it with an AOT app, host the dashboard in a separate, non-AOT app that points at the same storage.

The dashboard's stylesheet (its components come from [DaisyBlazor](https://www.nuget.org/packages/DaisyBlazor.Components), on daisyUI with a theme generated from the brand colours) is compiled into the package: a host app needs no Tailwind and no Node. Building `Cronlyn.Dashboard` from source downloads the Tailwind CLI once, checks it against the SHA-256 of the official release before running it, and fails the build on a mismatch; a binary of your own set with `DaisyBlazorTailwindPath` is used unchecked.

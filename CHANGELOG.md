# Changelog

## [0.2.0](https://github.com/Atypical-Consulting/Cronlyn/compare/v0.1.0...v0.2.0) (2026-12-05)


### ⚠ BREAKING CHANGES

* **core:** several recurring jobs per job, schedule kinds, calendars and overlap policies ([#23](https://github.com/Atypical-Consulting/Cronlyn/issues/23))
* **mcp:** schedule recurring jobs with a schedule and a recurring job name, and add list_recurring_jobs and remove_recurring_job
* **core:** ScheduleRecurringAsync and UpdateRecurringAsync are removed (use AddOrUpdateRecurringAsync); RecurringJob loses Cron, TimeZone, CodeCron and CodeTimeZone (use Schedule); the recurring parameters are renamed recurringJobName; DiagnosisCheck.Holiday becomes CalendarSkipped; MCP schedule_job takes schedule and recurringJobName instead of cron and timeZone, and get_job returns schedule; startup no longer removes recurring jobs created at runtime; the next EF Core migration adds the recurring job columns and indexes and the jobs Overlap column, and locks.Name grows to 250 characters.
* **core:** add pending job updates, waits, health, pause reasons, delegate jobs and queues per node
* **dashboard:** PauseRecurringAsync and PauseQueueAsync take an optional reason before the cancellation token; QueueStatus gains PauseReason, PausedBy and PausedAt; EF Core apps need a migration for the new columns.
* **core:** the storage layer (IJobStorage and its records), the job registry and the DI plumbing are internal; the dashboard components moved to Cronlyn.Dashboard.Internal.
* **core:** CRN-MCP-* codes are renamed CRN-FORBIDDEN, CRN-RATE-LIMITED, CRN-APPROVAL-INVALID and CRN-JOB-NOT-EXPOSED; input errors throw CronlynException instead of ArgumentException or InvalidOperationException.
* **core:** AddCronlynDashboard() becomes cronlyn.AddDashboard(), Security(...) becomes AddSecurity(...), MCP options move into AddSecurity and AddMcp; Map* methods take a path parameter.
* **core:** CancelAsync returns CancelResult, RetryAsync returns bool, DiagnoseAsync(JobId) returns null for an unknown job.
* **core:** RetryFilter is replaced by JobFilter, GetExecutionsAsync by the paged QueryJobsAsync, and bulk calls page with a cursor.
* **core:** Debounce = true without IdempotencyKey throws instead of being ignored.
* **core:** fluent JobBuilder options are generic extension methods (binary break).

### Features

* **api:** add the Cronlyn.Api HTTP API, the UseApi remote client and operations tools ([#22](https://github.com/Atypical-Consulting/Cronlyn/issues/22)) ([3826738](https://github.com/Atypical-Consulting/Cronlyn/commit/382673845782d0db6a2f508593a08fbbc33cec90))
* **api:** filter and schedule jobs by tag, and return run reports from get_job ([3826738](https://github.com/Atypical-Consulting/Cronlyn/commit/382673845782d0db6a2f508593a08fbbc33cec90))
* **api:** manage recurring jobs over the http api and the remote client ([7b2eecc](https://github.com/Atypical-Consulting/Cronlyn/commit/7b2eecc8131384538a007e0517c0f319e646532a))
* **core:** add alerts to Slack, Microsoft Teams and signed webhooks for failing, slow, missed-deadline and no-recent-success jobs, deduplicated across nodes ([9755e86](https://github.com/Atypical-Consulting/Cronlyn/commit/9755e8675dd45a8fc4d8f7be587ac672a21ef5e6))
* **core:** add enqueue filters, job events, tags, run reports and alerts ([#19](https://github.com/Atypical-Consulting/Cronlyn/issues/19)) ([9755e86](https://github.com/Atypical-Consulting/Cronlyn/commit/9755e8675dd45a8fc4d8f7be587ac672a21ef5e6))
* **core:** add pending job updates, waits, health, pause reasons, delegate jobs and queues per node ([3826738](https://github.com/Atypical-Consulting/Cronlyn/commit/382673845782d0db6a2f508593a08fbbc33cec90))
* **core:** add run reports (JobContext.Summary and SetMetric), saved with the attempt and redacted ([9755e86](https://github.com/Atypical-Consulting/Cronlyn/commit/9755e8675dd45a8fc4d8f7be587ac672a21ef5e6))
* **core:** add start delay, running, misfired, oldest due age, storage duration and alert metrics, and storage spans ([9755e86](https://github.com/Atypical-Consulting/Cronlyn/commit/9755e8675dd45a8fc4d8f7be587ac672a21ef5e6))
* **core:** give every remote and input error a code of CronlynErrorCodes ([0469679](https://github.com/Atypical-Consulting/Cronlyn/commit/046967972db216c073e6aa197765bcfc4754b3de))
* **core:** keep the payload type through fluent job options ([0469679](https://github.com/Atypical-Consulting/Cronlyn/commit/046967972db216c073e6aa197765bcfc4754b3de))
* **core:** query and change jobs in bulk with JobFilter ([0469679](https://github.com/Atypical-Consulting/Cronlyn/commit/046967972db216c073e6aa197765bcfc4754b3de))
* **core:** register features with Add* and set agent policies in AddSecurity ([0469679](https://github.com/Atypical-Consulting/Cronlyn/commit/046967972db216c073e6aa197765bcfc4754b3de))
* **core:** report failing, slow and late jobs in the scheduler health ([3826738](https://github.com/Atypical-Consulting/Cronlyn/commit/382673845782d0db6a2f508593a08fbbc33cec90))
* **core:** reshape the public API for 0.2.0 ([#16](https://github.com/Atypical-Consulting/Cronlyn/issues/16)) ([0469679](https://github.com/Atypical-Consulting/Cronlyn/commit/046967972db216c073e6aa197765bcfc4754b3de))
* **core:** return what CancelAsync, RetryAsync and DiagnoseAsync did ([0469679](https://github.com/Atypical-Consulting/Cronlyn/commit/046967972db216c073e6aa197765bcfc4754b3de))
* **core:** several recurring jobs per job, schedule kinds, calendars and overlap policies ([#23](https://github.com/Atypical-Consulting/Cronlyn/issues/23)) ([7b2eecc](https://github.com/Atypical-Consulting/Cronlyn/commit/7b2eecc8131384538a007e0517c0f319e646532a))
* **core:** ship every package for .NET 10 as well as .NET 11 ([#13](https://github.com/Atypical-Consulting/Cronlyn/issues/13)) ([03b7d5e](https://github.com/Atypical-Consulting/Cronlyn/commit/03b7d5e18a31013a2279d82d43e246eb60030e52))
* **dashboard:** add needs attention, pause reasons and run again ([3826738](https://github.com/Atypical-Consulting/Cronlyn/commit/382673845782d0db6a2f508593a08fbbc33cec90))
* **dashboard:** search by tag, show run reports, health and alert panels, and send a test alert ([9755e86](https://github.com/Atypical-Consulting/Cronlyn/commit/9755e8675dd45a8fc4d8f7be587ac672a21ef5e6))
* **dashboard:** show and manage several recurring jobs per job ([7b2eecc](https://github.com/Atypical-Consulting/Cronlyn/commit/7b2eecc8131384538a007e0517c0f319e646532a))
* **efcore:** register the application's DbContext with AddDbContextPool ([#18](https://github.com/Atypical-Consulting/Cronlyn/issues/18)) ([fe8e86e](https://github.com/Atypical-Consulting/Cronlyn/commit/fe8e86ee5b2070bbdef759153ca4ea1a31a74ec8))
* **efcore:** store several recurring jobs per job with claims, calendars and overlap policies ([7b2eecc](https://github.com/Atypical-Consulting/Cronlyn/commit/7b2eecc8131384538a007e0517c0f319e646532a))
* **efcore:** store tags in a job_tags table, with a binary collation on SQL Server and MySQL so tags that differ only by case stay different ([9755e86](https://github.com/Atypical-Consulting/Cronlyn/commit/9755e8675dd45a8fc4d8f7be587ac672a21ef5e6))
* **generators:** check H, L, W and # cron forms, RecurringSchedule crons and recurring payloads ([7b2eecc](https://github.com/Atypical-Consulting/Cronlyn/commit/7b2eecc8131384538a007e0517c0f319e646532a))
* **mcp:** add update, trigger, cancel, job type, queue, node and health tools ([3826738](https://github.com/Atypical-Consulting/Cronlyn/commit/382673845782d0db6a2f508593a08fbbc33cec90))
* **mcp:** filter and schedule jobs by tag, and return run reports from get_job ([9755e86](https://github.com/Atypical-Consulting/Cronlyn/commit/9755e8675dd45a8fc4d8f7be587ac672a21ef5e6))
* **mcp:** schedule recurring jobs with a schedule and a recurring job name, and add list_recurring_jobs and remove_recurring_job ([7b2eecc](https://github.com/Atypical-Consulting/Cronlyn/commit/7b2eecc8131384538a007e0517c0f319e646532a))
* **redis:** store several recurring jobs per job with claims and overlap policies ([7b2eecc](https://github.com/Atypical-Consulting/Cronlyn/commit/7b2eecc8131384538a007e0517c0f319e646532a))
* **redis:** store tags in one sorted set per tag pair ([9755e86](https://github.com/Atypical-Consulting/Cronlyn/commit/9755e8675dd45a8fc4d8f7be587ac672a21ef5e6))
* **templates:** register the worker's DbContext with AddDbContextPool ([fe8e86e](https://github.com/Atypical-Consulting/Cronlyn/commit/fe8e86ee5b2070bbdef759153ca4ea1a31a74ec8))


### Bug Fixes

* **core:** arm the outcome retry before logging OutcomeNotRecorded so a node never misses it ([9755e86](https://github.com/Atypical-Consulting/Cronlyn/commit/9755e8675dd45a8fc4d8f7be587ac672a21ef5e6))
* **core:** judge job health on every recurring job of a job type ([7b2eecc](https://github.com/Atypical-Consulting/Cronlyn/commit/7b2eecc8131384538a007e0517c0f319e646532a))
* **core:** leave NotDueYet out of the diagnosis of a postponed execution ([7b2eecc](https://github.com/Atypical-Consulting/Cronlyn/commit/7b2eecc8131384538a007e0517c0f319e646532a))
* **core:** refuse Debounce without an idempotency key ([0469679](https://github.com/Atypical-Consulting/Cronlyn/commit/046967972db216c073e6aa197765bcfc4754b3de))
* **dashboard:** never turn an interval schedule into a cron ([7b2eecc](https://github.com/Atypical-Consulting/Cronlyn/commit/7b2eecc8131384538a007e0517c0f319e646532a))
* **dashboard:** render the dashboard's own reconnect dialog ([#24](https://github.com/Atypical-Consulting/Cronlyn/issues/24)) ([ea86b2c](https://github.com/Atypical-Consulting/Cronlyn/commit/ea86b2c7d7e8cc947ab3376e5564703a4d987cb3))
* **dashboard:** stop the top bar saying live while disconnected ([ea86b2c](https://github.com/Atypical-Consulting/Cronlyn/commit/ea86b2c7d7e8cc947ab3376e5564703a4d987cb3))
* **mcp:** let every tool that changes something require approval ([0469679](https://github.com/Atypical-Consulting/Cronlyn/commit/046967972db216c073e6aa197765bcfc4754b3de))
* **redis:** track the waiting jobs 0.1 wrote so CancelPrevious cancels them ([7b2eecc](https://github.com/Atypical-Consulting/Cronlyn/commit/7b2eecc8131384538a007e0517c0f319e646532a))


### Performance Improvements

* **core:** read the paused queues once per poll, not at every cycle ([1847093](https://github.com/Atypical-Consulting/Cronlyn/commit/18470939c8853349ebb23451688670f154609eb0))
* **core:** stop allocating a closure per candidate in the in-memory claim ([#29](https://github.com/Atypical-Consulting/Cronlyn/issues/29)) ([d9a42b2](https://github.com/Atypical-Consulting/Cronlyn/commit/d9a42b2241d23ef3d0517584ee1dbec768db0934))
* **core:** wake a node to a claim alone after an enqueue ([1847093](https://github.com/Atypical-Consulting/Cronlyn/commit/18470939c8853349ebb23451688670f154609eb0))
* **efcore:** claim the locked jobs and insert their attempts in one command ([1847093](https://github.com/Atypical-Consulting/Cronlyn/commit/18470939c8853349ebb23451688670f154609eb0))
* **efcore:** enqueue a job without keys or tenant outside a transaction ([1847093](https://github.com/Atypical-Consulting/Cronlyn/commit/18470939c8853349ebb23451688670f154609eb0))
* **efcore:** read a queue's tenants only when its claim finds nothing ([1847093](https://github.com/Atypical-Consulting/Cronlyn/commit/18470939c8853349ebb23451688670f154609eb0))
* **efcore:** read claim candidates in one statement, every tenant at once ([1847093](https://github.com/Atypical-Consulting/Cronlyn/commit/18470939c8853349ebb23451688670f154609eb0))
* **efcore:** read table and column names from the model once per model ([1847093](https://github.com/Atypical-Consulting/Cronlyn/commit/18470939c8853349ebb23451688670f154609eb0))
* speed up the claim, enqueue and wake-up paths ([#17](https://github.com/Atypical-Consulting/Cronlyn/issues/17)) ([1847093](https://github.com/Atypical-Consulting/Cronlyn/commit/18470939c8853349ebb23451688670f154609eb0))

## [0.1.0](https://github.com/Atypical-Consulting/Cronlyn/compare/v0.1.0-preview.0...v0.1.0) (2026-12-05)


### ⚠ BREAKING CHANGES

* **core:** CronlynAIExtensions.RateLimitKey and CronlynAIExtensions.Keys.RateLimitKey are removed from Cronlyn.AI. Calls to job.RateLimitKey(...) still compile: they now bind to JobBuilder<TPayload>.
* **core:** IJobStorage gains approval queries and cost reservation members; EF Core apps need a migration for the approvals table.
* **core:** IJobStorage has four new members that custom storages must implement, and EF Core apps need a migration for the approvals table. Approval requests created by earlier previews are not carried over.
* **core:** AdminPolicy, ViewerPolicy, GrantWrite, GrantDelete and ApproverRole are replaced by cronlyn.Security (see docs/security.md).
* **core:** CronlynDashboardOptions.AdminPolicy and ViewerPolicy, the MapCronlynDashboard configure overload, CronlynMcpOptions.GrantWrite, GrantDelete and ApproverRole, McpPermissions, ApprovalRequest.ApproverRole, NewApprovalRequest.ApproverRole and the approverRole parameter of WaitForApprovalAsync are removed. Map roles, scopes or claims to permissions with cronlyn.Security(...); see "Migrating from earlier previews" in docs/security.md.

### Features

* **ai:** record the estimated cost of each llm attempt and the daily spend ([6b640db](https://github.com/Atypical-Consulting/Cronlyn/commit/6b640dbc1e2af7eb2d899ad3410f4e3184be7272))
* **aspire:** add the Cronlyn.Aspire.Hosting package ([7c3cfae](https://github.com/Atypical-Consulting/Cronlyn/commit/7c3cfaeb78eee158b8229a0617a8a45726fdd3fd))
* **core:** answer why a job did not run ([e18bc7d](https://github.com/Atypical-Consulting/Cronlyn/commit/e18bc7de824b578cf6c3ec95cb438e14a536cbfc))
* **core:** backfill a past range of a recurring job ([46ee74b](https://github.com/Atypical-Consulting/Cronlyn/commit/46ee74b5c15afd370a3f71bdc3e077f45cf0e495))
* **core:** debounce enqueues on an idempotency key ([ba6573e](https://github.com/Atypical-Consulting/Cronlyn/commit/ba6573ee5692c65c64c6374b9a72ae6e0f8591f6))
* **core:** hide job payloads from users without jobs:write ([6b83e38](https://github.com/Atypical-Consulting/Cronlyn/commit/6b83e38f75b56a8077218941e0037e29b0f97853))
* **core:** merge rate limits, queue pause, debounce, diagnosis, payload hiding, MCP cap, holidays and backfill ([9ed339b](https://github.com/Atypical-Consulting/Cronlyn/commit/9ed339b4275606bd66e97adbbe476ffb53b6373f))
* **core:** merge security hardening, paged approvals and atomic cost reservation ([a7a0123](https://github.com/Atypical-Consulting/Cronlyn/commit/a7a0123e749bb751031ca71e0fd42ed0f9bfcf3e))
* **core:** merge unified permissions for the dashboard and MCP ([35fe58f](https://github.com/Atypical-Consulting/Cronlyn/commit/35fe58ff9a988ac19f501ca9a7c0d1a40d94253e))
* **core:** pause and resume a whole queue ([ba4c2cd](https://github.com/Atypical-Consulting/Cronlyn/commit/ba4c2cdff9c9bb795a05bee1fa95ae7f73bf12a8))
* **core:** rate limit any job per time window, optionally per key ([23c0b32](https://github.com/Atypical-Consulting/Cronlyn/commit/23c0b323ad99dddac8c8caff2cc09ecc00d096a4))
* **core:** share the workers of a queue round-robin between tenants ([92ce9fe](https://github.com/Atypical-Consulting/Cronlyn/commit/92ce9fe3eef02ecb986d4587a8c2633ae290f5cb))
* **core:** skip recurring jobs on holiday dates and shared calendars ([78c318e](https://github.com/Atypical-Consulting/Cronlyn/commit/78c318ee1e98acb7411c18e55c96f1e5babb4e6e))
* **core:** store approvals in storage, enforce four-eyes and redact exceptions ([78d0f7f](https://github.com/Atypical-Consulting/Cronlyn/commit/78d0f7f3707340721b069dd35e70fc808b98849a))
* **core:** store fan-out branches atomically and cancel a whole fan-out ([51d4fcc](https://github.com/Atypical-Consulting/Cronlyn/commit/51d4fccd69135bf60b8135f4694a384f22df5be3))
* **core:** unify dashboard and MCP permissions ([a4ecbf5](https://github.com/Atypical-Consulting/Cronlyn/commit/a4ecbf5f8bce0568798d999d6de31be2a69d1556))
* **dashboard:** apply the brand and rework every page (wip) ([792b9bf](https://github.com/Atypical-Consulting/Cronlyn/commit/792b9bf7dfffab9369ba8fd34a74947d34d6ef47))
* **dashboard:** finish the brand redesign of every page ([d485131](https://github.com/Atypical-Consulting/Cronlyn/commit/d4851317a7db71f168c84ed4a75c6bcf9ba1af29))
* **dashboard:** merge the impeccable redesign, dark mode and LLM cost ([4b7ef30](https://github.com/Atypical-Consulting/Cronlyn/commit/4b7ef30111aa74ace9b0a8e12e4a77da99250a9f))
* **demo:** add a container image, a compose file and a dev container ([02eaca6](https://github.com/Atypical-Consulting/Cronlyn/commit/02eaca657928d992744d34e1a4dd6c338d68af8d))
* **demo:** add an opt-in switch that trusts non-local visitors ([e029daa](https://github.com/Atypical-Consulting/Cronlyn/commit/e029daad22760ebabc62fda05bbb813badcb929c))
* **demo:** merge the container image, compose file and dev container ([843deec](https://github.com/Atypical-Consulting/Cronlyn/commit/843deecc16da4950993f8beb3a49bb154c2b6c32))
* **mcp:** cap the changes each caller makes per minute ([1cc6623](https://github.com/Atypical-Consulting/Cronlyn/commit/1cc66230ea217c0ff3ca89d88b7ddebfa0734a9f))
* merge Redis Cluster, Aspire hosting, atomic batches, workflow versions and tenant fairness ([2cb9a49](https://github.com/Atypical-Consulting/Cronlyn/commit/2cb9a49efdc779585ec2a5dc4f96ab5f1b78e7b0))
* **redis:** support Redis Cluster, Sentinel and TLS ([e7e4476](https://github.com/Atypical-Consulting/Cronlyn/commit/e7e44768830dca62f4c2524a238bc5cdeb0d1774))
* **site:** follow the system theme on the landing and fit its demos on phones ([7c9387c](https://github.com/Atypical-Consulting/Cronlyn/commit/7c9387c42c150360d3108815521a5fd9f7a8c093))
* **site:** merge the impeccable pass on the marketing site ([e760162](https://github.com/Atypical-Consulting/Cronlyn/commit/e760162256bc7fe15a174e9f8cb247ccc66476c7))
* **site:** redesign the compare matrix, docs navigation and benchmarks ([508dba8](https://github.com/Atypical-Consulting/Cronlyn/commit/508dba87e929b6de6967f4c05c9325bf8022568d))
* **workflows:** version durable workflows ([871c7b1](https://github.com/Atypical-Consulting/Cronlyn/commit/871c7b18e30c9224de4820d634209e24890973c1))


### Bug Fixes

* **ai:** reserve the llm cost atomically and submit one batch per window ([fc22691](https://github.com/Atypical-Consulting/Cronlyn/commit/fc22691ef952c5cef7b23efaee14f6d3915de0fd))
* **ai:** wait at least 1 second after a 429 whose retry-after has elapsed ([c220ae8](https://github.com/Atypical-Consulting/Cronlyn/commit/c220ae888563d3da08abd8e7bc967017b309484e))
* **core:** cancel a fan-out's waiting branches before its running ones ([3b991e3](https://github.com/Atypical-Consulting/Cronlyn/commit/3b991e39751a7e1288ef82bcfe12bb1022dff3c8))
* **core:** keep WaitUntilIdleAsync waiting when a job finishes during its cycle ([e8c6044](https://github.com/Atypical-Consulting/Cronlyn/commit/e8c6044d61aab0d9bbffe6a12d51e6d8e5d87d47))
* **core:** merge security review fixes ([c91acbb](https://github.com/Atypical-Consulting/Cronlyn/commit/c91acbbadb2feb3a868a55f2e9e83525e073befc))
* **core:** merge the WaitUntilIdleAsync early-return fix and deterministic scheduler tests ([fbf8597](https://github.com/Atypical-Consulting/Cronlyn/commit/fbf859767458257694d3c86d7dfe98f8f67ba945))
* **core:** redact json, url, jwt, cloud and cronlyn secrets and explained attempts ([6854bb9](https://github.com/Atypical-Consulting/Cronlyn/commit/6854bb9b925ca852598566b5d7ad8a47361a1891))
* **core:** register a node before its start returns ([7672627](https://github.com/Atypical-Consulting/Cronlyn/commit/767262746acc0717fa8668617f291ac1e096e31e))
* **core:** specify which job deduplicates and which node a released job keeps ([eae45ee](https://github.com/Atypical-Consulting/Cronlyn/commit/eae45ee9680e9f66ce69412479635fcbf8f240cc))
* **dashboard:** apply authorize rules to the audit page and retry-all count, harden local-only ([2d4a616](https://github.com/Atypical-Consulting/Cronlyn/commit/2d4a61665ac0c15beef9da84e43bff859c01444d))
* **dashboard:** draw select arrows at the inputs' inset instead of the right edge ([7d9f4b5](https://github.com/Atypical-Consulting/Cronlyn/commit/7d9f4b578482da61f1ccb8d630d6e0b91c3e12ad))
* **dashboard:** lay queue controls on one line and keep spaces in labels ([9f9dcc3](https://github.com/Atypical-Consulting/Cronlyn/commit/9f9dcc3180b494ac01cd937a09e645c822ae3c33))
* **dashboard:** revalidate circuit users and batch audit lookups ([d53948c](https://github.com/Atypical-Consulting/Cronlyn/commit/d53948c6c827ad1283dac37f5d9c275175209bc5))
* **demo:** merge the demo migration to cronlyn.Security ([cdb2775](https://github.com/Atypical-Consulting/Cronlyn/commit/cdb27751571768e4d93dae55321a9bd96122dcd1))
* **demo:** migrate to cronlyn.Security ([2b81ad5](https://github.com/Atypical-Consulting/Cronlyn/commit/2b81ad56ce509ed6090505391c1a64fad769ce87))
* **mcp:** accept api keys only on the mcp endpoint and make approvals single-use ([d0e1e53](https://github.com/Atypical-Consulting/Cronlyn/commit/d0e1e538e6567a19e5fd721a65e7339140f542b3))
* **mcp:** bind an approval to the exact call and page approvals and replays ([1cd8efb](https://github.com/Atypical-Consulting/Cronlyn/commit/1cd8efb45d8fb274b90a6d59d4bc0fc8a70bb829))
* **site:** escape an apostrophe that broke the landing script ([159b9c0](https://github.com/Atypical-Consulting/Cronlyn/commit/159b9c0cf88437f35fd5872a9191ee083180205d))
* **site:** give the architecture render a favicon and wrap the MCP snippet ([2118cfd](https://github.com/Atypical-Consulting/Cronlyn/commit/2118cfd2d706ca75d53a23d0a72cb98022e04a74))
* **site:** keep ligatures off in docs code blocks ([68c7f68](https://github.com/Atypical-Consulting/Cronlyn/commit/68c7f6805a1e22289ac6a82422d8093e39afa738))


### Performance Improvements

* **core:** claim as many jobs as there are free workers in one call ([77f5d74](https://github.com/Atypical-Consulting/Cronlyn/commit/77f5d74268377bd745f3f8339728ee0dbdda78d2))
* **core:** use the regex source generator for every constant pattern ([d0c7972](https://github.com/Atypical-Consulting/Cronlyn/commit/d0c79725568156f5b3b78207617882886dcc05b3))
* **efcore:** claim due jobs in batches with skip-locked reads ([32237e3](https://github.com/Atypical-Consulting/Cronlyn/commit/32237e36a7f51d4a75b37044a61a8ab139f66af2))
* merge batch claiming, skip-locked claims and per-job limit locks ([be47d76](https://github.com/Atypical-Consulting/Cronlyn/commit/be47d767d0b447c3277b708c87de76f232c37f98))
* **redis:** claim in batches and hold key-blocked jobs aside ([3b5437f](https://github.com/Atypical-Consulting/Cronlyn/commit/3b5437f9b1d7fe462b79e5f5e661e96e29b2a86b))
* **workflows:** back off fan-in rechecks ([18f791e](https://github.com/Atypical-Consulting/Cronlyn/commit/18f791ead9e417305b22f911e8959a587ef9317b))

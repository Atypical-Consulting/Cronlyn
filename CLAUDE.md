# Cronlyn

BDD first: a behaviour is specified in Gherkin before any code is written for it.

## Sources of truth

1. `tests/Cronlyn.Specs/Features/*.feature` are the specification. Edit them directly; nothing generates them.
2. `docs/*.md` is the product documentation, written before the code. It designs the public API the features exercise.
3. `docs/architecture/cronlyn.architecture.json` is the architecture (Archify candidate); `docs/architecture/cronlyn.html` is its rendering.

When they disagree, the `.feature` file wins, then the docs, then the architecture.

## Keep specs, docs and architecture in sync

There is no generator between them: every change updates all three by hand, in the same change. A change is not done while one of them is stale.

- **A behaviour changes** (scenario added, changed or removed): update the docs page that describes it.
- **A code, analyzer, default, telemetry name or package changes**: also update `docs/reference.md`.
- **A docs page is added, renamed or removed**: also update `docs/llms.txt` and the table in `docs/index.md`.
- **A package, component, endpoint, storage, external system or trust boundary changes**: update `docs/architecture/cronlyn.architecture.json`, then re-render it with Archify:
  `node ~/.claude/skills/archify/bin/archify.mjs finalize architecture docs/architecture/cronlyn.architecture.json docs/architecture/cronlyn.html --quality showcase --json`
- **A docs change that has no scenario yet** (new behaviour, new error code, new default): write the scenario first, or the docs are describing untested behaviour.

Before calling a change done:

1. `dotnet test` builds, so every `.feature` file still parses.
2. Every link between docs pages resolves, and `docs/llms.txt` lists every `docs/*.md` page.
3. Archify `finalize` passes, if the architecture changed.

## Issues

BDD first starts at the issue. A feature issue, whether filed by hand or by `create-issue` (or `--seed`), carries in its **Scenario** section the complete feature file it will be built from, never a summary of it. See #26 and #35.

- The whole `tests/Cronlyn.Specs/Features/<Name>.feature` file, verbatim, in a `gherkin` fence. It has its tag (`@v1`, `@v2`, `@ai`, …), the `As a / I want / So that` header, and a comment saying what the scenarios run against (fakes, `FakeTimeProvider`, real processes or folders).
- At least one scenario per acceptance criterion, with startup refusals, error codes and security rules (secrets never stored, inputs that are refused) as scenarios of their own. Each step states the exact values a test will assert.
- Each child of a decomposed issue carries its own feature file, with one file per child, so the children can land in any order.
- The implementation plan copies that file into the repository and runs it red in a task of its own, before any task that writes code.

## Commits

Commit messages follow [Conventional Commits](https://www.conventionalcommits.org): `type(scope): summary`, imperative, lower case, no final period. release-please reads them to choose the next version and write `CHANGELOG.md`.

- Types: `feat` (new behaviour, minor bump), `fix` (bug fix, patch bump), `perf`, `refactor`, `test`, `docs`, `build`, `ci`, `chore`.
- Scopes are the package or area: `core`, `generators`, `efcore`, `redis`, `aspire`, `dashboard`, `ai`, `mcp`, `workflows`, `scripts`, `templates`, `specs`, `benchmarks`, `docs`, `brand`, `site`, `demo`.
- A breaking change to the public API adds `!` after the type (`feat(core)!: ...`) and a `BREAKING CHANGE:` footer.
- Example: `feat(mcp): add dry runs to schedule_job`.

## Writing code

- All time goes through `TimeProvider`. Tests use `FakeTimeProvider`; no real waits outside `tests/Cronlyn.E2E`, `tests/Cronlyn.Chaos` and `tests/Cronlyn.Chaos.Http`.
- The `Cronlyn` package stays NativeAOT and trim compatible: no reflection-based discovery, System.Text.Json source generation for payloads.
- Warnings are errors in `src/`.
- Every new public member goes into its project's `PublicAPI.Unshipped.txt` (PublicApiAnalyzers).
- Regular expressions use the source generator (`[GeneratedRegex]` on a `static partial` method or property) whenever the pattern is a constant; `SYSLIB1045` is an error. A runtime `Regex` is only for patterns that come from the user (e.g. `CronlynBuilder.Redaction`).
- `Directory.Build.props` and `Directory.Packages.props` exist only at the root (ADR 0042): settings for `src/` alone are conditioned on `CronlynIsSourceProject`. Package versions live only in `Directory.Packages.props`. Do not add a package for what a few lines do.
- Linting:
  - C#: `.editorconfig` holds the style and analyzer rules (every .NET analyzer, Meziantou, VS Threading), enforced by the build in every project; `dotnet format` fixes, `dotnet format --verify-no-changes` checks.
  - Markdown, Gherkin, JS and CSS: `npm ci && npm run lint` at the root (`lint:md`, `lint:gherkin`, `lint:js`, `lint:css`).
  - A suppression carries its justification: a commented severity in `.editorconfig`, or `[SuppressMessage(..., Justification = "...")]` on the member, or the reason on the line above a `#pragma warning disable`.

## Writing tests

- Assertions use [Shouldly](https://github.com/shouldly/shouldly) (`value.ShouldBe(expected)`, `action.ShouldThrow<T>()`, `items.ShouldContain(...)`), never xUnit's `Assert.*`. Shouldly's messages name the expression that failed, which makes a red scenario readable without a debugger.
- `Xunit.Assert` is banned in every test project (BannedApiAnalyzers, `tests/BannedSymbols.txt`): a test skipped at run time throws `SkipException.ForSkip(reason)`.
- Assert the exact value a scenario states (`ShouldBe(5)`, not `ShouldBeGreaterThan(0)`), and every item it lists.
- Never assume the order of items created at the same instant: under `FakeTimeProvider` their timestamps tie and the storage order is arbitrary.
- A bug fixed in `src/` comes with the test that proves it.
- Live LLM tests use synthetic prompts. No API key or secret is ever committed.

## Running the specs

- `dotnet run build.cs` lists the build's targets (Isotope, `build.cs`), `dotnet run build.cs -- test` runs one; CI and the release run the same targets. Run one at a time: targets named together run in parallel over the same `obj/`. A build step changes in `build.cs`, never in a workflow.
- `dotnet test -- --filter-not-trait "Category=v2"`: the v1 scope (the MVP).
- `dotnet test -- --filter-not-trait "Category=v2" --filter-not-trait "Category=infra"`: v1 without the scenarios that need Docker (real PostgreSQL, SQL Server, MySQL, Redis).
- `dotnet test`: everything, v2 included, plus `tests/Cronlyn.Storage.Tests` (the `IJobStorage` contract suite run against every provider; its Docker tests carry the `infra` trait too).
- `tests/Cronlyn.E2E` (trait `slow`) packs the src projects, creates an app with `dotnet new cronlyn-worker`, runs it with `dotnet run` and drives it with Playwright on the installed Google Chrome and the official MCP C# client (plus the MCP Inspector CLI through `npx`, skipped without it). It needs network access (NuGet, npm) and takes a few minutes. Add `--filter-not-trait "Category=slow"` to leave it out.
- Trait `live`: smoke tests against a real LLM through any OpenAI-compatible endpoint; they skip unless `CRONLYN_LIVE_LLM_ENDPOINT` and `CRONLYN_LIVE_LLM_MODEL` are set (`CRONLYN_LIVE_LLM_KEY` if the provider needs one). With Ollama: `CRONLYN_LIVE_LLM_ENDPOINT=http://localhost:11434/v1 CRONLYN_LIVE_LLM_MODEL=qwen2.5:1.5b dotnet test --project tests/Cronlyn.E2E -- --filter-trait "Category=live"`. Their prompts are synthetic.
- `dotnet test -- --filter-not-trait "Category=slow"`: everything but `tests/Cronlyn.Chaos`, the real-time chaos suite (several worker processes per storage, SIGKILL, SIGTERM, Toxiproxy network faults; Docker, about 3 minutes per provider). Its tests carry both `infra` and `slow`, so the `infra` filter above skips them too.
- `dotnet test --project tests/Cronlyn.Chaos`: only the chaos suite. Set `CRONLYN_CHAOS_PROVIDERS=PostgreSQL,Redis` to run it on some providers only; measurements are appended to `$TMPDIR/cronlyn-chaos-results.txt`.
- `tests/Cronlyn.Chaos.Http` (traits `slow` and `devproxy`): HTTP chaos on the LLM provider path. LLM jobs call fake OpenAI-compatible hosts (`*.llm.test`) with the real OpenAI SDK through [Dev Proxy](https://aka.ms/devproxy), which mocks the chat completions and injects 429 + `Retry-After`, 5xx, latency and malformed bodies (`tests/Cronlyn.Chaos.Http/devproxy/`). No provider, no key, no Docker; under a minute. Plain HTTP on loopback only: Dev Proxy is never the system proxy and never installs or trusts its certificate. Every test skips unless `devproxy` is on PATH (macOS: `brew tap dotnet/dev-proxy && brew install dev-proxy`). Run it alone with `dotnet test --project tests/Cronlyn.Chaos.Http`; leave it out with `--filter-not-trait "Category=devproxy"` (or the `slow` filter).
- `benchmarks/Cronlyn.Benchmarks` (BenchmarkDotNet micro-benchmarks and a multi-node load harness) is built by `dotnet test` but never run; see `benchmarks/README.md`.
- Gherkin tags become xUnit `Category` traits (`v1`, `v2`, `ai`, `infra`, and `slow` for the chaos suite). A scenario tag overrides its feature's tag.
- A scenario with no step definitions fails, by design: red until implemented.
- Every package targets `net10.0` and `net11.0`; test projects run on `net11.0`. Add `-p:CronlynTargetFramework=net10.0` to run `tests/Cronlyn.Tests` or `tests/Cronlyn.Specs` on .NET 10 (needs the .NET 10 runtime), as the CI job `net10` does.
- `dotnet test --project tests/Cronlyn.Tests`: fast unit tests, no Docker, a few seconds. They back the mutation score; add one here when a mutant survives or a property finds a counterexample, not a scenario step.
- `dotnet run --project tests/Cronlyn.Properties`: the property-based tests (CsCheck), on demand only; `dotnet test` and CI skip them. Add `-class Cronlyn.Properties.StorageModelProperties` for one class, `CsCheck_Seed=<seed>` to replay a failure.
- Mutation testing (Stryker.NET) is local only, never in CI: from `src/Cronlyn`, `dotnet stryker -f ../../tests/stryker/cronlyn-fast.json --mutate "Engine/**/*.cs" -c 3`. Always scope a core run to a folder or file; configs, costs and safe mode are in `tests/stryker/README.md`.

## Site and marketing

- The site (`site/`) renders `docs/*.md` at build time; never copy docs into it by hand. When `docs/` changes, `npm run build` in `site/` must still pass (it fails on a broken link or anchor).
- Every competitor cell on the compare page links to a source and carries the date it was checked.
- Never publish a benchmark number that was not measured; placeholder data is labelled as such on the page.
- The site, the dashboard and the demo take colours, fonts and spacing from `brand/tokens.css`, never hard-coded values.
- A change to a web page (the site, the dashboard, the demo) is not done until the page has been opened in a real browser and its console checked: no error, no warning, no failed request, on every page the change touches. A clean build is not enough: a script error can leave a page inert while every build check passes.

## Release and generated files

- release-please alone writes versions and `CHANGELOG.md`; never edit them by hand.
- A release moves every `PublicAPI.Unshipped.txt` entry into its `PublicAPI.Shipped.txt`, so `Unshipped` only ever holds what changed since the last release.
- Do not commit machine-specific generated files (absolute paths, local evidence), such as Archify's receipts (`*.browser-check.json`, `*.delivery.json`, `*.finalize*.json`).

## Continuous integration

- Workflows live in `.github/workflows/` (`ci.yml`, `release.yml`, `pages.yml`). Pin every action to a full commit SHA with its version in a comment, give each job only the `permissions` it needs, and keep actionlint green.
- Renovate (`renovate.json`, on the shared `renovate-ci` preset) updates dependencies; do not add Dependabot.
- Every public member has a real XML doc comment (CS1591 is an error): one accurate sentence, checked against `docs/`, not a restated name.
- Releases go through release-please and nuget.org trusted publishing (OIDC, environment `nuget`); never push a package or a tag by hand.
- Mutation testing (Stryker.NET) never runs in CI, not even on a schedule or by hand: it is extremely expensive. Run it locally only.
- Property-based tests live in `tests/Cronlyn.Properties`, a project that `dotnet test` does not run (`IsTestProject` false). Like mutation testing, they never run in CI or in the ordinary test runs: run them on demand with `dotnet run --project tests/Cronlyn.Properties`. A counterexample they find becomes an ordinary regression test or scenario.

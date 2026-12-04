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
- **A package, component, endpoint, storage, external system, trust boundary or v1/v2 status changes**: update `docs/architecture/cronlyn.architecture.json`, then re-render it with Archify:
  `node ~/.claude/skills/archify/bin/archify.mjs finalize architecture docs/architecture/cronlyn.architecture.json docs/architecture/cronlyn.html --quality showcase --json`
- **A docs change that has no scenario yet** (new behaviour, new error code, new default): write the scenario first, or the docs are describing untested behaviour.

Before calling a change done:

1. `dotnet test` builds, so every `.feature` file still parses.
2. Every link between docs pages resolves, and `docs/llms.txt` lists every `docs/*.md` page.
3. Archify `finalize` passes, if the architecture changed.

## Running the specs

- `dotnet test -- --filter-not-trait "Category=v2"`: the v1 scope (the MVP).
- `dotnet test -- --filter-not-trait "Category=v2" --filter-not-trait "Category=infra"`: v1 without the scenarios that need Docker (real PostgreSQL, SQL Server, MySQL, Redis).
- `dotnet test`: everything, v2 included, plus `tests/Cronlyn.Storage.Tests` (the `IJobStorage` contract suite run against every provider; its Docker tests carry the `infra` trait too).
- Gherkin tags become xUnit `Category` traits (`v1`, `v2`, `ai`, `infra`). A scenario tag overrides its feature's tag.
- A scenario with no step definitions fails, by design: red until implemented.
- `dotnet test --project tests/Cronlyn.Tests`: fast unit tests, no Docker, a few seconds. They back the mutation score; add one here when a mutant survives or a property finds a counterexample, not a scenario step.
- `dotnet run --project tests/Cronlyn.Properties`: the property-based tests (CsCheck), on demand only; `dotnet test` and CI skip them. Add `-class Cronlyn.Properties.StorageModelProperties` for one class, `CsCheck_Seed=<seed>` to replay a failure.
- Mutation testing (Stryker.NET) is local only, never in CI: from `src/Cronlyn`, `dotnet stryker -f ../../tests/stryker/cronlyn-fast.json --mutate "Engine/**/*.cs" -c 3`. Always scope a core run to a folder or file; configs, costs and safe mode are in `tests/stryker/README.md`.

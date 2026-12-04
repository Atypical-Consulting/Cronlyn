# Contributing to Cronlyn

Thanks for helping. Bug reports, corrections to the docs or the [comparison page](https://atypical-consulting.github.io/Cronlyn/compare/), and pull requests are all welcome. By taking part you agree to the [Code of Conduct](CODE_OF_CONDUCT.md). To report a vulnerability, follow [SECURITY.md](SECURITY.md), not the issue tracker.

## Before you start

- **Bugs:** open an issue with the bug form: Cronlyn version, storage provider, a minimal reproduction, what you expected.
- **Features:** open an issue with the feature form first, so we can agree on the behaviour before you write code. Check the [roadmap](https://atypical-consulting.github.io/Cronlyn/docs/#roadmap) and [out of scope](https://atypical-consulting.github.io/Cronlyn/docs/#out-of-scope) lists.
- **Small fixes** (typos, broken links, an obviously wrong sample) can go straight to a pull request.

## Setup

- The .NET 11 SDK (the version in [`global.json`](global.json)).
- Docker, for the scenarios tagged `infra` (real PostgreSQL, SQL Server, MySQL and Redis through Testcontainers). Optional: you can leave them out.

```bash
dotnet build Cronlyn.slnx
```

`src/` builds with warnings as errors, and every public API change must be recorded in the project's `PublicAPI.Unshipped.txt` (the build tells you what to add).

## BDD first

A behaviour is specified in Gherkin before any code is written for it. The specs run with [Reqnroll](https://reqnroll.net) on xUnit v3.

There are three sources of truth, in this order:

1. `tests/Cronlyn.Specs/Features/*.feature`: the specification.
2. `docs/*.md`: the product documentation, which designs the public API the features exercise.
3. `docs/architecture/cronlyn.architecture.json`: the architecture, rendered to `docs/architecture/cronlyn.html`.

When they disagree, the `.feature` file wins. There is no generator between them, so a change updates all three by hand, in the same pull request:

- A behaviour changes: add or change the scenario, then the docs page that describes it.
- A code, analyzer, default, telemetry name or package changes: also update `docs/reference.md`.
- A docs page is added, renamed or removed: also update `docs/llms.txt` and the table in `docs/index.md`.
- A package, component, storage, endpoint or v1/v2 status changes: update the architecture JSON and re-render it (see [CLAUDE.md](CLAUDE.md) for the command).

Every C# block in `docs/*.md`, `README.md` and `src/*/README.md` is compiled against the current source by the specs, so a sample that drifts from the API fails the build.

Tests assert with [Shouldly](https://github.com/shouldly/shouldly), never xUnit's `Assert.*`, and use the exact value the scenario states. Time goes through `TimeProvider`: tests use `FakeTimeProvider`, not real waits.

## Running the specs

```bash
dotnet test -- --filter-not-trait "Category=v2"                                        # v1 scope
dotnet test -- --filter-not-trait "Category=v2" --filter-not-trait "Category=infra"    # v1 without Docker
dotnet test                                                                            # everything, v2 included
```

Gherkin tags become xUnit `Category` traits (`v1`, `v2`, `ai`, `infra`); a scenario tag overrides its feature's tag. `tests/Cronlyn.E2E` (trait `slow`) packs the packages, creates an app from the template and drives it in a real browser; add `--filter-not-trait "Category=slow"` to leave it out. A scenario with no step definitions fails by design: it stays red until it is implemented.

## Commits and pull requests

Commit messages follow [Conventional Commits](https://www.conventionalcommits.org): `type(scope): summary`, imperative, lower case, no final period. release-please reads them to choose the next version and write the changelog.

- Types: `feat`, `fix`, `perf`, `refactor`, `test`, `docs`, `build`, `ci`, `chore`.
- Scopes: `core`, `generators`, `efcore`, `redis`, `dashboard`, `ai`, `mcp`, `workflows`, `templates`, `specs`, `docs`, `brand`, `site`, `demo`.
- A breaking change to the public API adds `!` (`feat(core)!: ...`) and a `BREAKING CHANGE:` footer.

A pull request is ready when `dotnet test` is green (at least the v1 scope without Docker), the specs, docs and architecture agree, and the pull request template is filled in. Keep it to one change; smaller pull requests get reviewed faster.

## License

Cronlyn is [MIT](LICENSE). By contributing, you agree that your contribution is licensed under the same terms.

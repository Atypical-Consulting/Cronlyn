# Contributing to Cronlyn

Thanks for helping. Bug reports, corrections to the docs or the [comparison page](https://atypical-consulting.github.io/Cronlyn/compare/), and pull requests are all welcome. By taking part you agree to the [Code of Conduct](CODE_OF_CONDUCT.md). To report a vulnerability, follow [SECURITY.md](SECURITY.md), not the issue tracker.

## Before you start

- **Bugs:** open an issue with the bug form: Cronlyn version, storage provider, a minimal reproduction, what you expected.
- **Features:** open an issue with the feature form first, so we can agree on the behaviour before you write code. Check the [roadmap](README.md#roadmap) and [out of scope](https://atypical-consulting.github.io/Cronlyn/docs/#out-of-scope) lists.
- **Small fixes** (typos, broken links, an obviously wrong sample) can go straight to a pull request.

## Setup

- The .NET 11 SDK (the version in [`global.json`](global.json)). It builds the packages for both of their target frameworks, `net10.0` and `net11.0`.
- Optional: the .NET 10 runtime, to run the unit tests and the specs on .NET 10 as CI does (see below).
- Docker, for the scenarios tagged `infra` (real PostgreSQL, SQL Server, MySQL and Redis through Testcontainers). Optional: you can leave them out.

```bash
dotnet build Cronlyn.slnx
```

The build is [`build.cs`](build.cs), run with [Isotope](https://github.com/Atypical-Consulting/Isotope): `dotnet run build.cs` lists its targets (`test`, `test-infra`, `test-net10`, `format`, `lint`, `pack`, `audit`...) and `dotnet run build.cs -- test` runs one. CI and the release run the same targets. Run one at a time: targets named together run in parallel over the same `obj/` folders.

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
- A package, component, storage or endpoint changes: update the architecture JSON and re-render it (see [CLAUDE.md](CLAUDE.md) for the command).

Every C# block in `docs/*.md`, `site/content/*.md`, `README.md` and `src/*/README.md` is compiled against the current source by the specs, so a sample that drifts from the API fails the build.

Tests assert with [Shouldly](https://github.com/shouldly/shouldly), never xUnit's `Assert.*`, and use the exact value the scenario states. Time goes through `TimeProvider`: tests use `FakeTimeProvider`, not real waits.

## Running the specs

```bash
dotnet test -- --filter-not-trait "Category=v2"                                        # v1 scope
dotnet test -- --filter-not-trait "Category=v2" --filter-not-trait "Category=infra"    # v1 without Docker
dotnet test                                                                            # everything, v2 included
```

The test projects run on .NET 11. To run one on .NET 10 against the `net10.0` build of the packages (needs the .NET 10 runtime), add `-p:CronlynTargetFramework=net10.0`:

```bash
dotnet test --project tests/Cronlyn.Tests -p:CronlynTargetFramework=net10.0
dotnet test --project tests/Cronlyn.Specs -p:CronlynTargetFramework=net10.0 -- --filter-not-trait "Category=infra" --filter-not-trait "Category=slow"
```

Gherkin tags become xUnit `Category` traits (`v1`, `v2`, `ai`, `infra`); a scenario tag overrides its feature's tag. `tests/Cronlyn.E2E` (trait `slow`) packs the packages, creates an app from the template and drives it in a real browser; add `--filter-not-trait "Category=slow"` to leave it out. `CRONLYN_SCREENSHOTS=1 dotnet test --project tests/Cronlyn.E2E -- --filter-class "*ScreenshotTests*"` regenerates the dashboard screenshots in `docs/images` from the demo (Chrome required); run it locally before a release, next to the benchmark re-measure, and commit the images. A scenario with no step definitions fails by design: it stays red until it is implemented.

## Commits and pull requests

Commit messages follow [Conventional Commits](https://www.conventionalcommits.org): `type(scope): summary`, imperative, lower case, no final period. release-please reads them to choose the next version and write the changelog.

- Types: `feat`, `fix`, `perf`, `refactor`, `test`, `docs`, `build`, `ci`, `chore`.
- Scopes: `core`, `generators`, `efcore`, `redis`, `dashboard`, `ai`, `mcp`, `workflows`, `templates`, `specs`, `docs`, `brand`, `site`, `demo`.
- A breaking change to the public API adds `!` (`feat(core)!: ...`) and a `BREAKING CHANGE:` footer.

A pull request is ready when `dotnet test` is green (at least the v1 scope without Docker), the specs, docs and architecture agree, and the pull request template is filled in. Keep it to one change; smaller pull requests get reviewed faster.

## Continuous integration

[`ci.yml`](.github/workflows/ci.yml) runs on every pull request and push to `dev`: actionlint on the workflows, the build with warnings as errors, the tests without Docker, the `infra` tests on Docker, a build of the demo's container image (not pushed), `dotnet pack` with package validation, and a dependency audit that fails on a high or critical vulnerability. Every one of these steps but the container image is a target of `build.cs`. The `slow` suites (E2E in Chrome, chaos, the demo smoke test) run nightly and on manual dispatch only. Mutation testing never runs in CI: run Stryker.NET locally.

To run a job on your machine before you push, with [act](https://github.com/nektos/act) and Docker (local runs cannot publish):

```bash
docker build -t cronlyn-act .github/act    # once
act pull_request -W .github/workflows/ci.yml -e .github/act/pull_request.json --pull=false -j build
```

Dependencies are updated by [Renovate](renovate.json) (the shared `renovate-ci` preset of Atypical Consulting: weekly, with a dependency dashboard issue); there is no Dependabot. Actions are pinned to a full commit SHA with the version in a comment.

## Releasing

Releases are automated by [release-please](https://github.com/googleapis/release-please) ([`release.yml`](.github/workflows/release.yml)). All packages share one version, in `Directory.Build.props`.

1. Every push to `dev` updates a release pull request, "chore(dev): release X", built from the Conventional Commits since the last release: before 1.0, `feat` bumps the minor version and `fix` the patch version, `build`, `ci`, `docs`, `test` and `chore` do not open one. The release pull request writes `CHANGELOG.md`, the version in `Directory.Build.props` and the install commands in the READMEs. Never edit those by hand.
2. Merging it tags `vX.Y.Z`, creates the GitHub release, and the `publish` job builds, tests, packs, pushes every `.nupkg` and `.snupkg` to nuget.org, and attaches them to the GitHub release. The `demo-image` job pushes the demo's container image to `ghcr.io/atypical-consulting/cronlyn-demo`, tagged with the version and `latest`, for `linux/amd64` and `linux/arm64`.

The first release, `0.1.0`, was set with `release-as` in `release-please-config.json`, since removed. To force a version again, add `release-as` back for one release and remove it once that release is out, or every later release pull request stays at that version.

### One-time setup (maintainers)

On GitHub (Settings of `Atypical-Consulting/Cronlyn`):

1. **Environments → New environment `nuget`.** Restrict its deployment branches to `dev`; add required reviewers if you want to approve each publish.
2. **Secrets and variables → Actions → Variables:** `NUGET_USER` = the nuget.org profile name (not the email) of the account that owns the trusted publishing policy below.
3. **Actions → General:** allow GitHub Actions to create and approve pull requests (release-please opens the release pull request).
4. Optional: a secret `RELEASE_PLEASE_TOKEN` (a fine-grained PAT or GitHub App token with contents and pull requests write). A pull request opened with the default `GITHUB_TOKEN` does not trigger CI, so without it the release pull request has no checks; required status checks would block it.
5. Install the [Renovate GitHub App](https://github.com/apps/renovate) on the repository. Renovate automerges the non-major updates of GitHub Actions and npm packages, never a NuGet package, so require the CI checks on `dev` in branch protection.
6. After the first release: **Packages → `cronlyn-demo` → Package settings → Change visibility → Public**, so `docker run ghcr.io/atypical-consulting/cronlyn-demo` works without signing in. A new container package starts private.

On nuget.org (signed in as the owner of the packages, or an organization member):

1. **Trusted Publishing → Create policy** (nuget.org, account menu), with exactly these values:

   | Field | Value |
   | --- | --- |
   | Policy owner | the nuget.org user or organization that will own the `Cronlyn.*` packages |
   | Repository owner | `Atypical-Consulting` |
   | Repository | `Cronlyn` |
   | Workflow file | `release.yml` |
   | Environment | `nuget` |

   No API key is stored anywhere: [`NuGet/login`](https://github.com/NuGet/login) exchanges the job's OIDC token for an API key valid one hour.
2. **After the first publish, reserve the `Cronlyn.` ID prefix.** Prefix reservation cannot be requested for packages that do not exist yet, and nobody else should be able to publish `Cronlyn.*` packages. Email `account@nuget.org` from the owner account (see [ID prefix reservation](https://learn.microsoft.com/nuget/nuget-org/id-prefix-reservation)), asking to reserve the prefix `Cronlyn.` (and the exact ID `Cronlyn`) for that owner, and list the packages already published: `Cronlyn`, `Cronlyn.AI`, `Cronlyn.Dashboard`, `Cronlyn.EntityFrameworkCore`, `Cronlyn.Mcp`, `Cronlyn.Redis`, `Cronlyn.Templates`, `Cronlyn.Workflows`. Once granted, the packages show the verified check mark.
3. **After the first publish, turn on the package validation baseline:** set `PackageValidationBaselineVersion` in `Directory.Build.props` to the published version, so `dotnet pack` fails on an unintended breaking change against it.

## License

Cronlyn is [MIT](LICENSE). By contributing, you agree that your contribution is licensed under the same terms.

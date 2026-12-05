# CronlynWorker

This app schedules its background jobs with Cronlyn CRONLYN_VERSION.

## Cronlyn documentation

The `Cronlyn` package ships the documentation of the version this project references, so look things up there before writing Cronlyn code:

- Index, one line per page: `~/.nuget/packages/cronlyn/CRONLYN_VERSION/docs/llms.txt` (`%USERPROFILE%\.nuget\packages\...` on Windows, under `$NUGET_PACKAGES` if it is set). Read it, then open only the page you need.
- Search by type, method, option or error code: `grep -rn "CRN0" ~/.nuget/packages/cronlyn/CRONLYN_VERSION/docs/`. Error codes, analyzers, defaults and telemetry names are in `reference.md`.
- Patterns and anti-patterns in one page: `~/.nuget/packages/cronlyn/CRONLYN_VERSION/AGENTS.md`.

The files appear after the first `dotnet restore`.

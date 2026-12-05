# Mutation testing (local only)

Stryker.NET mutates `src/` and checks that a test fails for each mutant. It is very expensive, so it **never runs in CI**, not even on a schedule or by hand. Run it on your machine, scoped to the code you changed.

Install once: `dotnet tool install -g dotnet-stryker` (5.x, the `mtp` runner is in preview). Run from the project folder; reports go to `StrykerOutput/` there (git-ignored).

Every config sets `language-version` to `Preview`: the compiler inside Stryker 5.0 does not take C# 15's collection expression arguments (`[with(StringComparer.Ordinal)]`) under `latest`, and stops with "Failed to restore the project to a buildable state".

## Configs

| Config | Mutates | Tests | Cost |
| --- | --- | --- | --- |
| `cronlyn-fast.json` | `src/Cronlyn` | `Cronlyn.Tests` only (seconds per run) | the one to start with |
| `cronlyn.json` | `src/Cronlyn` | Specs, Storage.Tests (Docker) and Cronlyn.Tests | hours for the whole project: always scope it |
| `cronlyn-ai.json` | `src/Cronlyn.AI` | Specs and Cronlyn.Tests | about an hour |
| `cronlyn-generators.json` | `src/Cronlyn.Generators` | Specs and Cronlyn.Tests | |
| `cronlyn-safe-mode.json`, `cronlyn-ai-safe-mode.json` | the methods Stryker drops (see below) | as above | |

## Keep a core run under an hour

Scope it to one folder or file and keep the concurrency low (the machine stays usable):

```sh
cd src/Cronlyn
dotnet stryker -f ../../tests/stryker/cronlyn-fast.json --mutate "Engine/**/*.cs" -c 3
dotnet stryker -f ../../tests/stryker/cronlyn-fast.json --mutate "**/RetryPolicy.cs" --mutate "**/Schedules.cs" -c 3
dotnet stryker -f ../../tests/stryker/cronlyn.json --mutate "Storage/InMemoryJobStorage.cs" -c 3   # with the Specs and Docker
```

`--since:main` mutates only what changed against `main`. A full `cronlyn.json` run on the whole project ran over three hours without finishing (1146 mutants, Docker tests included): do not start one.

## When a mutant survives

Add an example test to `tests/Cronlyn.Tests` that kills it, not a scenario step. List a mutant you judge equivalent in the change description instead of chasing it. Property tests (`tests/Cronlyn.Properties`, `dotnet run --project tests/Cronlyn.Properties`) find edge cases; each counterexample becomes an example test there too.

## Safe mode

When one mutant in a method fails to compile with CS0165 (unassigned variable) or CS0411, Stryker drops every mutant of that method as `CompileError`. The `*-safe-mode.json` configs re-run those methods (scheduler, misfire, cron parsing, cost accounting) without statement, block and logical mutants.

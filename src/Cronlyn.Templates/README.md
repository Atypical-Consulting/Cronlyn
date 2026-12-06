# Cronlyn.Templates

`dotnet new` templates for Cronlyn. The projects they create reference the Cronlyn packages at the version of this package.

<!-- x-release-please-start-version -->
```bash
dotnet new install Cronlyn.Templates::0.3.0
dotnet new cronlyn-worker -n Acme.Jobs
cd Acme.Jobs
dotnet run
```
<!-- x-release-please-end -->

| Template | Creates |
| --- | --- |
| `cronlyn-worker` | An ASP.NET Core worker with a sample recurring job, SQLite storage, the Cronlyn dashboard (`/cronlyn`) and the MCP server (`/cronlyn/mcp`) |
| `cronlyn-job` | A job class with a payload record and the `[CronlynJob]` attribute: `dotnet new cronlyn-job -n SendReport` |
| `cronlyn-llm-job` | An `LlmJob<TInput, TOutput>` with structured output and a token budget (needs `Cronlyn.AI`): `dotnet new cronlyn-llm-job -n ClassifyReview` |

`cronlyn-worker` options:

- `-f|--framework net11.0|net10.0` (default `net11.0`): `dotnet new cronlyn-worker -f net10.0` for a project on .NET 10, the LTS release.
- `--storage sqlite|postgres|sqlserver|mysql|redis|inmemory` (default `sqlite`), with a `localhost` connection string in `appsettings.json`. `mysql` uses Oracle's `MySql.EntityFrameworkCore`, licensed `GPL-2.0-only WITH Universal-FOSS-exception-1.0` and a prerelease on `net11.0`.
- `--no-dashboard`, `--no-mcp`: leave out the dashboard or the MCP server.
- `--ai`: adds `Cronlyn.AI` and an LLM job on any OpenAI-compatible endpoint set in `appsettings.json` (LM Studio at `http://localhost:1234/v1` by default, Ollama at `http://localhost:11434/v1`). No key is committed.

The dashboard answers local requests at `/cronlyn`. The launch profile runs the app in the `Development` environment, where ASP.NET Core serves the dashboard's static web assets from the build output; elsewhere, run the published output (`dotnet publish`).

Docs: [Tutorial](https://atypical-consulting.github.io/Cronlyn/tutorial/), [project and item templates](https://atypical-consulting.github.io/Cronlyn/docs/reference.html#project-and-item-templates). Source and issues: [github.com/Atypical-Consulting/Cronlyn](https://github.com/Atypical-Consulting/Cronlyn). MIT.

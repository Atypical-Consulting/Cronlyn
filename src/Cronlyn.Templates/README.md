# Cronlyn.Templates

Project templates for Cronlyn (**v2**). `cronlyn-worker` creates an ASP.NET Core worker with a sample recurring job, SQLite storage, the Cronlyn dashboard and the MCP server.

```bash
dotnet new install Cronlyn.Templates::0.1.0-preview.1
dotnet new cronlyn-worker -n Acme.Jobs --CronlynVersion 0.1.0-preview.1
cd Acme.Jobs
dotnet run
```

The dashboard answers local requests at `/cronlyn`. The launch profile runs the app in the `Development` environment, where ASP.NET Core serves the dashboard's static web assets from the build output; elsewhere, run the published output (`dotnet publish`).

Docs: [Tutorial](https://atypical-consulting.github.io/Cronlyn/tutorial/), [project template](https://atypical-consulting.github.io/Cronlyn/docs/reference.html#project-template-v2). Source and issues: [github.com/Atypical-Consulting/Cronlyn](https://github.com/Atypical-Consulting/Cronlyn). MIT.

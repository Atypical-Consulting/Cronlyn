@v1 @ai
Feature: Project scaffolding
  As a developer
  I want a template that sets everything up
  So that I start with a working configuration

  # The src projects are packed into a local feed and Cronlyn.Templates is installed in an isolated template hive.
  # Every generated project restores the Cronlyn packages from that feed.

  Background:
    Given the "Cronlyn.Templates" package is installed

  Scenario: Create a worker project from a template
    When I run "dotnet new cronlyn-worker"
    Then the project contains a sample job, SQLite storage, the dashboard and the MCP server
    And the project references the Cronlyn packages at the version of the "Cronlyn.Templates" package
    And the project's "CLAUDE.md" points coding assistants to the "llms.txt" inside the "Cronlyn" package at that version
    And after "dotnet run" the dashboard answers local requests at "/cronlyn"
    And the dashboard at "/cronlyn" is interactive: its Blazor script loads and a circuit can connect
    And "/cronlyn/mcp" asks MCP clients to authenticate

  Scenario Outline: Choose a storage that needs a database server
    When I run "dotnet new cronlyn-worker --storage <storage>"
    Then the project references "<package>" and stores jobs with "<call>"
    And its connection string "cronlyn" points at localhost
    And the project builds

    Examples:
      | storage   | package                                 | call          |
      | postgres  | Npgsql.EntityFrameworkCore.PostgreSQL   | UseNpgsql(    |
      | sqlserver | Microsoft.EntityFrameworkCore.SqlServer | UseSqlServer( |
      | mysql     | MySql.EntityFrameworkCore               | UseMySQL(     |
      | redis     | Cronlyn.Redis                           | UseRedis(     |

  Scenario: Choose in-memory storage
    When I run "dotnet new cronlyn-worker --storage inmemory"
    Then the project references "Cronlyn" and stores jobs with "UseInMemory("
    And the project has no connection string
    And after "dotnet run" the dashboard answers local requests at "/cronlyn"

  Scenario Outline: Choose the target framework
    When I run "<command>"
    Then the project targets "<framework>" with the EF Core <efcore> packages
    And the project builds

    Examples:
      | command                                       | framework | efcore |
      | dotnet new cronlyn-worker                     | net11.0   | 11     |
      | dotnet new cronlyn-worker --framework net10.0 | net10.0   | 10     |

  Scenario: Create a worker without the dashboard
    When I run "dotnet new cronlyn-worker --no-dashboard"
    Then the project does not reference "Cronlyn.Dashboard"
    And after "dotnet run" "/cronlyn/mcp" asks MCP clients to authenticate
    And "/cronlyn" answers 404

  Scenario: Create a worker without the MCP server
    When I run "dotnet new cronlyn-worker --no-mcp"
    Then the project does not reference "Cronlyn.Mcp"
    And after "dotnet run" the dashboard answers local requests at "/cronlyn"
    And "/cronlyn/mcp" is not an MCP endpoint

  Scenario: Create a worker with an LLM job
    When I run "dotnet new cronlyn-worker --ai"
    Then the project references "Cronlyn.AI" and contains the LLM job "summarize-text"
    And its "Llm" configuration points at "http://localhost:1234/v1" with no API key
    And the project builds

  Scenario: Add a job with the item template
    When I run "dotnet new cronlyn-worker"
    And I run "dotnet new cronlyn-job -n SendReport"
    Then the file "SendReport.cs" declares the job "send-report" in the namespace "SampleWorker"
    And the project builds with "cronlyn.AddSendReportJob();" added to AddCronlyn

  Scenario: Add an LLM job with the item template
    When I run "dotnet new cronlyn-worker --ai"
    And I run "dotnet new cronlyn-llm-job -n ClassifyReview"
    Then the file "ClassifyReview.cs" declares the LLM job "classify-review" in the namespace "SampleWorker"
    And the project builds with "cronlyn.AddClassifyReviewJob(job => job.TokenBudget = ClassifyReview.TokenBudget);" added to AddCronlyn

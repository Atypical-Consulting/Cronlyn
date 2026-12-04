@v2 @ai
Feature: Project scaffolding
  As a developer
  I want a template that sets everything up
  So that I start with a working configuration

  Scenario: Create a worker project from a template
    Given the "Cronlyn.Templates" package is installed
    When I run "dotnet new cronlyn-worker"
    Then the project contains a sample job, SQLite storage, the dashboard and the MCP server
    And after "dotnet run" the dashboard answers local requests at "/cronlyn"

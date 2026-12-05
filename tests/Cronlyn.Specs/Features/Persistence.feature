@v1
Feature: Persistence
  As a developer
  I want jobs stored in my existing database
  So that I do not run extra infrastructure

  Scenario: Jobs survive a restart with SQLite
    Given Cronlyn is configured with the "SQLite" provider
    When a job is scheduled for later and the application restarts
    Then the job is still pending and runs after restart

  # Needs Docker: each database server runs in a container started by the step definitions.
  @infra
  Scenario Outline: Jobs survive a restart with a database server
    Given Cronlyn is configured with the "<provider>" provider
    When a job is scheduled for later and the application restarts
    Then the job is still pending and runs after restart

    Examples:
      | provider       |
      | PostgreSQL     |
      | SQL Server     |
      | MySQL          |
      | Redis          |
      | Redis Cluster  |
      | Redis with TLS |

  Scenario: Add Cronlyn tables through EF Core migrations
    Given an application DbContext on PostgreSQL
    When I call modelBuilder.ApplyCronlynConfiguration()
    Then the next EF Core migration creates the Cronlyn tables in schema "cronlyn"

  Scenario Outline: Prefix Cronlyn tables where schemas are not supported
    Given an application DbContext on <provider>
    When I call modelBuilder.ApplyCronlynConfiguration()
    Then the next EF Core migration creates the Cronlyn tables with the prefix "cronlyn_"

    Examples:
      | provider |
      | SQLite   |
      | MySQL    |

  Scenario: Enqueue in the same transaction as business data
    Given an open EF Core transaction that inserts an order
    When I enqueue "send-order-confirmation" in that transaction
    And the transaction is rolled back
    Then no job exists

  Scenario Outline: The application's DbContext is registered with or without pooling
    Given Cronlyn stores jobs in "<provider>" through the application's DbContext, registered with <registration>
    When an order and "send-order-confirmation" are saved in a transaction that is rolled back, then in one that commits
    And 40 more jobs are enqueued
    Then only the committed order is stored
    And the committed "send-order-confirmation" and the 40 jobs each run exactly once

    Examples:
      | provider | registration     |
      | SQLite   | AddDbContext     |
      | SQLite   | AddDbContextPool |

  # Needs Docker: each database server runs in a container started by the step definitions.
  @infra
  Scenario Outline: The application's DbContext is registered with or without pooling on a database server
    Given Cronlyn stores jobs in "<provider>" through the application's DbContext, registered with <registration>
    And 2 nodes are running
    When an order and "send-order-confirmation" are saved in a transaction that is rolled back, then in one that commits
    And 40 more jobs are enqueued across the nodes
    Then only the committed order is stored
    And the committed "send-order-confirmation" and the 40 jobs each run exactly once

    Examples:
      | provider   | registration     |
      | PostgreSQL | AddDbContext     |
      | PostgreSQL | AddDbContextPool |
      | SQL Server | AddDbContext     |
      | SQL Server | AddDbContextPool |
      | MySQL      | AddDbContext     |
      | MySQL      | AddDbContextPool |

  Scenario: Purge old executions
    Given a retention of 30 days for finished executions
    When the daily cleanup runs
    Then succeeded, skipped, expired and cancelled executions that finished more than 30 days ago are deleted
    And dead-lettered executions are kept

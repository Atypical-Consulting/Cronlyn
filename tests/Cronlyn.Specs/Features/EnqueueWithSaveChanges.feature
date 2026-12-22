# Runs on the application's own DbContext: SQLite, then every database server in a container (@infra); time is a FakeTimeProvider.
@v1
Feature: Enqueue with SaveChanges
  As a developer who saves data with EF Core and opens no transaction
  I want to add a job to my DbContext and store it with my data
  So that a job never runs for data that was not saved

  Scenario: The job is stored with the data, and only then
    Given an application that stores jobs in "SQLite" through its DbContext
    When the order "A-1" and the job "send-order-confirmation" are added to the DbContext
    Then the storage holds 0 orders and 0 jobs
    When SaveChanges is called
    Then the storage holds 1 order and 1 job
    And "send-order-confirmation" runs once, with the payload it was added with

  Scenario: A SaveChanges that fails stores neither
    Given an application that stores jobs in "SQLite" through its DbContext
    And the order "A-1" is stored, and order numbers are unique
    When another order "A-1" and the job "send-order-confirmation" are added to the DbContext
    And SaveChanges is called and fails
    Then the storage holds 1 order and 0 jobs

  Scenario: The options of a plain job apply
    Given an application that stores jobs in "SQLite" through its DbContext
    When the job "send-order-confirmation" is added to the DbContext on the queue "mails" with the tag "customer" = "acme"
    And SaveChanges is called
    Then the stored job is "Enqueued" on the queue "mails" and is found by the tag "customer" = "acme"

  Scenario Outline: What a single insert cannot guarantee is refused
    Given an application that stores jobs in "SQLite" through its DbContext
    When the job "send-order-confirmation" is added to the DbContext with <option>
    Then the call is refused with the error code "CRN-INVALID-REQUEST", which names "<name>"
    When SaveChanges is called
    Then the storage holds 0 orders and 0 jobs

    Examples:
      | option             | name           |
      | an idempotency key | IdempotencyKey |
      | a tenant           | Tenant         |

  Scenario: A storage without a DbContext refuses the call
    Given an application that stores jobs in memory
    When the job "send-order-confirmation" is added to the DbContext
    Then the call is refused with the error code "CRN-INVALID-REQUEST", which names "UseEntityFrameworkCore"

  # Needs Docker: each database server runs in a container started by the step definitions.
  @infra
  Scenario Outline: The job is stored with the data or not at all on a database server
    Given an application that stores jobs in "<provider>" through its DbContext
    When the order "A-1" and the job "send-order-confirmation" are added to the DbContext
    And SaveChanges is called
    Then the storage holds 1 order and 1 job
    And "send-order-confirmation" runs once, with the payload it was added with
    When another order "A-1" and the job "send-order-confirmation" are added to the DbContext
    And SaveChanges is called and fails
    Then the storage holds 1 order and 1 job

    Examples:
      | provider   |
      | PostgreSQL |
      | SQL Server |
      | MySQL      |

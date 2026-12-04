@v1
Feature: Job definition and registration
  As a .NET developer
  I want to declare jobs with attributes and strongly typed payloads
  So that registration is checked at compile time and works with NativeAOT

  Scenario: Register a job with the source generator
    Given a class "SendWelcomeEmail" implementing IJob<WelcomeEmailPayload>
    And the class is marked with [CronlynJob("send-welcome-email")]
    When the project is compiled
    Then a generated method "AddSendWelcomeEmailJob" exists on the Cronlyn builder

  Scenario: Reject duplicate job names at compile time
    Given two job classes both declare the name "send-welcome-email"
    When the project is compiled
    Then the build fails with diagnostic "CRN001: Duplicate job name 'send-welcome-email'"

  Scenario: Resolve job dependencies from the DI container
    Given "send-welcome-email" requires an IEmailSender in its constructor
    And IEmailSender is registered as scoped
    When "send-welcome-email" runs twice
    Then each execution receives its own IEmailSender instance
    And each instance is disposed when its execution ends

  Scenario: Test schedules with a fake clock
    Given a FakeTimeProvider is registered in DI
    And the current time is 2026-12-04T10:00:00Z
    And "heartbeat" runs with cron "*/30 * * * * *"
    When the clock advances by 2 minutes, 30 seconds at a time
    Then "heartbeat" has run 4 times

  Scenario: Run in a NativeAOT published application
    Given an application published with PublishAot=true
    When a job is enqueued
    Then the job state is "Succeeded"
    And the publish step emits no trimming or AOT warnings from the Cronlyn package

  Scenario: Version a job payload
    Given a stored job with payload schema version 1
    And the job class now expects payload schema version 2
    And a migration from version 1 to 2 is registered
    When the job runs
    Then the payload is migrated before execution
    And the execution uses the version 2 payload

  Scenario: A migration dead end does not hide another path
    Given a stored job with payload schema version 1
    And the job class now expects payload schema version 3
    And a migration from version 1 to 2 is registered
    And a migration from version 1 to 3 is registered
    When the job runs
    Then the payload is migrated before execution
    And the execution uses the version 3 payload
    And only the migration from version 1 to 3 is applied

  Scenario: Dead-letter a payload with no migration path
    Given a stored job with payload schema version 1
    And the job class expects version 3 with no migration from version 1
    When the job runs
    Then the job state is "DeadLettered"
    And the attempt is recorded with code "CRN-PAYLOAD-NO-MIGRATION"
    And the job is not retried

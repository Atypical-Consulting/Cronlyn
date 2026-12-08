@v1
Feature: Job builders in tests
  As a developer who keeps a job's options in a shared delegate
  I want to apply that delegate to a job builder in a unit test
  So that the options I chose are tested without starting a host

  # Each scenario compiles a test source in memory as the assembly "TestProject", which has no access to
  # Cronlyn's internals, then reads the options back. No host, no storage.

  Scenario: A job builder made in a test has the documented defaults
    Given a test source that creates a new JobBuilder
    When the project is compiled
    Then the build succeeds
    And the builder's Misfire is "RunOnce", its Overlap is "Skip" and its Retry has 5 attempts from 2 seconds with 20% jitter
    And its MaxConcurrency, Timeout, Queue and TimeToLive are null

  Scenario: Apply a job's configuring delegate in a test
    Given a test source whose delegate sets MaxConcurrency 1, Overlap "BufferOne", Misfire "Skip", a retry policy of 3 attempts from 10 seconds and a timeout of 30 minutes
    And the test source applies the delegate to a new JobBuilder
    When the project is compiled
    Then the build succeeds
    And the builder's MaxConcurrency is 1, its Overlap is "BufferOne" and its Misfire is "Skip"
    And its Retry has 3 attempts from 10 seconds
    And its Timeout is 30 minutes

  Scenario: Apply a payload job's configuring delegate in a test
    Given a test source whose delegate for a JobBuilder<WelcomeEmailPayload> sets Queue "emails" and PayloadVersion 2
    And the test source applies the delegate to a new JobBuilder<WelcomeEmailPayload>
    When the project is compiled
    Then the build succeeds
    And the builder's Queue is "emails" and its PayloadVersion is 2

  Scenario: The same delegate configures the registered job
    Given the registration delegate of "send-welcome-email" sets Overlap "BufferOne"
    When the application starts with that delegate passed to AddSendWelcomeEmailJob
    And the same delegate is applied to a new JobBuilder
    Then both have the Overlap "BufferOne"

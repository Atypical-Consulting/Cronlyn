@v1
Feature: Node status
  As a developer running Cronlyn inside my application
  I want to know whether this process's scheduler runs, under which node id, and to stop it alone
  So that a status page tells the truth and a test can stop the scheduler without stopping the host

  # One node on in-memory storage, time from a FakeTimeProvider. The host keeps running after the node stops.

  Scenario: The current node reports its id and that it runs
    Given an application whose node is named "api-1"
    When the host has started
    Then the current node's id is "api-1"
    And the current node is running
    And GetNodesAsync lists "api-1" as "Active"

  Scenario: The current node is not running before the host starts
    Given an application whose node is named "api-1"
    When the host is built but not started
    Then the current node's id is "api-1"
    And the current node is not running

  Scenario: Stop the current node while the host keeps running
    Given an application whose node is named "api-1" and has started
    When the current node is stopped
    And "send-welcome-email" is enqueued
    And the clock advances by 1 minute
    Then the current node is not running
    And GetNodesAsync lists "api-1" as "Stopped"
    And "send-welcome-email" is still "Enqueued"
    And the host is still running

  Scenario: A job running when the node stops follows the graceful shutdown rules
    Given an application whose node is named "api-1" and has started
    And "import-catalog" is running on "api-1" and honours its cancellation token
    When the current node is stopped
    Then the cancellation token of "import-catalog" was signalled
    And "import-catalog" is no longer "Running"

  Scenario: Stopping twice and then stopping the host is safe
    Given an application whose node is named "api-1" and has started
    When the current node is stopped
    And the current node is stopped again
    And the host stops
    Then no exception was thrown
    And "api-1" was recorded as stopped once

  Scenario: A node stopped before the host starts never claims a job
    Given an application whose node is named "api-1"
    And "send-welcome-email" is enqueued
    When the current node is stopped before the host starts
    And the host starts
    And the clock advances by 1 minute
    Then the current node is not running
    And "send-welcome-email" is still "Enqueued"

  Scenario: A client has no current node
    Given an application configured with Cronlyn in client mode
    When the host has started
    Then no ICronlynNode is registered

@v1
Feature: Poll triggers
  As a developer integrating Cronlyn with a system that cannot call us
  I want Cronlyn to read what is new in that system on a schedule and enqueue a job per new item
  So that an API, a table or a mailbox feeds jobs once each, across nodes, restarts and failures

  # The poll reads from a fake helpdesk; time is a FakeTimeProvider starting at 2026-12-05T10:00:00Z.

  Background:
    Given the job "sync-ticket" polls the fake helpdesk every minute from 2026-12-05T10:00:00Z, keyed by ticket id and version, with the last update time as cursor

  Scenario: Enqueue one job per new item
    And the helpdesk has the tickets "T-1" and "T-2"
    When 1 minute passes
    Then 2 "sync-ticket" jobs exist, with the payloads of "T-1" and "T-2"

  Scenario: The first poll has no cursor
    When 1 minute passes
    Then the poll was called once, with no cursor

  Scenario: The next poll gets the cursor the previous one saved
    And the helpdesk has the ticket "T-1" updated at 2026-12-05T09:58:00Z
    When 1 minute passes
    And the helpdesk gets the ticket "T-2" updated at 2026-12-05T10:01:30Z
    And 1 minute passes
    Then the second poll was called with the cursor "2026-12-05T09:58:00.0000000+00:00"
    And 2 "sync-ticket" jobs exist

  Scenario: An item returned twice runs its job once
    And the poll returns the item keyed "T-1:3" on every call
    When 3 minutes pass
    Then 1 "sync-ticket" job exists

  Scenario: A new version of an item runs again
    And the poll returns the item keyed "T-1:3", then the item keyed "T-1:4"
    When 2 minutes pass
    Then 2 "sync-ticket" jobs exist

  Scenario: Keep the cursor when the poll fails
    And the helpdesk has the ticket "T-1" updated at 2026-12-05T09:58:00Z
    And the poll throws an HttpRequestException on its second call
    When 2 minutes pass
    Then the second execution of "sync-ticket:poll" is dead-lettered with "System.Net.Http.HttpRequestException"
    And the saved cursor is "2026-12-05T09:58:00.0000000+00:00"
    When 1 minute passes
    Then the third poll was called with the cursor "2026-12-05T09:58:00.0000000+00:00"

  Scenario: Keep the cursor when enqueuing fails, without duplicating jobs
    And the helpdesk has the tickets "T-1" and "T-2"
    And the storage refuses the enqueue of "T-2" once
    When 1 minute passes
    Then the first execution of "sync-ticket:poll" is dead-lettered
    And no cursor is saved
    When 1 minute passes
    Then 2 "sync-ticket" jobs exist, one for "T-1" and one for "T-2"

  Scenario: The cursor survives a restart
    And the helpdesk has the ticket "T-1" updated at 2026-12-05T09:58:00Z
    And 1 minute has passed
    When the application restarts
    And 1 minute passes
    Then the poll after the restart was called with the cursor "2026-12-05T09:58:00.0000000+00:00"

  Scenario: Several nodes poll once per occurrence
    And 3 nodes run the job "sync-ticket" with the same poll
    And the helpdesk has the ticket "T-1"
    When 1 minute passes
    Then the poll was called once across the 3 nodes
    And 1 "sync-ticket" job exists

  Scenario: The poll is a recurring job you can see, pause and trigger
    Then the recurring job "sync-ticket:poll" is listed with an interval of 1 minute
    When the recurring job "sync-ticket:poll" is paused
    And 5 minutes pass
    Then the poll was never called
    When the recurring job "sync-ticket:poll" is triggered
    Then the poll was called once

  Scenario: The poll's run report counts what it found
    And the helpdesk has the tickets "T-1" and "T-2"
    And the poll returns the item keyed "T-1:1" again on its second call, with the ticket "T-3"
    When 2 minutes pass
    Then the summary of the second "sync-ticket:poll" execution is "2 items, 1 new job"

  Scenario: The poll resolves services from its own scope
    And the poll resolves a scoped IHelpdesk from poll.Services
    When 2 minutes pass
    Then each poll got its own IHelpdesk instance, disposed after the poll

  Scenario: Refuse an empty item key
    And the poll returns an item with an empty key
    When 1 minute passes
    Then the execution of "sync-ticket:poll" is dead-lettered with "CRN-INVALID-REQUEST" saying an item key is empty
    And no "sync-ticket" job exists
    And no cursor is saved

  Scenario: Refuse a poll interval under 1 second at startup
    And the job "sync-fast" polls the fake helpdesk every 500 milliseconds
    When the application starts
    Then startup fails with "CRN-INVALID-REQUEST" naming the job "sync-fast" and the minimum interval of 1 second

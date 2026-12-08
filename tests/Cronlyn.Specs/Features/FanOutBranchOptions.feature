@v2
Feature: Fan-out branch options
  As a developer who fans out work whose result depends only on its inputs
  I want each fan-out branch to carry its own idempotency key and tags
  So that a branch already computed is reused instead of run again, and every branch can be found by its tags

  # Scenarios run the engine on in-memory storage with FakeTimeProvider. "process-batch" returns its batch number;
  # "merge-results" records the outputs it receives. Batch indexes in messages start at 0.

  Scenario: Branches carry the tags they were given
    Given a fan-out of "process-batch" over batches 1, 2 and 3 into "merge-results"
    And each branch has the tag "batch" set to its batch number
    When the fan-out is enqueued
    Then the job of batch 2 carries the tag "batch:2"
    And the runs filtered by the tag "batch:2" list 1 execution

  Scenario: A branch whose key names a succeeded job reuses its result
    Given "process-batch" succeeded for batch 2 with the idempotency key "batch-2" and the output 2
    And a fan-out of "process-batch" over batches 1, 2 and 3 into "merge-results"
    And each branch has the idempotency key "batch-" followed by its batch number
    When the fan-out is enqueued
    And all batch jobs finish
    Then "process-batch" ran 3 times in all
    And "merge-results" runs once with the outputs 1, 2 and 3

  Scenario: A fan-out whose every branch reuses a succeeded job merges at once
    Given "process-batch" succeeded for batches 1, 2 and 3 with the idempotency keys "batch-1", "batch-2" and "batch-3"
    And a fan-out of "process-batch" over batches 1, 2 and 3 into "merge-results"
    And each branch has the idempotency key "batch-" followed by its batch number
    When the fan-out is enqueued
    Then "merge-results" runs once with the outputs 1, 2 and 3
    And "process-batch" ran 3 times in all

  Scenario: A branch whose key names a running job waits for it
    Given "process-batch" is running for batch 2 with the idempotency key "batch-2"
    And a fan-out of "process-batch" over batches 1, 2 and 3 into "merge-results"
    And each branch has the idempotency key "batch-" followed by its batch number
    When the fan-out is enqueued
    And batches 1 and 3 succeed
    Then "merge-results" has not run
    When the running job of batch 2 succeeds with the output 2
    Then "merge-results" runs once with the outputs 1, 2 and 3

  Scenario: A branch whose key names a dead-lettered job fails the fan-in
    Given "process-batch" was dead-lettered for batch 2 with the idempotency key "batch-2"
    And a fan-out of "process-batch" over batches 1, 2 and 3 into "merge-results"
    And the fan-in policy is "AllMustSucceed"
    And each branch has the idempotency key "batch-" followed by its batch number
    When the fan-out is enqueued
    And batches 1 and 3 succeed
    Then "merge-results" does not run
    And the fan-out state is "Failed" with the branch of batch 2 identified

  Scenario: Two branches with the same key are refused
    Given a fan-out of "process-batch" over batches 1, 2 and 3 into "merge-results"
    And batches 2 and 3 have the idempotency key "same"
    When the fan-out is enqueued
    Then the fan-out is refused with "CRN-INVALID-REQUEST" and the message "branches[2]: the idempotency key same is already used by branches[1]"
    And no job is stored

  Scenario: A branch key under the reserved prefix is refused
    Given a fan-out of "process-batch" over batches 1, 2 and 3 into "merge-results"
    And batch 1 has the idempotency key "cronlyn-fan-out:mine"
    When the fan-out is enqueued
    Then the fan-out is refused with "CRN-INVALID-REQUEST" and the message "branches[0]: idempotency keys starting with cronlyn- are reserved"
    And no job is stored

  Scenario: A branch tag that looks like a secret refuses the whole fan-out
    Given a fan-out of "process-batch" over batches 1, 2 and 3 into "merge-results"
    And batch 3 has the tag "token" set to "ghp_0123456789abcdefghijklmnopqrstuvwxyzAB"
    When the fan-out is enqueued
    Then the fan-out is refused with "CRN-INVALID-REQUEST"
    And no job is stored

  Scenario: Branches without options keep today's keys
    Given a fan-out of "process-batch" over batches 1, 2 and 3 into "merge-results"
    When the fan-out is enqueued
    Then the job of batch 1 has the idempotency key "cronlyn-fan-out:" followed by the fan-out id and ":0"

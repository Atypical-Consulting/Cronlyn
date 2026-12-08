@v2
Feature: Large fan-outs
  As a developer who fans out tens of thousands of short branches
  I want the fan-in to cost a bounded amount of work per branch
  So that a large fan-out settles in minutes on SQLite, not in hours

  # Scenarios run the engine on in-memory storage with FakeTimeProvider, behind a storage decorator that counts the job
  # rows each call reads. "process-batch" returns its batch number; "merge-results" records its payload.

  Scenario: Ten thousand branches finishing in the same second need one fan-in check
    Given a fan-out of "process-batch" over 10,000 batches into "merge-results" with the policy "AllComplete"
    When all 10,000 batch jobs succeed within the same second
    Then the branch executions enqueued 1 fan-in check
    And "merge-results" runs once

  Scenario: A fan-in check reads counters, not branches
    Given a fan-out of "process-batch" over 10,000 batches into "merge-results" with the policy "AllComplete"
    When batch 1 succeeds
    And the fan-in check runs
    Then the fan-in check read 0 job rows
    And the fan-out has 1 succeeded, 0 failed and 9,999 waiting branches

  Scenario: The fan-out counts failed branches and names them
    Given a fan-out of "process-batch" over 10,000 batches into "merge-results" with the policy "AllComplete"
    When batch 7 is dead-lettered and the 9,999 other batch jobs succeed
    Then the fan-out state is "Succeeded" with 9,999 succeeded and 1 failed branches
    And the failed branches list the job of batch 7

  Scenario: The merge job can take counts instead of outputs
    Given a fan-out of "process-batch" over 10,000 batches into "count-results" with the policy "AllComplete" and the outputs "Counts"
    When all 10,000 batch jobs succeed
    Then "count-results" runs once with 10,000 succeeded and 0 failed for that fan-out
    And its payload is shorter than 200 bytes

  Scenario: The branches of a fan-out are read page by page
    Given a fan-out of "process-batch" over 10,000 batches into "count-results" with the policy "AllComplete" and the outputs "Counts"
    And all 10,000 batch jobs succeeded
    When its branches are read in pages of 1,000
    Then 10 pages are returned
    And the first page holds batches 1 to 1,000 with their outputs

  Scenario: Pages of more than 1,000 branches are refused
    Given a fan-out of "process-batch" over 1,000 batches into "count-results" with the policy "AllComplete" and the outputs "Counts"
    And all 1,000 batch jobs succeeded
    When its branches are read in pages of 1,001
    Then the read is refused

  Scenario: A small fan-out still merges with its outputs
    Given a fan-out of "process-batch" over 10 batches into "merge-results" with the policy "AllComplete"
    When all 10 batch jobs succeed
    Then "merge-results" runs once with the 10 outputs

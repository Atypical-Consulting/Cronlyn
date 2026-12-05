@v1
Feature: Job chaining
  As a developer
  I want to run jobs one after another or in parallel
  So that multi-step processes are expressed in one place

  Scenario: Run a job after its parent succeeds
    Given a chain "import-catalog" then "rebuild-search-index"
    When "import-catalog" succeeds
    Then "rebuild-search-index" is enqueued with the output of "import-catalog" as its payload

  Scenario: Run a compensation job when a step fails
    Given a chain "reserve-stock" then "charge-card" with compensation "release-stock"
    When "charge-card" is dead-lettered
    Then "release-stock" is enqueued

  @v2
  Scenario: Fan out and fan in
    Given a workflow that splits a catalog into 10 batches processed in parallel
    When all 10 batch jobs succeed
    Then "merge-results" runs once with the 10 outputs

  @v2
  Scenario: Fail the fan-in when one branch fails
    Given a workflow that splits a catalog into 10 batches processed in parallel
    And the fan-in policy is "AllMustSucceed"
    When 1 of the 10 batch jobs is dead-lettered
    Then "merge-results" does not run
    And the workflow state is "Failed" with the failing branch identified

  @v2
  Scenario Outline: A branch that ends without running still settles the fan-out
    Given a workflow that splits a catalog into 10 batches processed in parallel
    And batch jobs expire 2 hours after they are enqueued
    And batch 3 fails its first attempt and is retried 3 hours later
    And the 9 other batch jobs have succeeded
    When batch 3 is <ended> while it waits for its retry
    Then "merge-results" does not run
    And the workflow state is "Failed" with the <ended> branch identified

    Examples:
      | ended     |
      | cancelled |
      | expired   |
      | deleted   |

  @v2
  Scenario: Store the branches of a fan-out all together or not at all
    Given a workflow that splits a catalog into 10 batches processed in parallel
    When the storage refuses the 7th batch job while the fan-out is enqueued
    Then the fan-out is refused
    And none of the 10 batch jobs is stored

  @v2
  Scenario: Cancel a whole fan-out
    Given a workflow that splits a catalog into 10 batches processed in parallel
    And at most 3 batch jobs run at once
    And 3 batch jobs are running and 7 are waiting
    When the fan-out is cancelled
    Then the 7 waiting batch jobs are cancelled without running
    And the 3 running batch jobs are asked to stop and end cancelled
    And "merge-results" does not run
    And the fan-out state is "Cancelled"

  @v2
  Scenario: Delete a finished fan-out's state with the finished executions
    Given a workflow that splits a catalog into 10 batches processed in parallel
    When all 10 batch jobs succeed
    Then "merge-results" runs once with the 10 outputs
    When the clock advances by 29 days
    Then the fan-out state is "Succeeded"
    When the clock advances by 2 days
    Then the fan-out is no longer stored

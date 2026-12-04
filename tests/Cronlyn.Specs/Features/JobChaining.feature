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

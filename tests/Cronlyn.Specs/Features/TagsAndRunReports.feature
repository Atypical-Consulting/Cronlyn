@v1
Feature: Tags and run reports
  As an operator
  I want to label jobs with business keys and to read what each run did
  So that I can find the job for an order and see a run's outcome at a glance

  Scenario: Tag a job when it is enqueued
    When "charge-order" is enqueued with the tags "order" = "981" and "customer" = "42"
    Then the stored job carries the tags "order" = "981" and "customer" = "42"

  Scenario: Find jobs by tag
    Given these jobs:
      | job          | tags                   |
      | charge-order | order=981, customer=42 |
      | charge-order | order=982, customer=42 |
      | send-receipt | order=981              |
    When I query the jobs tagged "order" = "981" through IJobScheduler
    Then exactly 2 jobs are returned: the "charge-order" job and the "send-receipt" job tagged "order" = "981"
    When I query the jobs tagged "order" = "981" and "customer" = "42" through IJobScheduler
    Then exactly 1 job is returned: the "charge-order" job tagged "order" = "981"

  Scenario: Page through tagged jobs
    Given 120 jobs of "charge-order" tagged "customer" = "42" and 30 tagged "customer" = "7"
    When I query the jobs tagged "customer" = "42" through IJobScheduler, 50 per page, following the cursor to the last page
    Then I have seen the 120 jobs tagged "customer" = "42" once each and none of the others

  Scenario: Continuations and compensations inherit their parent's tags
    Given "charge-order" was enqueued with the tag "order" = "981" in a chain followed by "send-receipt"
    When "charge-order" succeeds
    Then the "send-receipt" job carries the tag "order" = "981"

  Scenario: A debounce replaces the waiting job's tags
    Given "reindex-document" was scheduled in 30 seconds with debounce key "doc-42" and the tag "editor" = "alice"
    When "reindex-document" is scheduled in 30 seconds with debounce key "doc-42" and the tag "editor" = "bob", 10 seconds later
    Then no new job is created
    And the waiting job carries the tag "editor" = "bob" and no other tag

  Scenario: Replay the dead-lettered jobs of one order
    Given these dead-lettered jobs:
      | job          | tags      |
      | charge-order | order=981 |
      | send-receipt | order=981 |
      | charge-order | order=982 |
    When I retry the dead-lettered jobs tagged "order" = "981" through IJobScheduler
    Then 2 jobs are replayed with a fresh retry budget
    And the job tagged "order" = "982" is left as it is

  Scenario Outline: Refuse an invalid tag
    When "charge-order" is enqueued with the tag "<key>" = "<value>"
    Then the call throws a CronlynException with code "CRN-INVALID-REQUEST" whose message names the tag "<key>"
    And no job of "charge-order" is stored

    Examples:
      | key                                                               | value                                                                                                                                                                                                     |
      | order:id                                                          | 981                                                                                                                                                                                                       |
      | cronlyn.x                                                         | 1                                                                                                                                                                                                         |
      | order                                                             |                                                                                                                                                                                                           |
      | aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa | 1                                                                                                                                                                                                         |
      | order                                                             | vvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvv |
      | api_key                                                           | sk-live-0123456789abcdefghij                                                                                                                                                                              |

  Scenario: Accept a tag at the length limits
    When "charge-order" is enqueued with a tag whose key has 64 characters and whose value has 200 characters
    Then the stored job carries that tag

  Scenario: Refuse more than 20 tags on a job
    When "charge-order" is enqueued with 21 tags
    Then the call throws a CronlynException with code "CRN-INVALID-REQUEST" whose message says a job holds at most 20 tags
    And no job of "charge-order" is stored

  Scenario: Report a summary and named metrics for a run
    Given "import-catalog" sets its run summary to "Imported 1200 rows, skipped 3" and the metrics "rows" = 1200 and "skipped" = 3
    When "import-catalog" is enqueued
    Then its attempt 1 carries the summary "Imported 1200 rows, skipped 3" and the metrics "rows" = 1200 and "skipped" = 3

  Scenario: A failed attempt keeps its report
    Given "import-catalog" sets its run summary to "Stopped at row 800" and the metric "rows" = 800, then throws an HttpRequestException
    And "import-catalog" has a retry policy of 1 attempt
    When "import-catalog" is enqueued
    Then its attempt 1 is "Failed" and carries the summary "Stopped at row 800" and the metric "rows" = 800

  Scenario: Redact a run summary when it is saved
    Given "import-catalog" sets its run summary to "Connected with Password=hunter2; imported 12 rows"
    When "import-catalog" is enqueued
    Then its attempt 1 carries the summary "Connected with Password=[REDACTED]; imported 12 rows"

  Scenario: Cut a long run summary
    Given "import-catalog" sets its run summary to a text of 1500 characters
    When "import-catalog" is enqueued
    Then its attempt 1 carries the first 1000 characters of that text as its summary

@v1
Feature: Observability
  As an operator
  I want traces, metrics and logs out of the box
  So that I can monitor jobs in my existing tools

  Scenario: Link a job trace to the request that enqueued it
    Given a job is enqueued while the current trace id is "4bf92f3577b34da6a3ce929d0e0e4736"
    When the job runs later on another node
    Then the job span has a link to trace "4bf92f3577b34da6a3ce929d0e0e4736"

  Scenario: Publish standard metrics
    When jobs run
    Then the meter "Cronlyn" publishes "cronlyn.jobs.executed", "cronlyn.jobs.failed", "cronlyn.jobs.duration" and "cronlyn.queue.depth"
    And each metric is tagged with the job name and the queue

  Scenario: Expose health checks
    Given Cronlyn health checks are registered
    When the storage provider is unreachable
    Then the "cronlyn-storage" health check reports "Unhealthy"

  Scenario: Structured logs per execution
    When a job logs through ILogger
    Then each log entry includes the job id, job name and attempt number

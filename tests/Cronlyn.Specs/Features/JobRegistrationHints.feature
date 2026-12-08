@v1
Feature: Job registration hints
  As a .NET developer
  I want the not-registered errors to name the method the generator really emits
  So that following the hint compiles, even with warnings as errors

  # Runs in memory against the real scheduler with a FakeTimeProvider; the job classes are fixtures of the specs project.

  Scenario: The hint for a class ending in Job counts the suffix once
    Given a job class "PipelineJob" that is not registered
    When the job is enqueued
    Then the call fails with "PipelineJob is not registered. Call cronlyn.AddPipelineJob()."

  Scenario: The hint for a class named Job keeps the suffix
    Given a job class "Job" that is not registered
    When the job is enqueued
    Then the call fails with "Job is not registered. Call cronlyn.AddJobJob()."

  Scenario: The hint for a class without the suffix adds it
    Given a job class "SendWelcomeEmail" that is not registered
    When the job is enqueued
    Then the call fails with "SendWelcomeEmail is not registered. Call cronlyn.AddSendWelcomeEmailJob()."

  Scenario: The hint for a chain step uses the same rule
    Given a job class "PipelineJob" that is not registered
    When a chain with that job as its step is enqueued
    Then the call fails with "PipelineJob is not registered. Call cronlyn.AddPipelineJob()."

  Scenario: The tool hint for a job that is not allowed as a tool uses the same rule
    Given a job class "PipelineJob" registered without AllowAsTool
    When the job is exposed as an AI function
    Then the call fails with "Job 'pipeline' is not allowed as a tool for an LLM."
    And the fix reads "Call job.AllowAsTool(\"<what the job does>\") in its registration (cronlyn.AddPipelineJob)."

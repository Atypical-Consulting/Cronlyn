@v2 @ai
Feature: Batch LLM processing
  As a developer
  I want to send large volumes of prompts through provider batch APIs
  So that I pay less for work that is not urgent

  Scenario: Group LLM jobs into a provider batch
    Given 500 "classify-review" jobs are enqueued with mode "Batch"
    And the provider supports a batch API
    When the batch window of 10 minutes closes
    Then the jobs are sent as one provider batch
    And each job completes when its result is available

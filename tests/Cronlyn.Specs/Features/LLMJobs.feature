@v1 @ai
Feature: LLM jobs
  As a developer
  I want LLM calls to run as background jobs with budgets and rate limits
  So that AI workloads are reliable and costs stay under control

  # Every scenario runs against a fake IChatClient (scripted responses, token usage and errors)
  # and a FakeTimeProvider. No scenario calls a real provider.

  Scenario: Run an LLM job through IChatClient
    Given an IChatClient is registered for the model alias "default"
    And a job "summarize-ticket" of type LlmJob<TicketPayload, TicketSummary>
    When the job runs
    Then the model output is parsed into a TicketSummary object
    And the job result stores the input tokens, output tokens and model name

  Scenario: Retry when the structured output is invalid
    Given "summarize-ticket" expects JSON matching the TicketSummary schema
    When the model returns invalid JSON on every call
    Then the call is retried 2 times with the validation error added to the prompt
    And the job moves to "DeadLettered" with code "CRN-LLM-INVALID-OUTPUT"

  Scenario: Respect provider rate limits
    Given the provider returns HTTP 429 with a Retry-After header of 20 seconds
    When the job fails with that response
    Then the job is rescheduled in 20 seconds
    And the attempt does not count toward the retry limit
    And other jobs using the same chat client are held back for 20 seconds

  Scenario: Wait at least 1 second after a 429 whose Retry-After has elapsed
    Given the provider returns HTTP 429 with a Retry-After header of 0 seconds
    When the job fails with that response
    Then the job is rescheduled in 1 second
    And the attempt does not count toward the retry limit

  Scenario: Wait the delay of the retry policy provider after a 429 without Retry-After
    Given the provider returns HTTP 429 without a Retry-After header
    And a retry policy provider answers 3 attempts with the delays 10 minutes for "summarize-ticket"
    When the job fails with that response
    Then the job is rescheduled in 600 seconds
    And the attempt does not count toward the retry limit

  Scenario: Stop a job throttled for too long
    Given the provider returns HTTP 429 with a Retry-After header of 20 seconds to every call
    When the job has been throttled for more than 1 hour in total
    Then the job moves to "DeadLettered" with code "CRN-LLM-RATE-LIMITED"

  Scenario: Throttle by tokens per minute
    Given the model alias "default" has a limit of 100000 tokens per minute
    When the calls of the current minute have used 100000 tokens
    Then the next jobs wait in the queue until the next minute instead of calling the provider

  Scenario: Apply the token limit per tenant
    Given the model alias "default" has a limit of 100000 tokens per minute per key "tenantId"
    And tenant "a" has used 100000 tokens in the current minute and has 1000 jobs waiting
    When tenant "b" enqueues 1 job
    Then the job of tenant "b" calls the provider in the current minute

  Scenario: Cap each call to the remaining token budget
    Given "summarize-ticket" has a budget of 4000 tokens per execution
    And the execution's calls have used 3000 tokens
    When the job makes another call
    Then the call's MaxOutputTokens is 1000

  Scenario: Stop at the token budget
    Given "summarize-ticket" has a budget of 4000 tokens per execution
    When the tokens used by this execution reach 4000
    Then the job moves to "DeadLettered" with code "CRN-LLM-BUDGET-EXCEEDED"
    And no further provider call is made for this execution

  Scenario: Enforce a daily cost limit
    Given a cost limit of 50 EUR per UTC day for the queue "ai"
    And the prices of each model are configured
    When the estimated cost of today's calls in the queue "ai" reaches 50 EUR
    Then jobs in the queue "ai" that have not started wait until the next UTC day
    And a "CostLimitReached" event is logged at warning level

  Scenario: Concurrent jobs cannot overspend the daily cost limit
    Given a cost limit of 1 EUR per UTC day for the queue "ai"
    And the prices of each model are configured
    And each call may produce 30000 output tokens and uses them all, for 0.30 EUR
    When 10 jobs in the queue "ai" call the model at the same time
    Then 4 calls are made, 1.20 EUR in all: the limit is exceeded by less than one call's estimate
    And the 6 other jobs wait until the next UTC day

  Scenario: Record the estimated cost of each call
    Given an IChatClient is registered for the model alias "default"
    And the model alias "default" costs 2.50 EUR per million input tokens and 10 EUR per million output tokens
    And a job "summarize-ticket" of type LlmJob<TicketPayload, TicketSummary>
    When the job runs
    Then the attempt's metadata records an estimated cost of "0.000125" "EUR"
    And today's LLM spend is 0.000125 EUR

  Scenario: Fall back to another model
    Given the model alias "default" falls back to "backup"
    When the primary provider is unavailable for 3 consecutive attempts
    Then the next attempt runs with the "backup" model
    And the fallback is recorded on the execution

  Scenario: Do not pay twice for a completed call
    Given "summarize-ticket" fails after the model's output arrives
    When the job fails before it completes
    And the job is retried
    Then the stored output is reused
    And the provider is not called again

  Scenario: Trace LLM calls with OpenTelemetry GenAI conventions
    When an LLM job runs
    Then the span includes the model name, input tokens and output tokens
    And the span is named "chat default", with "gen_ai.operation.name" "chat" and the job id in "cronlyn.job.id"
    And prompt and response content are not recorded unless RecordContent is enabled

  Scenario: Expose a job type as a tool for an LLM
    Given "generate-report" is allow-listed as a tool
    When I call AsAIFunction() on it
    Then I get an AIFunction whose JSON schema matches the job payload
    And calling the function enqueues the job and returns its id

  Scenario: Refuse to expose a job type that is not allow-listed
    Given "charge-order" is not allow-listed as a tool
    When I call AsAIFunction() on it
    Then it fails with code "CRN-LLM-TOOL-NOT-ALLOWED"

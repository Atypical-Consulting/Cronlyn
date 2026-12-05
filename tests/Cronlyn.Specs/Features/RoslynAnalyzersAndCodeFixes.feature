@v1 @ai
Feature: Roslyn analyzers and code fixes
  As a developer or a coding assistant
  I want mistakes caught at compile time with a suggested fix
  So that misuse never reaches production

  Scenario: Detect an invalid cron expression
    Given the code registers a job with cron "0 25 * * *"
    When the project is compiled
    Then the build fails with diagnostic "CRN010: Invalid cron expression, hour must be 0-23"

  Scenario: Detect a missing CancellationToken
    Given a job's ExecuteAsync calls an async method that accepts a CancellationToken without passing it
    When the project is compiled
    Then warning "CRN020: Pass the CancellationToken to support timeouts and cancellation" is reported
    And a code fix adds the token to the call

  Scenario: Detect a non-serializable payload
    Given a job payload contains a property of type Stream
    When the project is compiled
    Then the build fails with diagnostic "CRN030: Payload type must be JSON serializable"

  Scenario: Detect a delegate job whose lambda does not declare its parameter types
    Given the code registers the delegate job "send-sms" with the lambda "async (payload, context, cancellationToken) => await Task.CompletedTask"
    When the project is compiled
    Then the build fails with diagnostic "CRN040: A delegate job's lambda must declare its parameter types: (TPayload payload, JobContext context, CancellationToken cancellationToken)"

  Scenario: Detect a payload that does not match the job
    Given "send-welcome-email" takes a WelcomeEmailPayload
    And the code enqueues "send-welcome-email" with an OrderPayload
    When the project is compiled
    Then the build fails with diagnostic "CRN031: Payload type OrderPayload does not match job 'send-welcome-email', which expects WelcomeEmailPayload"

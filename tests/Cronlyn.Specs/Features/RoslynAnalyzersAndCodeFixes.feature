@v1 @ai
Feature: Roslyn analyzers and code fixes
  As a developer or a coding assistant
  I want mistakes caught at compile time with a suggested fix
  So that misuse never reaches production

  Scenario: Detect an invalid cron expression
    Given the code registers a job with cron "0 25 * * *"
    When the project is compiled
    Then the build fails with diagnostic "CRN010: Invalid cron expression, hour must be 0-23"

  Scenario: Detect two job classes whose registration methods would have the same name
    Given a job class "SendWelcomeEmail" in the namespace "Billing" named "billing-welcome"
    And a job class "SendWelcomeEmail" in the namespace "Marketing" named "marketing-welcome"
    When the project is compiled
    Then the build fails with diagnostic "CRN002: Job classes Billing.SendWelcomeEmail and Marketing.SendWelcomeEmail would generate the same method AddSendWelcomeEmailJob: give them different class names"
    And no generated code fails to compile

  Scenario Outline: Accept the cron forms Cronlyn reads
    Given the code registers a job with cron "<cron>"
    When the project is compiled
    Then the build succeeds without "CRN010"

    Examples:
      | cron               |
      | H H(0-5) * * *     |
      | H/15 * * * *       |
      | H(0-29)/10 * * * * |
      | 0 9 L * *          |
      | 0 9 LW * *         |
      | 0 9 15W * *        |
      | 0 18 * * 5L        |
      | 0 8 * * 1#2        |

  Scenario: Detect an invalid cron expression in a RecurringSchedule
    Given the code registers a job with the schedule new RecurringSchedule { Cron = "0 8 * * 1#6" }
    When the project is compiled
    Then the build fails with diagnostic "CRN010: Invalid cron expression, day of week has an invalid value '1#6'"

  Scenario: Detect a missing CancellationToken
    Given a job's ExecuteAsync calls an async method that accepts a CancellationToken without passing it
    When the project is compiled
    Then warning "CRN020: Pass the CancellationToken to support timeouts and cancellation" is reported
    And a code fix adds the token to the call

  Scenario: Detect a non-serializable payload
    Given a job payload contains a property of type Stream
    When the project is compiled
    Then the build fails with diagnostic "CRN030: Payload type must be JSON serializable"

  Scenario: Detect a payload that does not match the job
    Given "send-welcome-email" takes a WelcomeEmailPayload
    And the code enqueues "send-welcome-email" with an OrderPayload
    When the project is compiled
    Then the build fails with diagnostic "CRN031: Payload type OrderPayload does not match job 'send-welcome-email', which expects WelcomeEmailPayload"

  Scenario: Detect a payload that does not match the job of a recurring job
    Given "send-welcome-email" takes a WelcomeEmailPayload
    And the code adds the recurring job "welcome-42" of "send-welcome-email" with an OrderPayload
    When the project is compiled
    Then the build fails with diagnostic "CRN031: Payload type OrderPayload does not match job 'send-welcome-email', which expects WelcomeEmailPayload"

  Scenario: Detect a payload that does not match the job added to a DbContext
    Given "send-welcome-email" takes a WelcomeEmailPayload
    And the code adds "send-welcome-email" to its DbContext with an OrderPayload
    When the project is compiled
    Then the build fails with diagnostic "CRN031: Payload type OrderPayload does not match job 'send-welcome-email', which expects WelcomeEmailPayload"

  Scenario: Detect a payload that does not match the job of a batch request
    Given "send-welcome-email" takes a WelcomeEmailPayload
    And the code builds a batch request for "send-welcome-email" with an OrderPayload
    When the project is compiled
    Then the build fails with diagnostic "CRN031: Payload type OrderPayload does not match job 'send-welcome-email', which expects WelcomeEmailPayload"

  Scenario: A job class whose name ends in Job does not get a doubled suffix
    Given a class "PipelineJob" implementing IJob<WelcomeEmailPayload>
    And the class is marked with [CronlynJob("pipeline")]
    When the project is compiled
    Then a generated method "AddPipelineJob" exists on the Cronlyn builder
    And the generated method "AddPipelineJobJob" is obsolete with the message "Use AddPipelineJob; AddPipelineJobJob will be removed in a later version."

  Scenario: A class named Job keeps the suffix
    Given a class "Job" implementing IJob<WelcomeEmailPayload>
    And the class is marked with [CronlynJob("job")]
    When the project is compiled
    Then a generated method "AddJobJob" exists on the Cronlyn builder

  Scenario: Detect a class with and a class without the Job suffix that would generate the same method
    Given a job class "Pipeline" in the namespace "Billing" named "billing-pipeline"
    And a job class "PipelineJob" in the namespace "Marketing" named "marketing-pipeline"
    When the project is compiled
    Then the build fails with diagnostic "CRN002: Job classes Billing.Pipeline and Marketing.PipelineJob would generate the same method AddPipelineJob: give them different class names"
    And no generated code fails to compile

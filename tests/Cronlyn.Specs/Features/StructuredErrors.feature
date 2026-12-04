@v1 @ai
Feature: Structured errors
  As a developer or an agent
  I want every error to carry a stable code and a fix
  So that it can be handled by code and explained by an AI

  Scenario: Errors include a code, a message, a fix and a documentation link
    When I parse the schedule "twice a month"
    Then a CronlynException is thrown with code "CRN-SCHED-AMBIGUOUS"
    And it has a human message, a suggested fix and the help link "https://cronlyn.dev/errors/CRN-SCHED-AMBIGUOUS"

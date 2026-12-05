@v1
Feature: Security
  As an operator
  I want one permission model for the dashboard and the MCP server, fed by any authentication scheme
  So that I grant access once and every action is checked on the server

  Scenario: A mapped role grants the dashboard's actions
    Given the security maps the role "ops-admin" to "jobs:read, jobs:write"
    And "sync-invoices" is dead-lettered
    When a user in the role "ops-admin" retries "sync-invoices" from the dashboard
    Then a new attempt is enqueued
    And a signed-in user in no mapped role is refused the dashboard with HTTP 403

  Scenario: A mapped scope grants an MCP permission
    Given the security maps the scope "cronlyn.write" to "jobs:read, jobs:write"
    And "sync-invoices" is dead-lettered
    And the agent's token carries the scope "cronlyn.write"
    When the agent calls "retry_job" for "sync-invoices"
    Then a new attempt is enqueued

  Scenario: An agent signs in with an API key
    Given the API key "ci-pipeline" is configured by its SHA-256 hash with "jobs:read, jobs:write"
    And "sync-invoices" is dead-lettered
    When a client calls "retry_job" for "sync-invoices" with the key "ci-pipeline" in the "X-Api-Key" header
    Then a new attempt is enqueued
    And the audit log records the actor "api-key:ci-pipeline"
    And the key appears neither in the logs nor in the audit log

  Scenario: A revoked API key is refused
    Given the API key "ci-pipeline" is configured by its SHA-256 hash with "jobs:read"
    When "ci-pipeline" is removed from the configuration
    And a client sends an MCP request with the key "ci-pipeline" as a bearer token
    Then the request is refused with HTTP 401

  Scenario: Rotate an API key with two active keys
    Given the API key "ci-2026-11" is configured by its SHA-256 hash with "jobs:read"
    And the API key "ci-2026-12" is configured by its SHA-256 hash with "jobs:read"
    Then both keys are accepted, as a bearer token and in the "X-Api-Key" header
    When "ci-2026-11" is removed from the configuration
    Then the key "ci-2026-11" is refused with HTTP 401 and the key "ci-2026-12" is still accepted

  Scenario: An Authorize rule denies an action on a billing job from the dashboard and MCP, and hides it from lists
    Given the security maps the role "ops" to all permissions
    And an Authorize rule refuses jobs in the queue "billing" to users outside the role "finance"
    And "charge-card" in the queue "billing" is dead-lettered
    And "sync-invoices" in the queue "default" is dead-lettered
    When a user in the role "ops" retries "charge-card" from the dashboard
    Then the dashboard refuses it
    When an agent in the role "ops" calls "retry_job" for "charge-card"
    Then the call is refused with code "CRN-FORBIDDEN"
    And both refusals are recorded in the audit log
    And "charge-card" is still dead-lettered
    And the dashboard's executions and "list_jobs" show "sync-invoices" but not "charge-card"

  Scenario: An Authorize rule applies to approvals decided in code
    Given the security maps the role "approver" to "approvals:decide"
    And an Authorize rule refuses jobs in the queue "billing" to users outside the role "finance"
    And an approval request for "delete_job" on "charge-card" in the queue "billing" is pending
    When a user in the role "approver" approves it with ApprovalService
    Then the approval is refused with code "CRN-APPROVAL-FORBIDDEN"
    And the request is still pending and the refusal is recorded in the audit log

  Scenario: Without security configuration the defaults are unchanged
    Given no security is configured
    Then the dashboard answers local requests and refuses remote ones
    And an authenticated agent can call "list_jobs" but "retry_job" is refused with code "CRN-FORBIDDEN"
    And only a user in the role "CronlynApprover" can approve a request

  Scenario: Turnkey OpenID Connect sign-in for the dashboard
    Given the security adds the OIDC preset "Entra" and maps the role "ops-admin" to "jobs:read"
    When an anonymous user opens "/cronlyn"
    Then they are redirected to the identity provider's sign-in page

  Scenario: An API key is refused by the dashboard when keys are the app's only scheme
    Given an app whose only authentication scheme is Cronlyn's API keys, with the key "ci-pipeline" for "jobs:read, jobs:write"
    When a client sends the key "ci-pipeline" to the dashboard, to an endpoint of the app, to the MCP endpoint and to the HTTP API
    Then the dashboard and the app's endpoint refuse it with HTTP 401
    And the MCP endpoint and the HTTP API accept it

  Scenario Outline: A request with forwarding headers is not treated as local
    Given no security is configured
    When a loopback request to "/cronlyn" carries the header "<header>: <value>"
    Then access is denied

    Examples:
      | header          | value          |
      | X-Forwarded-For | 127.0.0.1      |
      | X-Original-For  | 127.0.0.1:5000 |
      | Forwarded       | for=127.0.0.1  |

  Scenario: A request for a host name other than localhost is not treated as local
    Given no security is configured
    When a loopback request to "/cronlyn" carries the header "Host: rebind.attacker.example"
    Then access is denied

  Scenario: An open dashboard stops working once the app revokes its user
    Given the security maps the role "ops-admin" to "jobs:read, jobs:write"
    And the app revalidates dashboard users every minute with a check of its own
    And "sync-invoices" is dead-lettered
    And a user in the role "ops-admin" has the dashboard open
    When the app revokes the user
    And the clock advances by 1 minute
    Then the open dashboard refuses the user's retry of "sync-invoices"
    And it reloads the page so the user signs in again

  Scenario: An open dashboard stops working once its sign-in cookie expires
    Given the security maps the role "ops-admin" to "jobs:read, jobs:write"
    And "sync-invoices" is dead-lettered
    And a user in the role "ops-admin" whose sign-in cookie expires in 30 minutes has the dashboard open
    When the clock advances by 30 minutes
    Then the open dashboard refuses the user's retry of "sync-invoices"
    And it reloads the page so the user signs in again

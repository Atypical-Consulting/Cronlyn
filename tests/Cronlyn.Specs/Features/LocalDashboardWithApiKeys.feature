@v1
Feature: Local dashboard next to API keys
  As the owner of a local app with no sign-in that lets agents schedule jobs with API keys
  I want the dashboard to keep answering local requests
  So that adding an API key for an agent does not lock me out of my own dashboard

  # Scenarios run the app in a TestServer with in-memory storage; a local request comes from the loopback address
  # without an X-Forwarded-For header. The API key "crn_test_agent" is configured by its SHA-256.

  Scenario: The dashboard answers local requests when the local dashboard is kept
    Given the security has the API key "crn_test_agent" with the permissions "jobs:read, jobs:write"
    And the security keeps the local dashboard
    When a local request opens "/cronlyn"
    Then the dashboard answers 200

  Scenario: A remote request is still refused
    Given the security has the API key "crn_test_agent" with the permissions "jobs:read, jobs:write"
    And the security keeps the local dashboard
    When a request with the header "X-Forwarded-For" set to "203.0.113.7" opens "/cronlyn"
    Then the dashboard answers 403

  Scenario: Without the setting, an API key turns the local shortcut off as before
    Given the security has the API key "crn_test_agent" with the permissions "jobs:read, jobs:write"
    When a local request opens "/cronlyn"
    Then the request is challenged

  Scenario: The local dashboard does not open the MCP endpoint to local callers without a key
    Given the security has the API key "crn_test_agent" with the permissions "jobs:read, jobs:write"
    And the security keeps the local dashboard
    When a local request without a key calls the MCP tool "schedule_job"
    Then the call is refused with HTTP 401

  Scenario: Keeping the local dashboard together with a dashboard sign-in stops the app at startup
    Given the security keeps the local dashboard
    And the security signs dashboard users in with OpenID Connect
    When the app starts
    Then startup fails with the message "KeepLocalDashboard cannot be combined with a dashboard sign-in"

@v1
Feature: Dashboard shell
  As an operator
  I want every dashboard page one click away, with the same navigation, search and feedback on every page
  So that I reach any page, job or action quickly, on a desktop or on a phone

  # Components render with bUnit on the scenario's node (in-memory storage, FakeTimeProvider), inside DashboardLayout.
  # Addresses and redirects are requested over HTTP from the TestServer app on the same storage; a Location is compared
  # by its path and query, URL-decoded. Toasts are read from DaisyBlazor's ISnackbar. The real browser path
  # (Ctrl+K, Escape, focus) is covered by tests/Cronlyn.E2E.
  # Page lists are inclusive: each listed page is present, in that relative order, and other pages may sit between them.
  # The lots that add Factory floor, Workers and LLM usage add their row and their own nav scenario in their own feature
  # file, and never edit this one.

  Scenario: The sidebar groups every page under Monitor, Configure and Govern
    When an operator opens a dashboard page
    Then the sidebar lists at least these links, in this relative order:
      | group     | link         | address      |
      | Monitor   | Overview     | ./           |
      | Monitor   | Runs         | runs         |
      | Monitor   | Dead letters | dead-letters |
      | Configure | Schedules    | schedules    |
      | Configure | Queues       | queues       |
      | Configure | Alerts       | alerts       |
      | Govern    | Approvals    | approvals    |
      | Govern    | Audit log    | audit        |

  Scenario Outline: Each page has its own address under the dashboard's path
    When the browser loads "<address>"
    Then the page's heading is "<heading>" and the browser tab reads "<heading> · Cronlyn"
    And the sidebar marks "<heading>" as the current page

    Examples:
      | address               | heading      |
      | /cronlyn              | Overview     |
      | /cronlyn/runs         | Runs         |
      | /cronlyn/dead-letters | Dead letters |
      | /cronlyn/schedules    | Schedules    |
      | /cronlyn/queues       | Queues       |
      | /cronlyn/alerts       | Alerts       |
      | /cronlyn/approvals    | Approvals    |
      | /cronlyn/audit        | Audit log    |

  Scenario: The Dead letters page lists only dead-lettered executions
    Given these executions:
      | job           | state        |
      | sync-invoices | DeadLettered |
      | sync-invoices | Succeeded    |
      | heartbeat     | Enqueued     |
    When an operator opens the Dead letters page
    Then only the dead-lettered execution of "sync-invoices" is listed

  Scenario Outline: An old address of the filtered executions list leads to the page that now holds the list
    When the browser requests "<old address>"
    Then the dashboard answers 302 with the location "<new address>"

    Examples:
      | old address                                                                              | new address                                                                        |
      | /cronlyn?state=DeadLettered                                                              | /cronlyn/dead-letters                                                              |
      | /cronlyn?state=DeadLettered&name=sync-invoices&from=2026-12-04T11:00&to=2026-12-04T13:00 | /cronlyn/dead-letters?name=sync-invoices&from=2026-12-04T11:00&to=2026-12-04T13:00 |
      | /cronlyn?name=import-catalog&state=Enqueued&queue=bulk                                   | /cronlyn/runs?name=import-catalog&state=Enqueued&queue=bulk                        |
      | /cronlyn?tag=order:981&tag=customer:42                                                   | /cronlyn/runs?tag=order:981&tag=customer:42                                        |
      | /cronlyn?cursor=01a2465b0a8273c4                                                         | /cronlyn/runs?cursor=01a2465b0a8273c4                                              |

  Scenario: A job's page keeps its address
    Given "sync-invoices" is dead-lettered
    When the browser loads "/cronlyn/jobs/sync-invoices"
    Then the page's heading is "sync-invoices" and the browser tab reads "sync-invoices · Cronlyn"

  Scenario: An old address is not redirected before the user is signed in
    Given the security maps the role "ops-admin" to "jobs:read, jobs:write"
    When an anonymous user opens "/cronlyn?state=DeadLettered"
    Then access is denied

  Scenario: The sidebar counts runs and dead letters, from 1 000 up in metric form with the exact value on hover
    Given the storage holds 1197 succeeded executions of "heartbeat" and 3 dead-lettered executions of "sync-invoices"
    When an operator opens a dashboard page
    Then the sidebar's "Runs" count reads "1.2k" with the tooltip "1 200"
    And the sidebar's "Dead letters" count reads "3" without a tooltip, in the Dead-lettered colour

  Scenario: No dead letter shows a plain zero
    Given the storage holds 2 succeeded executions of "heartbeat" and 0 dead-lettered executions of "sync-invoices"
    When an operator opens a dashboard page
    Then the sidebar's "Dead letters" count reads "0" in the ordinary colour

  Scenario: A metric count keeps its point whatever the server's culture
    Given the server's culture is "fr-BE"
    And the storage holds 1197 succeeded executions of "heartbeat" and 3 dead-lettered executions of "sync-invoices"
    When an operator opens a dashboard page
    Then the sidebar's "Runs" count reads "1.2k" with the tooltip "1 200"

  Scenario: The sidebar counts schedules, queues, alert channels and pending approvals
    Given "nightly-report" runs with cron "0 2 * * *"
    And "heartbeat" runs with cron "* * * * *"
    And the queues are declared in the order "critical", "emails", "default"
    And a Slack channel "ops" and a webhook channel "pager" with fake webhooks
    And an approval request for "delete_job" on "nightly-report" is pending
    When an operator opens a dashboard page
    Then the sidebar's "Schedules" count reads "2"
    And the sidebar's "Queues" count reads "3"
    And the sidebar's "Alerts" count reads "2"
    And the sidebar's "Approvals" badge reads "1" with the label "1 pending"

  Scenario: The sidebar's counts follow the storage live
    Given the storage holds 0 succeeded executions of "heartbeat" and 3 dead-lettered executions of "sync-invoices"
    And an operator has a dashboard page open
    When 1 more execution of "sync-invoices" is dead-lettered
    Then within the next refresh the sidebar's "Dead letters" count reads "4"

  Scenario: Counts that would reveal hidden jobs are left out
    Given the security maps the role "ops" to all permissions
    And an Authorize rule refuses jobs in the queue "billing" to users outside the role "finance"
    And "charge-card" in the queue "billing" is dead-lettered
    When a user in the role "ops" opens a dashboard page
    Then the sidebar shows no count next to "Runs" and "Dead letters"

  Scenario: A user who may not change jobs is told so in the sidebar
    Given the security maps the role "viewer" to "jobs:read"
    When a user in the role "viewer" opens a dashboard page
    Then the sidebar's footer says "Read only: you lack jobs:write"

  Scenario: The top bar holds the search, the live indicator and the theme toggle
    When an operator opens a dashboard page
    Then the top bar holds the button "Search jobs, pages" with the keyboard shortcuts "Meta+K Control+K"
    And the top bar's connection indicator reads "Live"
    And the top bar holds the theme toggle

  Scenario Outline: On a phone a bottom tab bar reaches the four busiest pages and More
    Given the storage holds 0 succeeded executions of "heartbeat" and <dead> dead-lettered executions of "sync-invoices"
    When an operator opens a dashboard page
    Then the tab bar links "Overview" to "./", "Runs" to "runs", "Dead letters" to "dead-letters" and "Schedules" to "schedules"
    And the "Dead letters" tab shows <dot>
    And the tab bar ends with the button "More", which controls the sidebar's menu

    Examples:
      | dead | dot           |
      | 0    | no dot        |
      | 3    | the dot "3"   |
      | 120  | the dot "99+" |

  Scenario: More opens the full menu on a phone
    When an operator opens a dashboard page and clicks "More"
    Then "More" is expanded and the sidebar's menu is open
    When they click "More" again
    Then "More" is collapsed and the sidebar's menu is closed

  Scenario: The command palette lists the pages first when nothing is typed
    When an operator opens the command palette
    Then it lists at most 8 results, all marked "Page"
    And they include "Overview", "Runs" and "Dead letters", in that relative order, with "Overview" first
    And "Overview" is selected

  Scenario Outline: Every page can be found in the command palette
    When an operator opens the command palette and types "<typed>"
    Then it lists the page "<page>", marked "Page", linking to "<address>"

    Examples:
      | typed     | page      | address   |
      | sched     | Schedules | schedules |
      | queue     | Queues    | queues    |
      | alert     | Alerts    | alerts    |
      | approv    | Approvals | approvals |
      | audit     | Audit log | audit     |

  Scenario: Search a job from the command palette
    Given "nightly-report" runs with cron "0 2 * * *"
    And "sync-invoices" is dead-lettered
    When an operator opens the command palette and types "sync"
    Then it lists only the job "sync-invoices", marked "Job", linking to "jobs/sync-invoices"

  Scenario: Search a page from the command palette, whatever the case
    When an operator opens the command palette and types "DEAD"
    Then it lists only the page "Dead letters", marked "Page", linking to "dead-letters"

  Scenario: The command palette finds a job known only from storage
    Given these executions:
      | job            | state    |
      | import-catalog | Enqueued |
    When an operator opens the command palette and types "import"
    Then it lists only the job "import-catalog", marked "Job", linking to "jobs/import-catalog"

  Scenario: Move through the command palette with the arrow keys and open with Enter
    When an operator opens the command palette
    And they press the down arrow twice
    Then "Dead letters" is selected, linking to "dead-letters"
    When they press Enter
    Then the dashboard goes to "dead-letters" and the command palette is closed

  Scenario: The command palette says when nothing matches
    When an operator opens the command palette and types "zzz"
    Then it says "No match"

  Scenario: The command palette does not offer a job a rule hides
    Given the security maps the role "ops" to all permissions
    And an Authorize rule refuses jobs in the queue "billing" to users outside the role "finance"
    And "charge-card" in the queue "billing" is dead-lettered
    When a user in the role "ops" opens the command palette and types "charge"
    Then it says "No match"

  Scenario: A queue opens in a side sheet
    Given the current time is 2026-12-04T10:00:00Z
    And the queues are declared in the order "critical", "emails", "default"
    And the queue "emails" is paused with the reason "Mail provider outage"
    When the clock advances by 2 hours
    And an operator opens the Queues page
    Then the queue "emails" is a button that opens the side sheet titled "emails"
    And that sheet shows "Paused", the priority "2 of 3" and "Paused by code 2 h ago: Mail provider outage"
    And that sheet offers "Resume queue" and links "All runs in emails" to "runs?queue=emails"

  Scenario: A side sheet is a modal dialog with a Close button
    Given the queues are declared in the order "critical", "emails", "default"
    When an operator opens the Queues page and clicks the queue "emails"
    Then a modal dialog titled "emails" is open, with a "Close" button
    When they click "Close" in that dialog
    Then no dialog is open

  Scenario: Pausing a queue offers Resume in the toast, never an undo
    Given "send-newsletter" runs on the queue "emails"
    When an operator pauses the queue "emails" from the Queues page
    Then a toast says "Paused emails. Running jobs finish; nothing new is claimed." and offers "Resume"
    And no button on the page reads "Undo"
    When they click "Resume" in the toast
    Then the queue "emails" is no longer paused
    And the audit log records "resume-queue" of "emails" by the operator
    And a toast says "Resumed queue: emails." and offers nothing

  Scenario: Resuming a queue offers Pause again in the toast
    Given the queue "emails" is paused with the reason "Mail provider outage"
    When an operator resumes the queue "emails" from the Queues page
    Then a toast says "Resumed emails." and offers "Pause again"

  Scenario: A toast stays 6 seconds
    Given "send-newsletter" runs on the queue "emails"
    When an operator pauses the queue "emails" from the Queues page
    Then the toast "Paused emails. Running jobs finish; nothing new is claimed." is given 6 seconds on screen

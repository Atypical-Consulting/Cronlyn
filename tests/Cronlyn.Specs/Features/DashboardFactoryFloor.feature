@v1
Feature: Dashboard factory floor
  As an operator
  I want the queues, workers, shipped jobs and dead letters drawn as a factory floor
  So that I see at a glance where work flows and where it piles up, and open any part of it in one click

  # The scenarios render the dashboard with bUnit and TestHost (DashboardDriver) on the in-memory storage; a FakeTimeProvider drives
  # the one-second poll. The scene's JavaScript module is faked through bUnit's JSInterop: "the scene receives" reads the JSON frame
  # the component passes to update(), "the browser has no WebGL" and "the browser asks for reduced motion" set what the fake mount()
  # reports, and "the scene reports" calls the component back as the module does.
  # Only these behaviours happen in the browser alone and are checked outside this file, by node tests/js/scene-layout.check.mjs
  # (the layout; a pallet's arriving crates counted as on their way before the frame that brings them draws, so a pallet at 49 shows 50
  # once, not 51; the flow's rate: the last minute of a frame's crates to the shipping belt, by belt, at 0.4 to 3 crates a second while
  # anything shipped and none when nothing did) and in a real browser (scene/scene.js): a scene closed while three.js loads frees its renderer; a drag of more than 5 px never opens a sheet; at the reset view the camera
  # refits up to three passes so every label stays inside the scene (skipped under 520 px, where colliding labels hide); after a
  # camera move, labels follow it and hide while they would cover another label or leave the view; while the live connection is lost
  # the scene stills and dims (no circuit is left to observe it).

  Background:
    Given the current time is 2026-12-04T10:00:00Z

  Scenario: Open the factory floor at its own address
    When an operator opens "/cronlyn/floor"
    Then the page is titled "Factory floor · Cronlyn" with the heading "Factory floor"
    And the scene's camera toolbar offers "Turn left", "Turn right", "Zoom in", "Zoom out" and "Reset the view"
    And the scene's drawing is hidden from assistive technology
    And the scene imports its module from "./_content/Cronlyn.Dashboard/scene/scene.js"
    When an operator opens "/cronlyn"
    Then the scene has no camera toolbar

  Scenario: The factory floor is one click from every page
    When an operator opens "/cronlyn"
    Then the sidebar lists "Factory floor" linking to "/cronlyn/floor"
    And the palette lists the page "Factory floor" linking to "/cronlyn/floor"
    And the Queues panel's "Open the factory floor" button links to "/cronlyn/floor"
    When they open "/cronlyn/floor"
    Then the sidebar marks "Factory floor" as the current page

  Scenario Outline: The camera toolbar turns, zooms and resets the view
    When an operator opens "/cronlyn/floor" and clicks "<button>" in the camera toolbar
    Then the scene is asked to move its camera "<move>"

    Examples:
      | button         | move  |
      | Turn left      | left  |
      | Turn right     | right |
      | Zoom in        | in    |
      | Zoom out       | out   |
      | Reset the view | reset |

  Scenario: Without WebGL the scene draws its 2D plan, with the same labels and no camera toolbar
    And the browser has no WebGL
    And the queues "critical" and "default", highest priority first
    When an operator opens "/cronlyn/floor"
    Then the scene is marked as drawn in 2D
    And the scene has no camera toolbar
    And the scene has the belt labels "critical" "0 waiting" and "default" "0 waiting", each name a button
    When they click the belt label "default"
    Then the queue sheet of "default" opens

  Scenario: When the 3D renderer fails to start, the scene falls back to its 2D plan
    And the queue "default"
    When an operator opens "/cronlyn/floor"
    And the scene reports that its 3D renderer could not start
    Then the scene is marked as drawn in 2D
    And the scene has no camera toolbar

  Scenario: A scene module that fails to start leaves the page and its labels working
    And the scene's module fails to start
    And the queue "default"
    When an operator opens "/cronlyn/floor"
    Then the scene has the belt labels "default" "0 waiting"
    When they click the belt label "default"
    Then the queue sheet of "default" opens

  Scenario: Under reduced motion the scene draws a still frame and moves no crate, and the counts stay exact
    And the browser asks for reduced motion
    And the queue "default"
    And an operator has "/cronlyn/floor" open
    When 3 executions of "default" succeed and the clock advances by 1 second
    Then the scene receives a still frame with no crate
    And the shipping label reads "Shipped" "3 succeeded"
    When the scene reports that the browser no longer asks for reduced motion
    And 1 execution of "default" succeeds and the clock advances by 1 second
    Then the scene receives a moving frame with 1 crate from "queue:0" to the shipping belt

  Scenario: A click on an object in the scene opens the same sheet as its label
    And the queues "critical" and "default", highest priority first
    And 9 dead-lettered executions of "charge-legacy-gateway" whose last attempt threw "System.TimeoutException"
    When an operator opens "/cronlyn/floor"
    And the scene reports a click on "queue:1"
    Then the queue sheet of "default" opens
    When the scene reports a click on "pallet:0"
    Then a sheet opens with the title "TimeoutException"

  Scenario: Each queue is a belt, highest priority first, with its backlog
    And the queues "critical", "default" and "emails", highest priority first
    And 3 jobs wait in "critical", 14 in "default" and none in "emails"
    And "alice@example.com" paused the queue "emails" with the reason "Mail provider outage"
    And the clock advances by 2 hours
    When an operator opens "/cronlyn/floor"
    Then the scene has the belt labels "critical" "3 waiting", "default" "14 waiting" and "emails" "Paused"
    And each belt label's name is a button
    And the "Paused" chip of "emails" has the title "Paused by alice@example.com 2 h ago: Mail provider outage"
    And the scene receives the belts "queue:0" with 3 waiting, "queue:1" with 14 waiting and "queue:2" paused with 0 waiting

  Scenario: The overview shows at most 5 belts and 4 machines, the floor page up to 12 of each
    And the queues "q1", "q2", "q3", "q4", "q5", "q6" and "q7", highest priority first
    And the live workers "node-1", "node-2", "node-3", "node-4", "node-5" and "node-6", none running a job
    When an operator opens "/cronlyn"
    Then the scene has 5 belt labels and the link "+3 queues" to the Queues page
    And the scene has the label "6 live workers" "0 running" in place of a label per machine
    And the scene receives 5 belts and 4 machines
    When an operator opens "/cronlyn/queues"
    Then the scene has 5 belt labels and no camera toolbar
    When an operator opens "/cronlyn/floor"
    Then the scene has 8 belt labels and no "+N queues" link
    And the scene receives 8 belts and 6 machines

  Scenario: On a phone the overview's hidden scene neither reads the storage nor draws, until it shows again
    And the queue "default"
    And the overview's scene is hidden, as on a phone
    When an operator opens "/cronlyn"
    And 3 executions of "default" succeed and the clock advances by 1 second
    Then the scene receives no frame and the shipping label reads "Shipped" "0 succeeded"
    When the scene reports that it shows again and the clock advances by 1 second
    Then the scene receives a moving frame with no crate
    And the shipping label reads "Shipped" "3 succeeded"

  Scenario: Each worker is a machine with its running jobs and its status
    And the live worker "node-a" running 2 jobs and the live worker "node-b" running none
    And the worker "node-c" marked dead, its last heartbeat at 2026-12-04T07:00:00Z
    When an operator opens "/cronlyn/floor"
    Then the scene has the machine labels "node-a" "2 running", "node-b" "0 running" and "node-c" "Lost 3 h ago"
    And the scene receives the machines "worker:0" running 2, "worker:1" running 0 and "worker:2" lost

  Scenario: Succeeded jobs ship on the back belt
    And 2318 executions succeeded
    When an operator opens "/cronlyn/floor"
    Then the shipping label reads "Shipped" "2.3k succeeded"
    And "2.3k" has the title "2 318"
    And "Shipped" links to the runs in the state "Succeeded"

  Scenario: Dead letters land on one pallet per error code, the top two plus Other on the overview
    And 26 dead-lettered executions with the error code "CRN-LLM-INVALID-OUTPUT"
    And 14 dead-lettered executions whose last attempt threw "System.ArgumentException"
    And 9 dead-lettered executions whose last attempt threw "System.TimeoutException"
    And 2 dead-lettered executions whose last attempt threw "System.IO.IOException"
    When an operator opens "/cronlyn"
    Then the scene has the pallet labels "CRN-LLM-INVALID-OUTPUT" "26", "ArgumentException" "14" and "Other (2 codes)" "11"
    And the tray label reads "Dead-lettered 51"
    When an operator opens "/cronlyn/floor"
    Then the scene has the pallet labels "CRN-LLM-INVALID-OUTPUT" "26", "ArgumentException" "14", "TimeoutException" "9" and "IOException" "2"

  Scenario: The floor page shows up to nine pallets
    And dead-lettered executions with the error codes "CRN-A" to "CRN-K", 11 codes with one execution each
    When an operator opens "/cronlyn/floor"
    Then the scene has 9 pallet labels, the last one "Other (3 codes)" "3"

  Scenario: An error code named Other is a pallet of its own
    And 9 dead-lettered executions with the error code "Other"
    When an operator opens "/cronlyn/floor"
    Then the scene has the pallet label "Other" "9"
    When they click the pallet label "Other"
    Then a sheet opens with the title "Other"

  Scenario: A pallet holds 50; full ones are wrapped and stacked
    And 137 dead-lettered executions of "charge-legacy-gateway" whose last attempt threw "System.TimeoutException"
    When an operator opens "/cronlyn/floor" and clicks the pallet label "TimeoutException"
    Then a sheet opens with the title "TimeoutException"
    And it shows "Dead-lettered" "137" and "On the dock" "2 wrapped pallets of 50, 37 on the open one"
    And it lists the job "charge-legacy-gateway" with "137", linking to its job page
    And the scene receives the pallet "pallet:0" with 137

  Scenario: Past 1 000 dead letters, the pallets group the newest 1 000 and say so
    And 1200 dead-lettered executions with the error code "CRN-LLM-INVALID-OUTPUT"
    When an operator opens "/cronlyn/floor" and clicks the pallet label "CRN-LLM-INVALID-OUTPUT"
    Then the tray label reads "Dead-lettered 1.2k"
    And the sheet says "Grouped from the newest 1.0k of 1.2k dead letters."

  Scenario: Rules for single jobs: the sheets say nothing of the dead letters left out of the grouping
    And a rule hides "charge-legacy-gateway" from "bob@example.com"
    And 1200 dead-lettered executions with the error code "CRN-LLM-INVALID-OUTPUT"
    When "bob@example.com" opens "/cronlyn/floor"
    And they click the pallet label "CRN-LLM-INVALID-OUTPUT"
    Then a sheet opens with the title "CRN-LLM-INVALID-OUTPUT"
    And the sheet does not say how many dead letters it grouped
    When they close it and click the tray label
    Then the sheet does not say how many dead letters it grouped

  Scenario: Retry a pallet from its sheet
    And 9 dead-lettered executions of "charge-legacy-gateway" whose last attempt threw "System.TimeoutException"
    When "alice@example.com" opens "/cronlyn/floor", clicks the pallet label "TimeoutException" and clicks "Retry 9"
    Then the 9 executions are enqueued again
    And the audit log has 9 "retry" entries by "alice@example.com" from "dashboard"
    And the toast says "9 retried" and offers "Cancel them"

  Scenario: A pallet retries only what is still dead-lettered, and its toast cancels only those
    And 9 dead-lettered executions of "charge-legacy-gateway" whose last attempt threw "System.TimeoutException"
    When an operator opens "/cronlyn/floor" and clicks the pallet label "TimeoutException"
    And 3 of the 9 executions are retried from code before they click "Retry 9"
    Then the toast says "6 retried" and offers "Cancel them"
    When they click "Cancel them" in the toast
    Then 6 executions of "charge-legacy-gateway" are cancelled and 3 are enqueued

  Scenario: A belt opens the queue sheet, and its Pause button pauses the queue
    And 14 jobs wait in "default"
    When an operator opens "/cronlyn/floor" and clicks the belt label "default"
    Then the queue sheet of "default" opens with the status "Active" and "Waiting" "14"
    When they close it and click the Pause button of the belt label "default"
    Then the queue "default" is paused
    And the belt label of "default" shows "Paused"
    And the scene receives the belt "queue:0" paused

  Scenario: A machine opens its worker and what it runs
    And the live worker "node-a" running "import-catalog" and "send-newsletter", its last heartbeat at 2026-12-04T09:59:59Z
    When an operator opens "/cronlyn/floor" and clicks the machine label "node-a"
    Then a sheet opens with the title "node-a" and the status "Live · heartbeat 1 s ago"
    And it shows "Running" "2" and lists "import-catalog" and "send-newsletter" under "Running now"

  Scenario: A lost machine says its jobs were requeued
    And the worker "node-c" marked dead, its last heartbeat at 2026-12-04T07:00:00Z
    When an operator opens "/cronlyn/floor" and clicks the machine label "node-c"
    Then a sheet opens with the title "node-c" and the status "Lost, 3 h ago"
    And it says "This worker stopped sending heartbeats. Cronlyn requeued what it was running; nothing is lost."

  Scenario: With no dead letter, the dock shows an empty tray
    When an operator opens "/cronlyn/floor"
    Then the scene has no pallet label and the tray label "Dead-lettered 0"
    And the scene receives no pallet
    When they click the tray label
    Then a sheet opens saying "The tray is empty."

  Scenario: A viewer sees the floor without its actions, and the server refuses them
    And the user "victor@example.com" has "jobs:read" only
    And the queue "emails" is active
    And 9 dead-lettered executions of "charge-legacy-gateway" whose last attempt threw "System.TimeoutException"
    When "victor@example.com" opens "/cronlyn/floor"
    Then the belt label of "emails" has no "Pause" button
    And the sheet of the pallet "TimeoutException" has no "Retry 9" button
    When the viewer's session asks to retry the pallet "TimeoutException" anyway
    Then no execution of "charge-legacy-gateway" is enqueued again
    And the audit log records the refused "retry" of "charge-legacy-gateway" by "victor@example.com"

  Scenario: An action the server refuses from the floor says why on the page
    And the queue "emails" is active
    And "alice@example.com" may change jobs
    When "alice@example.com" opens "/cronlyn/floor"
    And "alice@example.com" loses "jobs:write" and clicks the Pause button of the belt label "emails"
    Then the queue "emails" is not paused
    And the floor shows the error "'pause-queue' needs the permission 'jobs:write', which this user does not have."

  Scenario: Rules for single jobs: the floor shows no count and moves no crate that a hidden job would feed
    And a rule hides "charge-legacy-gateway" from "bob@example.com"
    And 9 dead-lettered executions of "charge-legacy-gateway" whose last attempt threw "System.TimeoutException"
    And 3 executions of "import-catalog" succeeded
    When "bob@example.com" opens "/cronlyn/floor"
    Then the scene has no pallet label "TimeoutException" and the tray label "Dead-lettered 0"
    And no belt label shows a waiting count, no machine label a running count and the shipping label no succeeded count
    When an execution of "charge-legacy-gateway" is dead-lettered and the clock advances by 1 second
    Then the scene receives no crate

  Scenario: A crate moves only for an execution that finished since the last poll
    And the queues "critical" and "default", highest priority first
    And 5 executions of "default" succeeded
    When an operator opens "/cronlyn/floor"
    Then the scene receives no crate
    When 1 execution of "default" succeeds and 1 execution of "critical" is dead-lettered with the error code "CRN-LLM-INVALID-OUTPUT"
    And the clock advances by 1 second
    Then the scene receives 2 crates: one from "queue:1" to the shipping belt and one from "queue:0" to the pallet of "CRN-LLM-INVALID-OUTPUT"
    And the shipping label reads "Shipped" "6 succeeded"
    When the clock advances by 1 second
    Then the scene receives no crate

  Scenario: Hundreds of changes in one second move at most 2 crates per belt, and the counts stay exact
    And the queues "critical" and "default", highest priority first
    And an operator has "/cronlyn/floor" open
    When 300 executions of "default" and 40 of "critical" succeed
    And the clock advances by 1 second
    Then the scene receives 4 crates, 2 from "queue:0" and 2 from "queue:1", all to the shipping belt
    And the shipping label reads "Shipped" "340 succeeded"
    When the clock advances by 1 second
    Then the scene receives no crate

  Scenario: Within the cap, dead letters move first
    And the queue "default"
    And an operator has "/cronlyn/floor" open
    When 30 executions of "default" succeed and 1 is dead-lettered with the error code "CRN-LLM-INVALID-OUTPUT"
    And the clock advances by 1 second
    Then the scene receives 2 crates from "queue:0": one to the pallet of "CRN-LLM-INVALID-OUTPUT" and one to the shipping belt

  Scenario: A count that falls moves no crate
    And 9 dead-lettered executions of "charge-legacy-gateway" whose last attempt threw "System.TimeoutException"
    And an operator has "/cronlyn/floor" open
    When the 9 executions are retried from code and the clock advances by 1 second
    Then the scene receives no crate
    And the scene has no pallet label "TimeoutException"

  Scenario: The pallets follow a dead letter that takes the place of another between two polls
    And 9 dead-lettered executions of "charge-legacy-gateway" whose last attempt threw "System.TimeoutException"
    And an operator has "/cronlyn/floor" open
    When 1 of the 9 executions is retried from code and an execution of "default" is dead-lettered with the error code "CRN-LLM-INVALID-OUTPUT"
    And the clock advances by 1 second
    Then the scene has the pallet labels "TimeoutException" "8" and "CRN-LLM-INVALID-OUTPUT" "1"

  Scenario: An execution on a queue without a belt moves no crate, and its count still shows
    And the queues "q1", "q2", "q3", "q4", "q5", "q6" and "q7", highest priority first
    And an operator has "/cronlyn" open
    When an execution of "q7" is dead-lettered with the error code "CRN-LLM-INVALID-OUTPUT" and the clock advances by 1 second
    Then the scene receives no crate
    And the scene has the pallet label "CRN-LLM-INVALID-OUTPUT" "1"

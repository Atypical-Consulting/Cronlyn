# Needs Docker: runs on PostgreSQL in a container. SQLite and in-memory storage are single-node.
@v1 @infra
Feature: Multi-node coordination
  As an operator running several instances
  I want nodes to share work safely
  So that I can scale out without duplicates or lost jobs

  Scenario: Distribute jobs across nodes
    Given 3 nodes are running
    When 300 jobs are enqueued
    Then every job runs exactly once
    And more than one node runs jobs

  Scenario: Recover jobs from a dead node
    Given node "api-2" is running job "import-catalog"
    When "api-2" stops sending heartbeats for 60 seconds
    Then "api-2" is marked "Dead"
    And "import-catalog" is released and picked up by another node

  # A node judges the others by how long, on its own clock, their heartbeat has not changed: it never compares its clock with theirs (#219).
  Scenario: A node whose clock is behind is not dead while it sends heartbeats
    Given node "api-2", whose clock is 5 minutes behind, is running job "import-catalog"
    When 90 seconds pass while "api-2" keeps sending heartbeats
    Then "api-2" is marked "Active"
    And "import-catalog" is still on its first attempt on "api-2"

  Scenario: A dead node whose clock is ahead is recovered after the node timeout
    Given node "api-2", whose clock is 5 minutes ahead, is running job "import-catalog"
    When "api-2" stops sending heartbeats for 60 seconds
    Then "api-2" is marked "Dead"
    And "import-catalog" is released and picked up by another node

  Scenario: A cancel request survives a release by a dead node
    Given node "api-2" is running job "import-catalog"
    When "import-catalog" is cancelled through "api-1" while "api-2" is cut off from the storage
    And "api-2" stops sending heartbeats for 60 seconds
    Then "import-catalog" is released, and its next attempt on "api-1" is cancelled

  Scenario: Release its own orphaned jobs when a node restarts with the same name
    Given node "api-2" is running job "import-catalog"
    When "api-2" crashes and starts again at once with the same node name
    Then "import-catalog" is released without waiting for the node timeout
    And it runs again to completion

  Scenario: Restrict a job to a node role
    Given "generate-pdf" requires the role "worker"
    And node "api-1" has role "web" and node "worker-1" has role "worker"
    When "generate-pdf" is enqueued
    Then it only runs on "worker-1"

  Scenario: Restrict a node to some queues
    Given the queues are declared in the order "critical", "default", "bulk"
    And node "api-1" claims the queues "critical" and "default"
    And node "worker-1" claims the queue "bulk"
    When 10 jobs are enqueued on each queue
    Then every "bulk" job runs on "worker-1"
    And every "critical" and "default" job runs on "api-1"

  Scenario: Enqueue-only clients
    Given an application configured with Cronlyn in client mode
    When it enqueues a job
    Then the job is stored
    And the client never executes jobs itself

  Scenario: A claim the node never received is released
    Given node "api-1" is running
    And a claim of "import-catalog" by "api-1" committed in the storage, but its answer never reached the node
    When 30 seconds pass while "api-1" keeps sending heartbeats
    Then "api-1" releases "import-catalog" itself, without being marked "Dead"
    And it runs again to completion

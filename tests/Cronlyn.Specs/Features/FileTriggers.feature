@v1
Feature: File triggers
  As a developer receiving files from partners
  I want a job to run once for each file that lands in a folder
  So that an EDI drop, an export or a scan is processed once, even with several nodes

  # A real temporary folder per scenario; a FakeTimeProvider drives the 30-second scans.

  Background:
    Given an empty inbox folder
    Given the job "parse-invoices" takes an IncomingFile and runs on the files "*.csv" in the inbox

  Scenario: Run the job once for a file that stopped changing
    And the file "invoices-001.csv" of 120 bytes is written to the inbox
    When 30 seconds pass
    Then no "parse-invoices" job exists
    When 30 more seconds pass
    Then 1 "parse-invoices" job exists, whose payload names "invoices-001.csv" with the length 120
    And "invoices-001.csv" is no longer in the inbox

  Scenario: Wait while a file is still being written
    And the file "big.csv" of 100 bytes is written to the inbox
    And 30 seconds later it has grown to 200 bytes
    When 30 seconds pass
    Then no "parse-invoices" job exists
    When 30 more seconds pass
    Then 1 "parse-invoices" job exists, whose payload names "big.csv" with the length 200

  Scenario: Ignore files that do not match the pattern, hidden files and subfolders
    And the file "notes.txt" is written to the inbox
    And the file ".invoices-001.csv" is written to the inbox
    And the file "archive/invoices-000.csv" is written to the inbox
    When 2 minutes pass
    Then no "parse-invoices" job exists

  Scenario: The job reads the file at the same path on every attempt
    And the file "invoices-001.csv" is written to the inbox
    And "parse-invoices" fails its first attempt
    When 60 seconds pass and every retry of "parse-invoices" is due
    Then both attempts of "parse-invoices" read the same full path, under ".cronlyn/work"
    And the job "parse-invoices" is "Succeeded"

  Scenario: Move the file to done after the job succeeds
    And the file "invoices-001.csv" is written to the inbox
    When 60 seconds pass and the "parse-invoices" job runs
    Then "invoices-001.csv" is in the "done" folder of the inbox
    And the work folder is empty

  Scenario: Delete the file after success when asked
    And the job "parse-invoices" deletes its files after success
    And the file "invoices-001.csv" is written to the inbox
    When 60 seconds pass and the "parse-invoices" job runs
    Then "invoices-001.csv" is in neither the inbox, the work folder nor the "done" folder

  Scenario: Keep a failing file where a replay finds it
    And the file "invoices-001.csv" is written to the inbox
    And "parse-invoices" throws on every attempt
    When 60 seconds pass and the "parse-invoices" job is dead-lettered
    Then "invoices-001.csv" is still at the path in the job's payload
    And 2 more minutes pass without a new "parse-invoices" job
    When "parse-invoices" stops throwing and the job is replayed
    Then the job "parse-invoices" is "Succeeded"
    And "invoices-001.csv" is in the "done" folder of the inbox

  Scenario: A file dropped again with the same name runs again
    And the file "invoices-001.csv" was processed and moved to "done"
    When a new "invoices-001.csv" is written to the inbox
    And 60 seconds pass and the new "parse-invoices" job runs
    Then 2 "parse-invoices" jobs exist
    And the "done" folder holds 2 files whose names start with "invoices-001"

  Scenario: Several nodes take each file once
    And 3 nodes run the job "parse-invoices" on the same inbox
    And the files "a.csv", "b.csv", "c.csv", "d.csv" and "e.csv" are written to the inbox
    When 60 seconds pass
    Then 5 "parse-invoices" jobs exist, one per file

  Scenario: Pick up a file claimed just before a crash
    And the file "invoices-001.csv" was renamed into the work folder but its job was never enqueued
    When the application restarts
    And 30 seconds pass
    Then 1 "parse-invoices" job exists, whose payload names "invoices-001.csv"

  Scenario: Never run a file again once retention deletes its job
    And the "done" folder cannot be created
    And the file "invoices-001.csv" is written to the inbox
    When 60 seconds pass and the "parse-invoices" job runs
    Then the job "parse-invoices" is "Succeeded"
    And "invoices-001.csv" is still at the path in the job's payload
    When retention deletes the finished jobs
    And 2 minutes pass
    Then no "parse-invoices" job exists
    And "parse-invoices" ran once
    And the work folder holds 1 file

  Scenario: Refuse a folder that does not exist at startup
    And the job "parse-orders" takes an IncomingFile and runs on the files "*.xml" in "/does/not/exist"
    When the application starts
    Then startup fails with "CRN-INVALID-REQUEST" naming the folder "/does/not/exist" and the job "parse-orders"

  Scenario: Say so when the folder cannot be written to
    And the file "invoices-001.csv" is written to the inbox
    And the inbox is read-only
    When 60 seconds pass
    Then the last execution of "parse-invoices:poll" is dead-lettered with "CRN-INVALID-REQUEST" naming the inbox and the missing write permission
    And no "parse-invoices" job exists

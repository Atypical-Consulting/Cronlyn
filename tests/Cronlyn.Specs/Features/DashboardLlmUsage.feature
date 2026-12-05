@v1 @ai
Feature: Dashboard LLM usage
  As an operator
  I want an LLM usage page in the dashboard
  So that I can see what LLM calls cost today and on the days before, which jobs and models spend it, and which jobs hit a budget

  # bUnit renders the page through DashboardDriver against the in-memory storage; the LLM jobs "summarize-ticket" and
  # "classify-feedback" run on the nodes with the scripted chat client; time is a FakeTimeProvider.

  Scenario: See today's spend, calls and tokens, by model and by job
    Given the current time is 2026-12-05T13:40:00Z
    And the LLM job "classify-feedback" uses the model alias "fast"
    And the model alias "default" costs 2.50 EUR per million input tokens and 10 EUR per million output tokens
    And the model alias "fast" costs 0.50 EUR per million input tokens and 2 EUR per million output tokens
    And "summarize-ticket" has run 2 times today, using 1000 input tokens and 200 output tokens each time
    And "classify-feedback" has run 3 times today, using 400 input tokens and 100 output tokens each time
    When an operator opens the LLM usage page
    Then the page head says "Estimated from the token counts providers return and the prices you configured with ai.AddModel. Check the provider's invoice for the real figure."
    And "Spend today" shows "0.0102 EUR"
    And "Calls today" shows "5" and "from 2 jobs"
    And "Tokens today" shows "3.9k" with the title "3 900"
    And "Over budget" shows "0" and "No job hit its budget"
    And "By model today" lists "default" at "0.0090 EUR" and "fast" at "0.0012 EUR", in that order
    And "By job today" lists, in that order:
      | Job               | Model   | Calls | Tokens | Est. cost  | Budget |
      | summarize-ticket  | default | 2     | 2.4k   | 0.0090 EUR | –      |
      | classify-feedback | fast    | 3     | 1.5k   | 0.0012 EUR | –      |
    And "summarize-ticket" links to "/cronlyn/jobs/summarize-ticket" and "classify-feedback" to "/cronlyn/jobs/classify-feedback"

  Scenario: Reach the LLM usage page from the sidebar, its address and the command palette
    When an operator opens a dashboard page
    Then the sidebar lists "LLM usage" under "Monitor", right after "Dead letters", linking to "llm"
    When the browser loads "/cronlyn/llm"
    Then the page's heading is "LLM usage" and the browser tab reads "LLM usage · Cronlyn"
    And the sidebar marks "LLM usage" as the current page
    When an operator opens the command palette and types "llm"
    Then it lists only the page "LLM usage", marked "Page", linking to "llm"

  Scenario: Show the estimated spend of today and the 6 days before
    Given the current time is 2026-12-03T09:00:00Z
    And the model alias "default" costs 2.50 EUR per million input tokens and 10 EUR per million output tokens
    And "summarize-ticket" has run 2 times today, using 1000 input tokens and 200 output tokens each time
    When the clock advances to 2026-12-05T13:40:00Z
    And "summarize-ticket" has run 4 times today, using 1000 input tokens and 200 output tokens each time
    And an operator opens the LLM usage page
    Then "Spend today" shows "0.0180 EUR" with the title "0.018 EUR" and "estimated · yesterday 0 EUR"
    And the spend per UTC day reads:
      | Day    | Spend      |
      | Sun 29 | 0 EUR      |
      | Mon 30 | 0 EUR      |
      | Tue 1  | 0 EUR      |
      | Wed 2  | 0 EUR      |
      | Thu 3  | 0.0090 EUR |
      | Fri 4  | 0 EUR      |
      | Today  | 0.0180 EUR |

  Scenario: Show a job that stopped at its token budget
    Given the current time is 2026-12-05T13:40:00Z
    And the model alias "default" costs 2.50 EUR per million input tokens and 10 EUR per million output tokens
    And "summarize-ticket" has a budget of 600 tokens per execution
    And "summarize-ticket" has run 1 time today with an answer that does not match its schema, using 1500 input tokens and 201 output tokens
    When an operator opens the LLM usage page
    Then "Over budget" shows "1" and "summarize-ticket stopped at its token budget", and links to "/cronlyn/jobs/summarize-ticket"
    And "By job today" lists, in that order:
      | Job              | Model   | Calls | Tokens | Est. cost  | Budget                       |
      | summarize-ticket | default | 1     | 1.7k   | 0.0058 EUR | Exceeded: 1.7k of 600 tokens |

  Scenario: Show a job whose queue reached its daily cost limit
    Given the current time is 2026-12-05T13:40:00Z
    And a cost limit of 0.004 EUR per UTC day for the queue "ai-capped"
    And the model alias "default" costs 2.50 EUR per million input tokens and 10 EUR per million output tokens
    And "summarize-ticket" has run 1 time today, using 1000 input tokens and 200 output tokens each time
    When an operator opens the LLM usage page
    Then "By job today" lists, in that order:
      | Job              | Model   | Calls | Tokens | Est. cost  | Budget                                            |
      | summarize-ticket | default | 1     | 1.2k   | 0.0045 EUR | Queue ai-capped: daily limit of 0.004 EUR reached |

  Scenario: A job an Authorize rule hides is left out of the figures that would reveal it
    Given the current time is 2026-12-05T13:40:00Z
    And the security maps the role "ops" to all permissions
    And an Authorize rule refuses jobs in the queue "billing" to users outside the role "finance"
    And "summarize-ticket" runs on the queue "billing"
    And the LLM job "classify-feedback" uses the model alias "fast"
    And the model alias "default" costs 2.50 EUR per million input tokens and 10 EUR per million output tokens
    And the model alias "fast" costs 0.50 EUR per million input tokens and 2 EUR per million output tokens
    And "summarize-ticket" has run 2 times today, using 1000 input tokens and 200 output tokens each time
    And "classify-feedback" has run 3 times today, using 400 input tokens and 100 output tokens each time
    When a user in the role "ops" opens the LLM usage page
    Then "Spend today" shows "0.0102 EUR"
    And "Calls today" shows "3" and "from 1 job"
    And "Tokens today" shows "1.5k" with the title "1 500"
    And "By model today" lists "fast" at "0.0012 EUR" only
    And "By job today" lists "classify-feedback" only

  Scenario: Before any priced call, the page says how to get one
    Given the current time is 2026-12-05T13:40:00Z
    When an operator opens the LLM usage page
    Then it says "No priced LLM call yet. Give a model a price with ai.AddModel to see estimated spend per day, per job and per model."
    And it shows no spend, calls, tokens or job table

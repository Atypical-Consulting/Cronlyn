@v1
Feature: Dashboard in the host's theme
  As the developer of an application that maps the dashboard next to its own pages
  I want the dashboard in my application's palette and in the light or dark theme its user picked
  So that going from my application to the dashboard does not change the look or flip light and dark

  # The page is requested over HTTP from the TestServer app. The theme scenarios run the dashboard's own cronlyn.js in Node.js, with the
  # data-* attributes the page rendered, on a stub of the browser's document, localStorage and matchMedia.
  # The real browser path (the colours applied, no flash, a clean console) is covered by tests/Cronlyn.E2E.
  # "none" means that nothing is stored under the key: a first visit.

  Scenario: Without options, the page is the one it was
    When the browser loads "/cronlyn"
    Then the page links exactly these stylesheets, in this order:
      | href                                         |
      | _content/Cronlyn.Dashboard/css/daisy.css     |
      | _content/Cronlyn.Dashboard/daisyui-theme.css |
      | _content/Cronlyn.Dashboard/tokens.css        |
      | _content/Cronlyn.Dashboard/cronlyn.css       |
    And the theme script carries no host theme
    And the page holds the theme toggle

  Scenario: The host's stylesheets load after the dashboard's own, in the order they were added
    Given the dashboard is mapped with the stylesheets "/css/brand.css" and "https://cdn.example.com/jobs.css?v=2&w=3"
    When the browser loads "/cronlyn"
    Then the page links exactly these stylesheets, in this order:
      | href                                         |
      | _content/Cronlyn.Dashboard/css/daisy.css     |
      | _content/Cronlyn.Dashboard/daisyui-theme.css |
      | _content/Cronlyn.Dashboard/tokens.css        |
      | _content/Cronlyn.Dashboard/cronlyn.css       |
      | /css/brand.css                               |
      | https://cdn.example.com/jobs.css?v=2&w=3     |
    And the page holds the theme toggle

  Scenario: Overriding a colour token recolours every component
    When the daisyUI theme of the dashboard is read
    Then each of its colours is a "--cr-color-" token, in light and in dark

  Scenario: The options map the dashboard at another path
    Given the dashboard is mapped with the path "/ops/jobs"
    When the browser loads "/ops/jobs"
    Then the page's base address is "/ops/jobs/"

  Scenario: The path alone maps the dashboard as before
    Given the dashboard is mapped at "/ops/jobs", without options
    When the browser loads "/ops/jobs"
    Then the page's base address is "/ops/jobs/"
    And the page holds the theme toggle

  Scenario Outline: The dashboard opens in the host's theme, before the first paint
    Given the dashboard follows the host theme stored under "daisy-theme", where "acme" is light and "acme-dark" is dark
    And the browser stores "<stored>" under "daisy-theme" and its system setting is <system>
    When the browser loads "/cronlyn"
    Then the theme script runs in the head, before the body, and is neither deferred nor asynchronous
    And the dashboard's theme is "<theme>"

    Examples:
      | stored      | system | theme |
      | acme        | dark   | light |
      | acme-dark   | light  | dark  |
      | none        | light  | light |
      | none        | dark   | dark  |
      | system      | dark   | dark  |
      | constructor | light  | light |

  Scenario Outline: A host whose themes are named light and dark needs no map
    Given the dashboard follows the host theme stored under "daisy-theme"
    And the browser stores "<stored>" under "daisy-theme" and its system setting is <system>
    When the browser loads "/cronlyn"
    Then the dashboard's theme is "<stored>"

    Examples:
      | stored | system |
      | light  | dark   |
      | dark   | light  |

  Scenario: The host's theme replaces the dashboard's own toggle and the choice it kept
    Given the dashboard follows the host theme stored under "daisy-theme", where "acme" is light and "acme-dark" is dark
    And the browser stores "acme-dark" under "daisy-theme" and its system setting is light
    And the browser stores "light" under "cronlyn-theme"
    When the browser loads "/cronlyn"
    Then the page holds no theme toggle
    And the dashboard's theme is "dark"

  Scenario: An empty key leaves the theme to the dashboard's own toggle and the choice it kept
    Given the dashboard follows the host theme stored under ""
    And the browser stores "dark" under "cronlyn-theme" and its system setting is light
    When the browser loads "/cronlyn"
    Then the page holds the theme toggle
    And the dashboard's theme is "dark"

  Scenario: An open dashboard follows a theme picked in the host's other tab
    Given the dashboard follows the host theme stored under "daisy-theme", where "acme" is light and "acme-dark" is dark
    And the browser stores "acme" under "daisy-theme" and its system setting is light
    When the browser loads "/cronlyn"
    And another tab stores "acme-dark" under "daisy-theme"
    Then the dashboard's theme is "dark"

  Scenario: An open dashboard follows the system setting while the host has no choice
    Given the dashboard follows the host theme stored under "daisy-theme", where "acme" is light and "acme-dark" is dark
    And the browser stores "none" under "daisy-theme" and its system setting is light
    When the browser loads "/cronlyn"
    And the system setting changes to dark
    Then the dashboard's theme is "dark"

  Scenario: The options' values are data, never markup or script
    Given the dashboard is mapped with a stylesheet, a theme key and a theme name that each hold "\"></script><script>alert('x')</script>"
    When the browser loads "/cronlyn"
    Then the page holds the same script elements as without options
    And the stylesheet, the theme key and the theme name read back exactly as they were set

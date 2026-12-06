@v1 @ai
Feature: AI-readable documentation
  As a coding assistant
  I want documentation in a compact, machine-friendly format
  So that I generate correct Cronlyn code on the first try

  Scenario: Index the documentation in llms.txt
    Given the repository's "docs" folder
    Then "docs/llms.txt" follows the llmstxt.org format: an H1 title, a blockquote summary and sections of Markdown links
    And every page in "docs" is linked from "docs/llms.txt" with a one-line description
    And every link in "docs/llms.txt" points to an existing page in "docs"

  Scenario: Ship the docs inside the NuGet package
    When the "Cronlyn" package is packed
    Then the package contains an "AGENTS.md" file at its root
    And the package contains every page of the "docs" folder and its "llms.txt" under "docs/"

  Scenario Outline: Keep code samples compilable
    When every C# code block in the "<folder>" folder is compiled against the current Cronlyn source
    Then every block compiles

    Examples:
      | folder       |
      | docs         |
      | site/content |

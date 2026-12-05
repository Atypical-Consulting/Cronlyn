# Security policy

## Supported versions

Cronlyn is in preview. Security fixes go into the latest release only; there are no backports to earlier previews.

| Version | Supported |
| --- | --- |
| Latest `0.x` preview | Yes |
| Earlier previews | No |

## Reporting a vulnerability

Do not open a public issue, discussion or pull request for a vulnerability.

Report it privately through GitHub: on the repository, open **Security**, then **Report a vulnerability** ([direct link](https://github.com/Atypical-Consulting/Cronlyn/security/advisories/new)). Include:

- the affected package and version,
- what an attacker can do and under which conditions (for example: an unauthenticated MCP client, a dashboard viewer, a malicious job payload),
- the steps or a minimal project to reproduce it.

We aim to acknowledge a report within 5 working days and to keep you updated until it is fixed. Once a fix is released, we publish a GitHub security advisory and credit you, unless you prefer not to be named.

## Scope

In scope: the packages built from `src/` (`Cronlyn`, `Cronlyn.EntityFrameworkCore`, `Cronlyn.Redis`, `Cronlyn.Dashboard`, `Cronlyn.AI`, `Cronlyn.Mcp`, `Cronlyn.Workflows`, `Cronlyn.Scripts`, `Cronlyn.Templates`). The areas that face untrusted callers are the dashboard, the MCP server (authentication, permissions, secret redaction), payload deserialization, and the payload a Python or Node.js job hands to its script on standard input (never as an argument or a path).

Out of scope: vulnerabilities in your own application's authentication or authorization policies, in third-party dependencies (report those upstream; tell us if Cronlyn needs to update), and the demo and website.

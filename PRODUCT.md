# Product

<!-- impeccable:product-schema 1 -->

## Platform

web

## Users

- **Primary: the operator.** The .NET developer or on-call engineer who runs Cronlyn in production and opens the dashboard (`/cronlyn`) to see what ran, what failed, what is stuck, and to retry, cancel, pause, approve or backfill. Daily use, often under pressure during an incident.
- **Secondary: the evaluator.** A developer comparing Cronlyn with Hangfire, Quartz.NET or TickerQ, who sees the dashboard in the demo (`samples/Cronlyn.Demo`), on the site or in the README. The first impression must make them want it. Confirmed: "both, operator first".

## Product Purpose

Cronlyn is the AI-first job scheduler for .NET: cron, queues, recurring jobs, workflows and LLM calls as first-class jobs with token budgets and cost limits, an MCP server so agents can operate it, and a real-time dashboard, all MIT. The dashboard (`Cronlyn.Dashboard`, Blazor Server) lets operators see every job, follow executions, logs and progress live, and act on them without writing code. Success: an operator finds what needs attention in seconds, and an evaluator remembers it.

## Positioning

The only .NET scheduler whose dashboard treats LLM jobs (tokens, cost per day, failure explanations), agent actions through MCP, and human approvals as first-class, beside the classic job operations.

## Operating Context

- Mounted inside the host app at `/cronlyn` (path configurable), using the app's authentication and Cronlyn permissions (`jobs:read`, `jobs:write`, `jobs:delete`, `approvals:decide`, `audit:read`).
- Live: every open page re-reads storage every second; Live / Reconnecting / Offline indicator.
- Pages today: home (Needs attention, queues, alerts, executions list with state counts and filters), job page (recurring jobs, history, why it does not run, backfill), execution page (logs, progress, attempts, run report, LLM tokens and cost, Explain), approvals, approval detail, audit log.
- Filters live in the query string so a filtered view is a shareable link.
- Works on a phone (tables become cards).

## Capabilities and Constraints

- Blazor Server, not NativeAOT; ships as a NuGet package, assets under `_content/Cronlyn.Dashboard/`, works offline (self-hosted fonts).
- Confirmed: adopt **DaisyBlazor.Components and DaisyBlazor.Charts** (0.12.0, daisyUI v5 theme variables), with a daisyUI theme generated from `brand/tokens.json`.
- Requested by the user: **3D** (Babylon.js or three.js) as a way to make the dashboard stand out. Where and how much is an open design decision.
- Every behaviour is specified in `tests/Cronlyn.Specs/Features/*.feature` and documented in `docs/dashboard.md`; a redesign keeps every behaviour, permission rule, redaction and link those describe.
- Light and dark themes, following the system, with a toggle kept in `localStorage`.
- Eight job states, each with a colour, a Lucide glyph and a name; never colour alone; only Running moves, and not under reduced motion.

## Brand Commitments

- Colours, fonts and spacing come from `brand/tokens.css` (Spruce primary, Saffron accent used sparingly, Ink neutrals; Instrument Sans, Inter, JetBrains Mono). Never hard-coded values.
- Voice: concise, technical, honest; numbers over adjectives; no emoji in UI; no "AI magic"; errors name the stable code and the fix.
- Icons: Lucide only. No clocks, robots or sparkles standing in for scheduling or AI.

## Evidence on Hand

- Real activity: `samples/Cronlyn.Demo` (SQLite, scripted LLM, no API key) keeps the dashboard busy with real jobs, failures, approvals and costs.
- Benchmarks and competitor comparisons on the site must be measured and sourced; never invent numbers in the UI or mockups presented as real.

## Product Principles

1. Operator first: what needs attention is the first thing on screen.
2. Every number is real and every state is legible without colour.
3. Live by default: the page shows the system as it is now, without reloads.
4. LLM jobs, agents and approvals are first-class, not a plugin tab.
5. Impressive through precision, not decoration.

## Accessibility & Inclusion

WCAG AA contrast (enforced by `brand/build.mjs`), keyboard operable, reduced motion respected, state never conveyed by colour alone.

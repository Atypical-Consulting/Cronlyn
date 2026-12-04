# Cronlyn brand

The visual identity for the README, the website, the dashboard and the NuGet packages. Open [`brand-board.html`](brand-board.html) to see it all on one page ([`brand-board.png`](brand-board.png) is a screenshot).

Everything in this folder is generated from [`build.mjs`](build.mjs) except the explorations, the HTML pages and this file. To change a colour or the logo geometry, edit `build.mjs` and run:

```bash
node brand/build.mjs            # logo SVGs, favicon, icons, tokens.css, tokens.json, contrast.md
node brand/build.mjs --shots    # also social-preview.png and brand-board.png (needs Google Chrome)
```

The build needs `rsvg-convert` (librsvg) and fails if any text colour drops below WCAG AA.

## Name

- Write **Cronlyn**: one word, capital C, everything else lowercase. Not CronLyn, not CRONLYN, not cronlyn in running text.
- The wordmark is drawn in lowercase (`cronlyn`). That is the logo, not a spelling.
- Packages keep their NuGet IDs: `Cronlyn`, `Cronlyn.AI`, `Cronlyn.Mcp`, `Cronlyn.Dashboard` and so on.
- No "the" in front of it: "Cronlyn retries the job", not "the Cronlyn retries the job".

## Tagline

**The AI-first job scheduler for .NET.**

Alternatives, for places where the main one does not fit:

- Background jobs for .NET, with LLM calls as first-class jobs.
- Cron, queues and LLM jobs for .NET, in the database you already have.
- Schedule it. Budget it. Let agents run it.

Short value line (social card, package description): *LLM calls as first-class jobs, with token budgets and cost limits. An MCP server so agents can operate it. A real-time dashboard. All MIT.*

## Voice and tone

Cronlyn talks like the senior engineer who wrote it: concise, technical, honest.

- **Say what it does, with numbers.** "Retries 5 times with exponential back-off", not "robust retry handling".
- **Name the limits.** At-least-once delivery, Blazor Server is not AOT-compatible, v2 features are marked v2. Saying what it does not do builds more trust than any adjective.
- **Plain words.** No "revolutionary", "seamless", "unleash", "supercharge", "magic". No emoji in docs or UI.
- **Code beats prose.** If a snippet explains it, show the snippet.
- **Errors are instructions.** An error message names the stable code, what happened and the fix: `CRN-BUDGET-EXCEEDED: the job used 4 210 tokens of a 4 000 budget. Raise job.TokenBudget or shorten the prompt.`
- **AI without hype.** "LLM job", "token budget", "agent", "MCP server". Never "AI-powered magic"; never imply the scheduler thinks.

## Logo

| File | Use |
| --- | --- |
| `logo/cronlyn-lockup-light.svg` | Full lockup on light backgrounds (README light mode, docs, slides) |
| `logo/cronlyn-lockup-dark.svg` | Full lockup on dark backgrounds |
| `logo/cronlyn-lockup-mono-black.svg`, `-mono-white.svg` | One colour: print, embossing, partner pages |
| `logo/cronlyn-lockup-mono.svg` | `currentColor`, for inline SVG that follows the text colour |
| `logo/cronlyn-mark-{light,dark,mono-black,mono-white,mono}.svg` | Mark only: avatars, app icons, small spaces |
| `favicon.svg` | Browser tab; switches to the dark palette with `prefers-color-scheme` |
| `favicon.ico`, `favicon-32.png`, `favicon-16.png` | Legacy favicons |
| `icon-128.png` | NuGet package icon (transparent) |
| `icon-512.png` | Large icon: GitHub org avatar, app stores, slides |
| `social-preview.png` | GitHub social preview, 1280 × 640 (source: `social-preview.html`) |

Every file is pure vector: no fonts, no embedded raster, no strokes. The wordmark is hand-drawn as outlined paths, so it is already the "outlined" version and renders identically everywhere.

### Concept: Dispatch

The mark is a rounded-square **C**, the loop of a recurring schedule, whose top stroke breaks; the piece that breaks off is the next run, dispatched on time. It is also a token, a slot in a budget, a row in a queue. The wordmark is drawn on the same geometry (monoline, stroke 8, corners on a 14-unit radius, x-height 36), so mark and word read as one piece of engineering.

**Why this direction.** Three directions were explored in [`explorations/`](explorations/): *A · Dispatch*, *B · Lanes* (three queue lanes stacked into a C) and *C · Fields* (the five cron fields as bars in a tile). Dispatch won because it is the only one that says something specific about Cronlyn, a schedule that releases work on time, without falling back on a clock, a robot or a sparkle. It is built from two shapes and no hairlines, so it survives at 16 px where Lanes turned into a hamburger menu and Fields into an audio equaliser. It is a letter, so it carries the name on its own as an avatar or NuGet icon. And it keeps away from the neighbours: no .NET purple, no flame, no clock face, no lime-on-black, and no motif shared with the marks of Hangfire, Quartz.NET, TickerQ, Temporal, Inngest or Trigger.dev as far as we checked. Run a proper trademark search before registering it. The final mark refines exploration A: the bottom arm runs the full width so the mark sits in a square, and the cell is one stroke-height tall.

### Construction

64-unit grid, mark inside 9..55 (built-in clear space of 9 units, so the 64 × 64 file can be used as an icon directly). Stroke 10, outer radius 17, inner radius 7, gap 6, cell 15 × 10 with radius 3. In the lockup the mark spans ascender to baseline and sits 20 wordmark units from the `c`.

### Rules

- **Clear space:** at least the width of the cell (15/64 of the mark height) on every side.
- **Minimum size:** mark 16 px; lockup 96 px wide. Below that, use the mark.
- **Colour:** full colour (Spruce C, Saffron cell) or one colour. In one colour, the C and the cell share the colour; the gap keeps the cell readable.
- **Backgrounds:** light version on white, `ink-25`, `ink-50`; dark version on `ink-800`..`ink-950`. On Spruce or photos, use mono white.
- **README:** use both versions with `<picture>`:

```html
<picture>
  <source media="(prefers-color-scheme: dark)" srcset="brand/logo/cronlyn-lockup-dark.svg">
  <img alt="Cronlyn" src="brand/logo/cronlyn-lockup-light.svg" height="48">
</picture>
```

| Do | Don't |
| --- | --- |
| Use the supplied files as they are | Re-type the wordmark in a font, even a similar one |
| Use the dark version on dark backgrounds | Recolour the C or the cell (outside the mono versions) |
| Use the mark alone from 16 px | Stretch, condense, rotate or skew |
| Keep the clear space | Add shadows, glows, gradients, outlines or 3D |
| Use mono white on photos or Spruce | Place it on busy imagery or low-contrast colours |
| Animate only as described below | Move, rotate or detach the cell further |

**Motion** (website, loading states): the cell may slide out from the end of the top arm (from `x = 34` to its resting place, `--cr-duration-slow`, `--cr-ease`) once, on first paint. No looping, no spinning C. Respect `prefers-reduced-motion`.

## Colour

Three families. **Spruce** is the brand colour (links, primary actions, the mark). **Saffron** is the accent, used sparingly: the mark's cell, highlights, the dark-mode focus ring. It is never body text on a light background; use `accent-text`. **Ink** is a cool blue-grey for text and surfaces.

| Step | Spruce | Saffron | Ink |
| --- | --- | --- | --- |
| 25 | | | `#F8FAFB` |
| 50 | `#EDFAF7` | `#FEF7E8` | `#F1F4F7` |
| 100 | `#D2F3EC` | `#FDEBC6` | `#E4E9EF` |
| 200 | `#A6E6D9` | `#FBD98C` | `#CDD5DF` |
| 300 | `#6FD3C1` | `#FAC85C` | `#A9B4C2` |
| 400 | `#3BBBA7` (dark-mode primary) | `#F7B23B` (dark-mode accent) | `#7E8B9C` |
| 500 | `#18A08D` | `#F5A524` (**accent**) | `#5E6B7D` |
| 600 | `#0C7266` (**primary**) | `#D98A0B` | `#465264` |
| 700 | `#0A5C53` | `#9C5D05` (accent text) | `#333D4D` |
| 800 | `#0A4F49` | `#7D4A06` | `#1F2734` |
| 900 | `#08403B` | `#5C3605` | `#141A24` |
| 950 | `#04241F` | | `#0B1018` |

### Semantic tokens and contrast

Ratios are WCAG 2.x contrast ratios against the page background (`bg`). Text needs 4.5:1 (AA); borders and focus rings need 3:1 (WCAG 1.4.11). The complete table, including every pair against `surface` and `surface-raised`, is in [`contrast.md`](contrast.md).

| Token | Light | Ratio | Dark | Ratio |
| --- | --- | --- | --- | --- |
| `--cr-color-bg` | `#FFFFFF` | | `#0B1018` | |
| `--cr-color-surface` | `#F8FAFB` | | `#141A24` | |
| `--cr-color-surface-raised` | `#FFFFFF` | | `#1F2734` | |
| `--cr-color-text` | `#0B1018` | 19.06 | `#F1F4F7` | 17.26 |
| `--cr-color-text-muted` | `#5E6B7D` | 5.41 | `#A9B4C2` | 9.07 |
| `--cr-color-primary` | `#0C7266` | 5.81 | `#3BBBA7` | 8.03 |
| `--cr-color-on-primary` (on primary) | `#FFFFFF` | 5.81 | `#04241F` | 6.93 |
| `--cr-color-accent` (not for text) | `#F5A524` | | `#F7B23B` | |
| `--cr-color-on-accent` (on accent) | `#0B1018` | 9.34 | `#0B1018` | 10.33 |
| `--cr-color-accent-text` | `#9C5D05` | 5.27 | `#FAC85C` | 12.23 |
| `--cr-color-border` (decorative) | `#E4E9EF` | | `#333D4D` | |
| `--cr-color-border-strong` (inputs) | `#7E8B9C` | 3.46 | `#5E6B7D` | 3.51 |
| `--cr-color-focus` | `#0C7266` | 5.81 | `#F7B23B` | 10.33 |

`text-muted`, `primary` and `accent-text` also pass on `surface`; the lowest such pair is `accent-text` on light `surface` at 5.03.

### Job states

Each state has a text/icon colour (`--cr-state-<name>`), a chip tint (`--cr-state-<name>-bg`) and a glyph from [Lucide](https://lucide.dev). A state is never shown by colour alone. `Skipped` uses an outline chip so it stays distinct from `Cancelled`. `Running` uses Spruce and is the only state that may animate (a slow pulse or the `loader-circle` spin, off under `prefers-reduced-motion`).

| State | Role | Glyph | Light | vs bg | vs chip | Dark | vs bg | vs chip |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| Scheduled | pending | `calendar-clock` | `#4A50C8` | 6.41 | 5.56 | `#A3A8F5` | 8.60 | 6.58 |
| Enqueued | info | `list-ordered` | `#0A67A8` | 5.96 | 5.17 | `#6CB6EC` | 8.66 | 6.56 |
| Running | active | `loader-circle` | `#0C7266` | 5.81 | 5.04 | `#3BBBA7` | 8.03 | 6.25 |
| Succeeded | success | `circle-check` | `#3B7A12` | 5.27 | 4.62 | `#8FD45A` | 10.65 | 7.86 |
| Skipped | neutral (outline) | `skip-forward` | `#5E6B7D` | 5.41 | 5.41 ¹ | `#A9B4C2` | 9.07 | 9.07 ¹ |
| Expired | warning | `hourglass` | `#A1520A` | 5.63 | 4.91 | `#F2A85B` | 9.55 | 7.24 |
| Cancelled | neutral | `ban` | `#465264` | 7.92 | 6.82 | `#CDD5DF` | 12.87 | 8.98 |
| DeadLettered | error | `octagon-x` | `#BE2532` | 5.99 | 5.10 | `#F7848C` | 7.83 | 6.14 |

¹ The outline chip has no tint, so it sits on the page background.

The generic semantic tokens alias the states: `--cr-color-success` = Succeeded, `--cr-color-warning` = Expired, `--cr-color-error` = DeadLettered, `--cr-color-info` = Enqueued (each with a `-bg`).

## Typography

All three families are under the SIL Open Font License and on Google Fonts.

| Role | Family | Weights | Fallback stack |
| --- | --- | --- | --- |
| Headings, display | [Instrument Sans](https://fonts.google.com/specimen/Instrument+Sans) | 500, 600, 700 | Inter, `ui-sans-serif`, `system-ui`, `-apple-system`, Segoe UI, Roboto, sans-serif |
| Body, UI | [Inter](https://fonts.google.com/specimen/Inter) | 400, 500, 600 | `ui-sans-serif`, `system-ui`, `-apple-system`, Segoe UI, Roboto, Helvetica Neue, Arial, sans-serif |
| Code, ids, cron expressions | [JetBrains Mono](https://fonts.google.com/specimen/JetBrains+Mono) | 400, 500 | `ui-monospace`, Cascadia Code, SF Mono, Menlo, Consolas, monospace |

The logo does not use any of them: never try to recreate it with a font.

| Token | Size | Use |
| --- | --- | --- |
| `--cr-text-5xl` | 64 px | Website hero |
| `--cr-text-4xl` | 48 px | Page title (website) |
| `--cr-text-3xl` | 36 px | Section title |
| `--cr-text-2xl` | 28 px | Dashboard page title |
| `--cr-text-xl` | 22 px | Card title |
| `--cr-text-lg` | 18 px | Lead paragraph |
| `--cr-text-base` | 16 px | Body |
| `--cr-text-sm` | 14 px | Dashboard tables, secondary text |
| `--cr-text-xs` | 12 px | Labels, metadata (mono, uppercase, `--cr-tracking-wide`) |

Headings: weight 600, `--cr-leading-tight` (1.1), `--cr-tracking-tight` (-0.02em). Body: `--cr-leading-normal` (1.55). Use tabular numbers (`font-variant-numeric: tabular-nums`) for durations, counts and costs in the dashboard.

## Space, radius, elevation

- **Spacing** (`--cr-space-*`): 4 px base. 0, 4, 8, 12, 16, 20, 24, 32, 40, 48, 64, 96 px for steps 0, 1, 2, 3, 4, 5, 6, 8, 10, 12, 16, 24.
- **Radius** (`--cr-radius-*`): xs 2 px, sm 4 px (inputs, small buttons), md 6 px (buttons), lg 10 px (cards), xl 16 px (panels, dialogs), full (chips, avatars). UI corners stay well below the mark's own (radius 17 on a 46-unit shape), so the logo keeps its character.
- **Elevation** (`--cr-shadow-sm|md|lg`, darker in dark mode): prefer a 1 px `border` over a shadow. Shadows are for things that float: menus, popovers, dialogs, toasts.
- **Motion**: `--cr-duration-fast` 120 ms, `--cr-duration-normal` 200 ms, `--cr-duration-slow` 320 ms, `--cr-ease`. Nothing loops except a running job.

## Iconography

- Use [Lucide](https://lucide.dev) (ISC licence): 24 px grid, 2 px stroke (1.75 px at 20 px and above), round caps and joins, `currentColor`. It matches the logo's rounded geometry and works as plain inline SVG, so the dashboard needs no icon font.
- Icons sit on 16 px (dense tables), 20 px (buttons, menus) or 24 px (empty states, navigation).
- An icon that carries meaning has a text label or an `aria-label`. Job states always pair glyph and text.
- No filled, duotone or 3D icon sets alongside Lucide. No clocks, robots or sparkles as a stand-in for "AI" or "scheduling": say "LLM job" or "agent" in words.

## Tokens

- [`tokens.css`](tokens.css): CSS custom properties, prefix `--cr-`. Light by default; dark follows `prefers-color-scheme`; `data-theme="light"` or `data-theme="dark"` forces a theme on `<html>` or on any container.
- [`tokens.json`](tokens.json): the same values for C#, Tailwind or a DaisyUI theme: `palette`, `color.light|dark`, `state.<Name>.light|dark.{fg,bg}`, and the type, space, radius and shadow scales.

```css
@import url("brand/tokens.css");
.job-chip--dead-lettered { color: var(--cr-state-dead-lettered); background: var(--cr-state-dead-lettered-bg); }
```

## Known limits

- The NuGet icon is transparent, as NuGet recommends. On a dark theme the Spruce C sits at 2.6 to 3.3:1 against typical backgrounds (`#252526` to `#0D1117`); the Saffron cell (7.5:1 and up) keeps it recognisable. Logos are exempt from WCAG contrast rules; if a host needs more, place `logo/cronlyn-mark-dark.svg` on a dark tile.
- The board and the social card load the fonts from Google Fonts. Offline they fall back to the system stacks above; the logo is unaffected.

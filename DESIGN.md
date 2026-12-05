---
name: Cronlyn Dashboard
description: The operator's instrument for Cronlyn, calm when healthy, unmistakable in an incident.
colors:
  # Dark theme (the approved rendering, data-theme="dark"); values from brand/tokens.css
  bg: "#0B1018"
  surface: "#141A24"
  raised: "#1F2734"
  sunken: "#070A10"
  border: "#333D4D"
  border-strong: "#5E6B7D"
  text: "#F1F4F7"
  muted: "#A9B4C2"
  subtle: "#7E8B9C"
  primary: "#3BBBA7"
  primary-hover: "#6FD3C1"
  on-primary: "#04241F"
  primary-subtle: "#0C2A27"
  accent: "#F7B23B"
  accent-text: "#FAC85C"
  on-accent: "#0B1018"
  focus: "#F7B23B"
  state-scheduled: "#A3A8F5"
  state-scheduled-bg: "#23283B"
  state-enqueued: "#6CB6EC"
  state-enqueued-bg: "#1B2B3A"
  state-running: "#3BBBA7"
  state-running-bg: "#132B2F"
  state-succeeded: "#8FD45A"
  state-succeeded-bg: "#202F23"
  state-skipped: "#A9B4C2"
  state-expired: "#F2A85B"
  state-expired-bg: "#302823"
  state-cancelled: "#CDD5DF"
  state-cancelled-bg: "#2A3038"
  state-dead-lettered: "#F7848C"
  state-dead-lettered-bg: "#31232B"
  # Light theme (data-theme="light")
  bg-light: "#FFFFFF"
  surface-light: "#F8FAFB"
  raised-light: "#FFFFFF"
  sunken-light: "#F1F4F7"
  border-light: "#E4E9EF"
  border-strong-light: "#7E8B9C"
  text-light: "#0B1018"
  muted-light: "#5E6B7D"
  subtle-light: "#7E8B9C"
  primary-light: "#0C7266"
  primary-hover-light: "#0A5C53"
  on-primary-light: "#FFFFFF"
  primary-subtle-light: "#EDFAF7"
  accent-light: "#F5A524"
  accent-text-light: "#9C5D05"
  on-accent-light: "#0B1018"
  focus-light: "#0C7266"
  state-scheduled-light: "#4A50C8"
  state-scheduled-bg-light: "#EDEEFA"
  state-enqueued-light: "#0A67A8"
  state-enqueued-bg-light: "#E7F0F6"
  state-running-light: "#0C7266"
  state-running-bg-light: "#E7F1F0"
  state-succeeded-light: "#3B7A12"
  state-succeeded-bg-light: "#EBF2E7"
  state-skipped-light: "#5E6B7D"
  state-expired-light: "#A1520A"
  state-expired-bg-light: "#F6EEE7"
  state-cancelled-light: "#465264"
  state-cancelled-bg-light: "#EDEEF0"
  state-dead-lettered-light: "#BE2532"
  state-dead-lettered-bg-light: "#F9E9EB"
typography:
  headline:
    fontFamily: "Instrument Sans, Inter, sans-serif"
    fontSize: "26px"
    fontWeight: 600
    lineHeight: 1.1
    letterSpacing: "-0.02em"
  metric:
    fontFamily: "Instrument Sans, Inter, sans-serif"
    fontSize: "30px"
    fontWeight: 600
    lineHeight: 1.2
    letterSpacing: "-0.02em"
    fontFeature: "tnum"
  title:
    fontFamily: "Instrument Sans, Inter, sans-serif"
    fontSize: "16px"
    fontWeight: 600
    lineHeight: 1.1
    letterSpacing: "-0.02em"
  title-sm:
    fontFamily: "Instrument Sans, Inter, sans-serif"
    fontSize: "14px"
    fontWeight: 600
    lineHeight: 1.1
    letterSpacing: "-0.02em"
  body:
    fontFamily: "Inter, ui-sans-serif, system-ui, sans-serif"
    fontSize: "14px"
    fontWeight: 400
    lineHeight: 1.5
  label:
    fontFamily: "Inter, ui-sans-serif, system-ui, sans-serif"
    fontSize: "13px"
    fontWeight: 500
  caption:
    fontFamily: "Inter, ui-sans-serif, system-ui, sans-serif"
    fontSize: "12px"
    fontWeight: 400
  mono:
    fontFamily: "JetBrains Mono, ui-monospace, monospace"
    fontSize: "13px"
    fontWeight: 500
  mono-caps:
    fontFamily: "JetBrains Mono, ui-monospace, monospace"
    fontSize: "11px"
    fontWeight: 500
    letterSpacing: "0.08em"
  sheet-title:
    fontFamily: "JetBrains Mono, ui-monospace, monospace"
    fontSize: "18px"
    fontWeight: 600
    letterSpacing: "normal"
rounded:
  xs: "2px"
  sm: "4px"
  md: "6px"
  inset: "8px"
  lg: "10px"
  xl: "16px"
  full: "9999px"
spacing:
  "1": "4px"
  "2": "8px"
  "3": "12px"
  "4": "16px"
  "5": "20px"
  "6": "24px"
components:
  button:
    backgroundColor: "{colors.raised}"
    textColor: "{colors.text}"
    typography: "{typography.body}"
    rounded: "{rounded.md}"
    padding: "0 12px"
    height: "36px"
  button-sm:
    typography: "{typography.label}"
    rounded: "{rounded.md}"
    padding: "0 10px"
    height: "30px"
  button-primary:
    backgroundColor: "{colors.primary}"
    textColor: "{colors.on-primary}"
    rounded: "{rounded.md}"
    padding: "0 12px"
    height: "36px"
  button-primary-hover:
    backgroundColor: "{colors.primary-hover}"
  button-ghost:
    backgroundColor: "transparent"
    textColor: "{colors.muted}"
    rounded: "{rounded.md}"
  button-ghost-hover:
    backgroundColor: "{colors.sunken}"
    textColor: "{colors.text}"
  button-icon:
    width: "36px"
    height: "36px"
    rounded: "{rounded.md}"
  segmented:
    textColor: "{colors.muted}"
    typography: "{typography.label}"
    rounded: "{rounded.md}"
    padding: "0 12px"
    height: "30px"
  segmented-selected:
    backgroundColor: "{colors.sunken}"
    textColor: "{colors.text}"
  chip:
    typography: "{typography.label}"
    rounded: "{rounded.full}"
    padding: "0 8px"
    height: "24px"
  chip-dead-lettered:
    backgroundColor: "{colors.state-dead-lettered-bg}"
    textColor: "{colors.state-dead-lettered}"
  chip-running:
    backgroundColor: "{colors.state-running-bg}"
    textColor: "{colors.state-running}"
  panel:
    backgroundColor: "{colors.surface}"
    rounded: "{rounded.lg}"
    padding: "20px"
  kpi-tile:
    backgroundColor: "{colors.surface}"
    textColor: "{colors.text}"
    rounded: "{rounded.lg}"
    padding: "16px 20px"
  input:
    backgroundColor: "{colors.raised}"
    textColor: "{colors.text}"
    typography: "{typography.body}"
    rounded: "{rounded.md}"
    padding: "0 10px"
    height: "36px"
  nav-item:
    textColor: "{colors.muted}"
    rounded: "{rounded.md}"
    padding: "7px 10px"
  nav-item-active:
    backgroundColor: "{colors.primary-subtle}"
    textColor: "{colors.primary}"
  approval-badge:
    backgroundColor: "{colors.accent}"
    textColor: "{colors.on-accent}"
    rounded: "{rounded.full}"
    height: "20px"
  sheet:
    backgroundColor: "{colors.raised}"
    textColor: "{colors.text}"
    padding: "20px 24px"
    width: "min(600px, 100vw)"
  toast:
    backgroundColor: "{colors.text}"
    textColor: "{colors.bg}"
    rounded: "{rounded.lg}"
    padding: "10px 10px 10px 16px"
  tooltip:
    backgroundColor: "{colors.raised}"
    textColor: "{colors.text}"
    rounded: "{rounded.md}"
    padding: "6px 10px"
  tabbar-phone:
    backgroundColor: "{colors.surface}"
    textColor: "{colors.muted}"
    padding: "4px 4px 6px"
---

<!-- markdownlint-disable MD024 MD025 MD036 -- Impeccable's DESIGN.md format: a front-matter name beside the H1, a "Named Rules" heading in every section, and the north star as an emphasised line. -->

# Design System: Cronlyn Dashboard

Derived from the approved hi-fi build (`.impeccable/mocks/hifi/home.html`, round 7, factory floor) and `brand/tokens.css`. Where the two disagree, see **Open points** at the end; nothing there has been resolved silently.

## Overview

**Creative North Star: "The Operator's Instrument"**

The dashboard is an instrument panel for a running scheduler: calm when healthy, unmistakable in an incident. One page per concern, reached from a sidebar; the Overview answers "is it fine, and if not, what do I do". Its signature is the factory floor, a three.js scene in which each queue is a belt, each worker a machine, succeeded jobs leave on a shipping belt and dead letters pile up on one pallet per error code. The scene carries real counts, and every part of it opens the same detail sheet as the tables do.

Density is that of an operations tool: 14 px body text, 36 px controls, 16 px gutters, flat bordered panels on an Ink ground. Colour is mostly neutral; Spruce marks the primary action and the running state, state colours carry meaning only alongside a Lucide glyph and a word, and Saffron is kept for approvals and the dark-theme focus ring. Precision does the impressing: tabular numbers, mono identifiers, verbatim error codes, plain-words schedules with the cron in a tooltip.

**Key Characteristics:**

- Ink neutrals in tonal layers (bg, surface, raised, sunken), 1 px borders, no decorative shadow.
- Eight job states, each a colour, a Lucide glyph and a name, never colour alone.
- Instrument Sans for headings and big numbers, Inter for UI, JetBrains Mono for anything an operator might copy.
- A live 3D floor with a DOM-label twin, a 2D SVG fallback and a static frame under reduced motion.
- Every action is reversible through its real inverse, offered in the toast.

## Colors

A neutral Ink instrument with one working accent (Spruce), one rare signal (Saffron) and a fixed state table. All values come from `brand/tokens.css`; the build maps them to short role names on `.app` (`--bg`, `--surface`, `--primary`, `--s-Running`, ...).

### Primary

- **Spruce** (`primary`): the primary button, links, the active nav item (on `primary-subtle`), selection, the caret, chart series that are not a state (LLM spend, duration p50/p95), the scene's hover highlight. Running shares Spruce on purpose: running is the system working.

### Secondary

- **Saffron** (`accent`, `accent-text`): the pending-approvals badge in the sidebar, the approval icon in Needs attention and on Approvals, the logo's cell, and the focus ring in the dark theme.

### State colours

Each state has a foreground and a tinted background and always appears with its glyph and name: Scheduled (calendar-clock), Enqueued (list-ordered), Running (loader-circle), Succeeded (circle-check), Skipped (skip-forward, outline chip), Expired (hourglass), Cancelled (ban), Dead-lettered (octagon-x). The state colours also carry non-execution meanings: Expired for warnings (Paused queue, Lost worker, Reconnecting banner), Dead-lettered for errors (failing jobs, Offline, destructive confirms), Succeeded for "all clear" and the Live dot.

### Neutral

- **Ink ground** (`bg`): the page.
- **Panel** (`surface`): sidebar, panels, KPI tiles, the phone tab bar.
- **Raised** (`raised`): buttons, inputs, sheets, tooltips, the palette dialog, the floor's slab.
- **Sunken** (`sunken`): wells: the scene background, log and stack-trace blocks, forms, hover rows, label plates in the scene.
- **Border** / **Border strong**: 1 px dividers and panel edges / input strokes, segmented controls, hover borders.
- **Text / Muted / Subtle**: primary text / secondary text and inactive nav / metadata, counts, table headers.

### Named Rules

**The Glyph-and-Word Rule.** A state is never shown by colour alone: chip, tab, attention row, run bar (with label) and legend all carry the glyph or the name.

**The Saffron Rarity Rule.** Saffron marks a person being waited on (approvals) and keyboard focus in the dark theme. It is not a highlight, a warning or a hover colour.

**The Queue Is Not Running Rule.** Queues are Active or Paused; Running is an execution state. An active queue uses the Running chip colours with a play glyph and the word Active.

## Typography

**Display Font:** Instrument Sans (with Inter, sans-serif)
**Body Font:** Inter (with ui-sans-serif, system-ui)
**Label/Mono Font:** JetBrains Mono (with ui-monospace)

**Character:** Instrument Sans gives headings and big numbers a firm, slightly technical voice; Inter keeps the UI quiet; JetBrains Mono marks what is data rather than prose.

### Hierarchy

- **Headline** (600, 26 px, 1.1, -0.02em): the page title, one per page. 22 px under the 600 px container width.
- **Metric** (600, 30 px, 1.2, tabular): KPI values, with a 15 px Inter unit (`EUR`, `%`). 24 px on phone.
- **Status** (Instrument Sans 600, 16 px): the health line under the Overview title ("2 jobs failing · 90 dead-lettered", "All clear").
- **Title** (600, 16 px): panel headings. **Title small** (600, 14 px): sub-headings inside panels and sheets.
- **Body** (400, 14 px, 1.5): everything else.
- **Label** (500, 13 px): small buttons, chips, KPI captions, panel sub-text.
- **Caption** (12 px): row metadata, legends, scene labels, sparkline windows (11 px).
- **Mono** (500, 13 px): job names, queue names, worker names, execution ids, error codes (12 px), cron expressions, tags. A job's own page uses it for its 24 px title; sheets use it at 18 px / 600 for the object's name.
- **Mono caps** (500, 11 px, 0.08em, uppercase): sidebar group names (Monitor, Configure, Govern); table headers use the same face at 12 px, 0.06em.

### Named Rules

**The Copyable Is Mono Rule.** Anything an operator might paste into a terminal, a search or a ticket (job, queue, worker, id, code, cron, tag) is JetBrains Mono. Prose, plain-words schedules and numbers are not.

**The Metric Number Rule.** Every count from 1 000 up is shown through Humanizer `ToMetric(decimals: 1)` (490 163 becomes 490.2k) with the exact value, space-grouped, in a tooltip. Counts below 1 000 are shown as is. Numbers are tabular. Error messages and codes are shown verbatim, never shortened or reworded.

## Layout

- **Shell:** a 232 px sidebar and a fluid main column; a 56 px top bar holding the ⌘K search button (up to 360 px), the Live / Reconnecting / Offline indicator and the theme toggle. The app frame is a size container (`container: app`), max 1440 px.
- **Page:** 24 px padding; the head (title, status or one-line description, page actions) sits 20 px above a 12-column grid with 16 px gaps.
- **Overview:** four KPI tiles (3 columns each), the Queues scene (8) beside Needs attention (4), Throughput (8) beside Next runs (4).
- **Rhythm:** panels pad 20 px with 14 px between their children; list rows pad 9-10 px with a 1 px top divider; small gaps of 4, 6, 8, 10 and 12 px inside controls.
- **Under 900 px (container):** the sidebar becomes a top strip with a Menu button; 4- to 8-column panels go to half width.
- **Under 600 px (container, phone):** 16 px page padding, a two-column grid with 12 px gaps, KPI tiles in pairs without sparklines, Needs attention moved first, the scene replaced by the queue table on the Overview, tables collapsed to cards (header hidden, low-priority cells hidden), and a sticky bottom tab bar (Overview, Runs, Dead letters with a count dot capped at 99+, Schedules, More).
- **Click budget:** every page is one click from anywhere (sidebar or ⌘K); every job, execution, queue, worker and action is at most two; three on phone, through More.

## Elevation & Depth

The 2D interface is flat and tonal: depth comes from the four Ink layers and 1 px borders, never from resting shadows. A shadow appears only on layers that float above the page: tooltip, side sheet, toast and the command palette or offline dialog. The 3D floor is the one place with real light: an orthographic camera, a hemisphere light and a single soft directional light casting PCF soft shadows onto a transparent shadow plane, with matte materials (roughness 0.85, metalness 0).

### Shadow Vocabulary

- **Float** (dark: `0 16px 40px rgb(0 0 0/.5), 0 2px 8px rgb(0 0 0/.35)`; light: `0 12px 32px rgb(11 16 24/.14), 0 2px 6px rgb(11 16 24/.08)`): sheet, toast, tooltip, palette, offline dialog. See Open points: this is the build's value, not `--cr-shadow-lg`.
- **Backdrop** (`rgb(5 8 13/.5)` behind a sheet, `.55` behind the palette and the offline dialog).

### Named Rules

**The Flat-At-Rest Rule.** Panels, tiles, buttons and inputs never carry a shadow. Hover changes a border (to border strong) or a fill (to sunken), not elevation.

**The Matte Floor Rule.** The 3D scene has no bloom and no glow. The only emissive light is a faint tint on running crates and the Spruce tint on the hovered belt, machine or pallet.

## Shapes

Gently rounded rectangles throughout. Controls, nav items, tooltips and table-row hovers use 6 px; panels, KPI tiles and toasts 10 px; inner wells (the scene, error blocks, logs, details, forms, selection bar, camera toolbar) 8 px; the command palette 16 px; chips, badges and the phone count dot are pills. Small label plates in the scene, keycaps and tags use 4 px; run bars and the timeline use 2-3 px tops. Borders are 1 px; the selected state tab is marked by a 2 px bottom border in its state colour. In 3D, belts, machines, crates and pallets are plain boxes on a slab floor; machines carry edge lines, intake and output ports and a cylindrical status lamp.

## Components

### Buttons

Quiet, bordered, one text run.

- **Shape:** 6 px corners, 1 px border, 36 px tall (small: 30 px, 13 px text; icon: 36 px square).
- **Default:** raised fill, border colour, text colour; hover moves the border to border strong (120 ms).
- **Primary:** Spruce fill and border, on-primary text; hover goes to primary hover. One primary per group: the action the context is about (Retry N dead-lettered, Resume queue, Trigger now, Approve, Delete for good).
- **Ghost:** transparent; muted text, sunken fill and text colour on hover. Used for navigation out of a panel ("All queues →", "Open job →") and icon-only controls (close, theme, details).
- **Disabled:** stays visible at 45 % opacity with `cursor: not-allowed` and a title naming the reason ("A succeeded execution cannot be retried").
- **Label:** a glyph plus one text run; a number inside a label is part of that run (`Retry 26`), never a separate loose node. A button never covers the text beside it and never shares a flex row with loose text.

### Segmented controls

A 1 px border-strong frame with 6 px corners; segments are 28 px line-height so the control matches the 30 px small button. The selected segment is sunken, text colour, 600. Used for Throughput range (1 h, 24 h, 7 d) and Dead letters grouping (By execution, By error).

### Chips and state badges

24 px pills, 13 px Inter 500, a 14 px glyph, the state's foreground on its tinted background. Skipped is an outline chip. In scene labels chips shrink to 20 px. The approvals badge is a 20 px Saffron pill with on-accent text.

### KPI tiles

Links to their page. Label row (glyph in the state colour, 13 px muted), metric, one caption line, and an 84 × 28 sparkline top right with its window named underneath ("last 60 min", "last 7 days"). The Dead-lettered tile turns its value red only when non-zero; with nothing to retry it drops the sparkline and says "Nothing to retry". Hover: border strong.

### Panels

Surface fill, 1 px border, 10 px corners, 20 px padding. The header row (`ph`) holds the title, a muted sub-line (what the figure measures, its window and time zone) and at most a small ghost link and a segmented control, wrapping when narrow.

### Attention rows

A three-column grid: a 20 px glyph in the state colour | the subject (mono, a button that opens its sheet) over a 12 px meta line (code · since, or count) | one small action (Retry N, Resume, Review). Rows hover to sunken; 1 px dividers between rows. The approval row uses the Saffron glyph. Empty state: a Succeeded check and one sentence listing what was checked.

### Inputs and filter bar

36 px, raised fill, 1 px border-strong stroke, 6 px corners, 14 px Inter. The search field carries a 16 px glyph at a 10 px inset. Every single select draws its arrow from two gradients at the inset (17 px and 12 px from the right edge) with 34 px right padding; under `forced-colors: active` it returns to the native arrow. Filters live in the query string.

### Navigation

- **Sidebar:** logo, then groups Monitor, Configure, Govern under mono-caps labels. Items are 7 × 10 px padded, 6 px corners, muted 500 text and a 16 px Lucide glyph; hover sunken, current `primary-subtle` with Spruce text. Counts sit right-aligned in subtle 12 px tabular figures; the Dead letters count turns red and 600 when non-zero; Approvals shows the Saffron badge. The footer holds the read-only notice and the version.
- **State tabs:** each with its glyph in the state colour and a subtle count; the current tab is text colour with a 2 px bottom border in its state colour.
- **Phone tab bar:** five equal cells, 11 px labels under glyphs, current in Spruce.
- **Command palette (⌘K):** 16 px-cornered dialog with a 44 px input, pages and jobs, arrow keys to move, Enter to open, Esc to close and return focus to the search button. `/` focuses the job filter.

### Side sheets

A modal `<dialog>` from the right, `min(600px, 100vw)` wide, full height, raised fill with a left border and the float shadow. On open it focuses itself (`tabindex="-1"`, no outline), so no ring shows until the keyboard moves. The header holds the object's name in 18 px mono and a ghost close button; then status chip, a definition list (120 px terms), the error block, latest runs as attention rows, and an action row. Backdrop click closes. Every sheet (queue, worker, pallet, tray, job, execution) is reachable from the scene, the attention list and the tables.

### Toasts and confirms

- **Toast:** an inverted pill (text colour fill, bg text, 10 px corners, float shadow), centred 24 px above the bottom, `popover="manual"`, `role="status"`, hidden after 6 s. It states what happened in numbers and offers the real inverse action as an underlined button: Pause → Resume, Retry → Cancel them, Cancel → Retry it, Trigger → Cancel it. Never "Undo". Bulk work shows progress (`<progress>`, pages of 50) and Stop in the same toast.
- **In-page confirm:** destructive actions (Delete, Remove) expand a Dead-lettered-tinted strip inline, focus its primary button ("Delete for good") and offer "Keep it". No modal.

### The factory floor (signature)

- **Mapping:** belt = queue, machine = worker, shipping belt at the back = succeeded, pallet = one error code. Crates are state-coloured: Enqueued while waiting, Running on top of machines (pulsing 6 %), Succeeded when they ship, Dead-lettered when they land.
- **Belts:** a slab with a slatted moving surface; the backlog packs against the gate at the machine end, two high past 12 crates. A paused belt stops and goes translucent. One crate per belt every 650 ms at constant speed, so crates never overlap.
- **Machines:** a slab box with edge lines, intake and output ports, a status lamp (Running, idle in subtle, lost in Expired); a lost machine is translucent.
- **Pallets:** a pallet holds 50, one Retry page; the 50th crate wraps it in film and a new open pallet goes on top, three wrapped at most. The Overview shows the top two codes plus Other; the floor page up to nine.
- **Capacity:** at most 5 belts and 4 machines on the Overview, 12 and 12 on the floor page; the rest are "+N queues" / "+N workers" links. More than three machines collapse their labels into one "N live workers" label.
- **Labels:** DOM buttons over an `aria-hidden` canvas, on 4 px sunken plates; each opens the same sheet as a click in 3D. At the reset view every label is kept inside the scene by refitting the camera, up to three passes (skipped under 520 px, where colliding labels hide instead). Belt and pallet labels stay where they point; the others step below a label they would cover. After a camera move a label that would cover another or leave the view hides until it clears.
- **Interaction:** hover tints the object Spruce and shows a tooltip; click opens its sheet; a drag of more than 5 px is never a click. The floor page adds orbit, pan and zoom and a camera toolbar (turn left, turn right, zoom in, zoom out, reset) in the scene's top-right corner, small ghost icon buttons in a raised 8 px group.
- **Fallback:** without WebGL a 2D SVG plan draws the same layout with the same labels and sheets, and the camera toolbar is hidden.
- **Motion:** under `prefers-reduced-motion`, or when the connection is not live, the scene renders one static frame; offline it also dims to 55 % and desaturates. The simulation updates the KPI, sidebar, pallet and Retry counts as crates land.

## Do's and Don'ts

### Do

- **Do** take every colour, font, radius and space from `brand/tokens.css`; the dashboard never hard-codes a value.
- **Do** pair every state colour with its Lucide glyph and its name.
- **Do** show counts from 1 000 up with `ToMetric(decimals: 1)` and the exact value in a tooltip; keep error messages verbatim.
- **Do** name the window of every sparkline and chart ("last 60 min", "finished per hour, last 24 h, UTC").
- **Do** keep a disabled action visible with the reason in its title.
- **Do** offer the real inverse action in the toast and write the action to the Audit log.
- **Do** make every 3D object reachable as a DOM button that opens the same sheet.
- **Do** show `:focus-visible` as a 2 px outline in the focus colour, offset 2 px.
- **Do** keep a job name a link to its job page and an execution id a button that opens its sheet.

### Don't

- **Don't** offer an "Undo"; offer the named inverse (Resume, Cancel them).
- **Don't** use Saffron for anything but approvals, the logo cell and focus.
- **Don't** call a queue Running.
- **Don't** put a shadow on a panel, tile, button or input.
- **Don't** let a scene label leave the scene or cover another label.
- **Don't** treat a drag on the floor as a click.
- **Don't** animate the scene under reduced motion or while not live.
- **Don't** use a glyph that stands in for scheduling or AI (clocks for "cron", robots, sparkles); Explain uses `message-square-text`.
- **Don't** put a small label above a sheet or page title (see Open points).

## Open points

The mock and the tokens disagree, or the mock carries something that should not become a rule:

1. **Off-scale type sizes.** The build uses 26 px (page title), 30 px (KPI), 24 px (job title, phone KPI), 15 px (KPI unit), 13 px (labels, pervasive) and 11 px. The brand scale is 12, 14, 16, 18, 22, 28, 36, 48, 64 px. Recorded as built in the frontmatter; decide whether to move the build onto the scale or add steps to `brand/build.mjs`.
2. **8 px radius.** Inner wells use 8 px; the brand scale has 6 px (md) and 10 px (lg) only. Recorded as `rounded.inset`; same decision as above.
3. **Off-scale spacing.** 6, 10, 14 and 18 px gaps and paddings appear; the brand scale steps 4, 8, 12, 16, 20, 24 px.
4. **Float shadow.** The build's `--shadow` is not `--cr-shadow-lg` (light `0 4px 8px rgb(11 16 24/.06), 0 12px 32px rgb(11 16 24/.12)`; dark `.35` / `.5`). The backdrop `rgb(5 8 13/.5)` is not a token either.
5. **Skipped background.** The build sets `--s-Skipped-bg: transparent` and draws Skipped as an outline chip; the tokens define `#EFF0F2` (light) and `#242A33` (dark).
6. **Theme default.** The mock starts in dark via `data-theme` on `.app` and remembers the choice; the tokens (and PRODUCT.md) default to the system preference with a forced theme only after a toggle.
7. **Focus colour by theme.** Focus is Saffron only in the dark theme; in light it is Spruce (tokens). "Saffron for focus" holds in dark only.
8. **Saffron outside approvals.** The read-only notice ("Read only: you lack jobs:write") uses `accent-text`, which breaks the Saffron Rarity Rule.
9. **Mono weight 600 not loaded.** Sheet titles (`600 18px JetBrains Mono`) and the job title use weight 600, but the build loads JetBrains Mono 400 and 500 only, so the browser synthesises bold.
10. **Fonts and icons from CDNs.** The mock loads Google Fonts, Lucide (unpkg) and three.js (jsDelivr); the product works offline with self-hosted fonts.
11. **Lane pause button target.** The hover-revealed pause/resume button in a belt label is 22 × 20 px, under the 24 × 24 px minimum target size.
12. **Sheet kicker (defect, not canonised).** Sheet headers carry a small label above the title ("Queue · priority 1 of 5", "Worker", "Pallet · error code"). A label above a heading is banned by the craft floor; fold the object type into the definition list or the title.
13. **Mock-only chrome.** The `.mock` control strip, the `#05080d` stage and the `#1f2734` frame outline are the mockup's harness, not part of the system.

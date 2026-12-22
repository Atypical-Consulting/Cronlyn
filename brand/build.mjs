// Cronlyn brand build: one source for the logo geometry and the design tokens.
// Writes logo/*.svg, favicon.svg, tokens.css, tokens.json, the PNG/ICO exports,
// and prints the WCAG contrast table used in BRAND.md. Fails if a text pair is below AA.
//
//   node brand/build.mjs            tokens + SVG + icons (needs rsvg-convert)
//   node brand/build.mjs --shots    also social-preview.png and brand-board.png (needs Google Chrome)
import { writeFileSync, mkdirSync, readFileSync, existsSync, rmSync } from 'node:fs';
import { execFileSync } from 'node:child_process';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const dir = dirname(fileURLToPath(import.meta.url));
const out = (p, s) => { mkdirSync(dirname(join(dir, p)), { recursive: true }); writeFileSync(join(dir, p), s); };

// ---------------------------------------------------------------- palette
const palette = {
  spruce:  { 50: '#EDFAF7', 100: '#D2F3EC', 200: '#A6E6D9', 300: '#6FD3C1', 400: '#3BBBA7', 500: '#18A08D', 600: '#0C7266', 700: '#0A5C53', 800: '#0A4F49', 900: '#08403B', 950: '#04241F' },
  saffron: { 50: '#FEF7E8', 100: '#FDEBC6', 200: '#FBD98C', 300: '#FAC85C', 400: '#F7B23B', 500: '#F5A524', 600: '#D98A0B', 700: '#9C5D05', 800: '#7D4A06', 900: '#5C3605' },
  ink:     { 0: '#FFFFFF', 25: '#F8FAFB', 50: '#F1F4F7', 100: '#E4E9EF', 200: '#CDD5DF', 300: '#A9B4C2', 400: '#7E8B9C', 500: '#5E6B7D', 600: '#465264', 700: '#333D4D', 800: '#1F2734', 900: '#141A24', 950: '#0B1018' },
};
const P = palette;

const theme = {
  light: {
    bg: P.ink[0], surface: P.ink[25], 'surface-raised': P.ink[0], 'surface-sunken': P.ink[50],
    border: P.ink[100], 'border-strong': P.ink[400],
    text: P.ink[950], 'text-muted': P.ink[500], 'text-subtle': P.ink[400],
    primary: P.spruce[600], 'primary-hover': P.spruce[700], 'on-primary': P.ink[0], 'primary-subtle': P.spruce[50],
    accent: P.saffron[500], 'accent-text': P.saffron[700], 'on-accent': P.ink[950],
    focus: P.spruce[600], 'logo-mark': P.spruce[600], 'logo-word': P.ink[950],
  },
  dark: {
    bg: P.ink[950], surface: P.ink[900], 'surface-raised': P.ink[800], 'surface-sunken': '#070A10',
    border: P.ink[700], 'border-strong': P.ink[500],
    text: P.ink[50], 'text-muted': P.ink[300], 'text-subtle': P.ink[400],
    primary: P.spruce[400], 'primary-hover': P.spruce[300], 'on-primary': P.spruce[950], 'primary-subtle': '#0C2A27',
    accent: P.saffron[400], 'accent-text': P.saffron[300], 'on-accent': P.ink[950],
    focus: P.saffron[400], 'logo-mark': P.spruce[400], 'logo-word': P.ink[50],
  },
};

// Job states. light/dark = text and icon colour; the chip tint is computed below.
// glyph = Lucide icon name: a state is never shown by colour alone.
const states = {
  Scheduled:    { semantic: 'pending', glyph: 'calendar-clock', light: '#4A50C8',     dark: '#A3A8F5' },
  Enqueued:     { semantic: 'info',    glyph: 'list-ordered',   light: '#0A67A8',     dark: '#6CB6EC' },
  Running:      { semantic: 'active',  glyph: 'loader-circle',  light: P.spruce[600], dark: P.spruce[400] },
  Succeeded:    { semantic: 'success', glyph: 'circle-check',   light: '#3B7A12',     dark: '#8FD45A' },
  Skipped:      { semantic: 'neutral', glyph: 'skip-forward',   light: P.ink[500],    dark: P.ink[300] },
  Expired:      { semantic: 'warning', glyph: 'hourglass',      light: '#A1520A',     dark: '#F2A85B' },
  Cancelled:    { semantic: 'neutral', glyph: 'ban',            light: P.ink[600],    dark: P.ink[200] },
  DeadLettered: { semantic: 'error',   glyph: 'octagon-x',      light: '#BE2532',     dark: '#F7848C' },
};
const semantic = {
  success: 'Succeeded', warning: 'Expired', error: 'DeadLettered', info: 'Enqueued',
};

// ---------------------------------------------------------------- colour maths
const rgb = h => [1, 3, 5].map(i => parseInt(h.slice(i, i + 2), 16));
const hex = c => '#' + c.map(v => Math.round(v).toString(16).padStart(2, '0')).join('').toUpperCase();
const mix = (a, b, t) => hex(rgb(a).map((v, i) => v * t + rgb(b)[i] * (1 - t)));
const lum = h => { const [r, g, b] = rgb(h).map(v => { v /= 255; return v <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4; }); return 0.2126 * r + 0.7152 * g + 0.0722 * b; };
const ratio = (a, b) => { const [x, y] = [lum(a), lum(b)].sort((m, n) => n - m); return (x + 0.05) / (y + 0.05); };
const r2 = n => Math.floor(n * 100) / 100; // floor so a printed 4.50 is really >= 4.5

for (const s of Object.values(states)) {
  s.lightBg = mix(s.light, theme.light.bg, 0.10);
  s.darkBg = mix(s.dark, theme.dark.bg, 0.16);
}

// ---------------------------------------------------------------- scales
const scales = {
  font: {
    display: "'Instrument Sans', 'Inter', ui-sans-serif, system-ui, -apple-system, 'Segoe UI', Roboto, sans-serif",
    body: "'Inter', ui-sans-serif, system-ui, -apple-system, 'Segoe UI', Roboto, 'Helvetica Neue', Arial, sans-serif",
    mono: "'JetBrains Mono', ui-monospace, 'Cascadia Code', 'SF Mono', Menlo, Consolas, monospace",
  },
  'text': { xs: '0.75rem', sm: '0.875rem', base: '1rem', lg: '1.125rem', xl: '1.375rem', '2xl': '1.75rem', '3xl': '2.25rem', '4xl': '3rem', '5xl': '4rem' },
  leading: { tight: '1.1', snug: '1.3', normal: '1.55', code: '1.6' },
  tracking: { tight: '-0.02em', normal: '0', wide: '0.06em' },
  weight: { regular: '400', medium: '500', semibold: '600', bold: '700' },
  space: { 0: '0', 1: '0.25rem', 2: '0.5rem', 3: '0.75rem', 4: '1rem', 5: '1.25rem', 6: '1.5rem', 8: '2rem', 10: '2.5rem', 12: '3rem', 16: '4rem', 24: '6rem' },
  radius: { xs: '2px', sm: '4px', md: '6px', lg: '10px', xl: '16px', full: '9999px' },
  shadow: {
    light: { sm: '0 1px 2px rgb(11 16 24 / 0.06)', md: '0 2px 4px rgb(11 16 24 / 0.06), 0 4px 12px rgb(11 16 24 / 0.08)', lg: '0 4px 8px rgb(11 16 24 / 0.06), 0 12px 32px rgb(11 16 24 / 0.12)' },
    dark: { sm: '0 1px 2px rgb(0 0 0 / 0.4)', md: '0 2px 4px rgb(0 0 0 / 0.35), 0 4px 12px rgb(0 0 0 / 0.35)', lg: '0 4px 8px rgb(0 0 0 / 0.35), 0 12px 32px rgb(0 0 0 / 0.5)' },
  },
  duration: { fast: '120ms', normal: '200ms', slow: '320ms' },
};

// ---------------------------------------------------------------- contrast report
const rows = []; let failed = false;
const check = (label, fg, bgs, min = 4.5) => {
  for (const [bgName, bg] of bgs) {
    const r = ratio(fg, bg); const ok = r >= min;
    if (!ok) failed = true;
    rows.push(`| ${label} | \`${fg}\` | ${bgName} \`${bg}\` | ${r2(r).toFixed(2)} | ${ok ? (r >= 7 ? 'AAA' : 'AA') : 'FAIL'}${min < 4.5 ? ' (3:1 UI)' : ''} |`);
  }
};
for (const m of ['light', 'dark']) {
  const t = theme[m]; const bgs = [['bg', t.bg], ['surface', t.surface], ['raised', t['surface-raised']]];
  rows.push(`| **${m}** | | | | |`);
  check('text', t.text, bgs);
  check('text-muted', t['text-muted'], bgs);
  check('primary (links)', t.primary, bgs);
  check('accent-text', t['accent-text'], bgs);
  check('on-primary', t['on-primary'], [['primary', t.primary]]);
  check('on-accent', t['on-accent'], [['accent', t.accent]]);
  check('border-strong', t['border-strong'], [['bg', t.bg], ['surface', t.surface]], 3);
  check('focus ring', t.focus, [['bg', t.bg], ['surface', t.surface]], 3);
  for (const [n, s] of Object.entries(states)) check(`state ${n}`, s[m], [['bg', t.bg], ['surface', t.surface], ['chip', s[m + 'Bg']]]);
}
const table = ['| Pair | Foreground | Background | Ratio | WCAG |', '| --- | --- | --- | --- | --- |', ...rows].join('\n');
out('contrast.md', `# Contrast report\n\nGenerated by \`node brand/build.mjs\`. Text pairs need 4.5:1 (AA, normal text); borders and focus rings need 3:1 (WCAG 1.4.11).\n\n${table}\n`);
console.log(table);
if (failed) { console.error('\nContrast check FAILED'); process.exit(1); }

// ---------------------------------------------------------------- tokens.css / tokens.json
const kebab = s => s.replace(/[A-Z]/g, (c, i) => (i ? '-' : '') + c.toLowerCase());
const vars = (obj, prefix) => Object.entries(obj).map(([k, v]) => `  --cr-${prefix}${k}: ${v};`).join('\n');
const themeVars = m => [
  vars(theme[m], 'color-'),
  ...Object.entries(states).map(([n, s]) => `  --cr-state-${kebab(n)}: ${s[m]};\n  --cr-state-${kebab(n)}-bg: ${s[m + 'Bg']};`),
  ...Object.entries(semantic).map(([k, n]) => `  --cr-color-${k}: var(--cr-state-${kebab(n)});\n  --cr-color-${k}-bg: var(--cr-state-${kebab(n)}-bg);`),
  vars(scales.shadow[m], 'shadow-'),
  `  color-scheme: ${m};`,
].join('\n');

const css = `/* Cronlyn design tokens. Generated by brand/build.mjs: edit the script, not this file.
   Light by default; dark follows prefers-color-scheme unless data-theme forces a theme.
   data-theme="light" | "dark" works on <html> or on any container. */

:root {
${Object.entries(palette).map(([n, sc]) => vars(Object.fromEntries(Object.entries(sc).map(([k, v]) => [`${n}-${k}`, v])), '')).join('\n')}

${vars(scales.font, 'font-')}
${vars(scales.text, 'text-')}
${vars(scales.leading, 'leading-')}
${vars(scales.tracking, 'tracking-')}
${vars(scales.weight, 'weight-')}
${vars(scales.space, 'space-')}
${vars(scales.radius, 'radius-')}
${vars(scales.duration, 'duration-')}
  --cr-ease: cubic-bezier(0.2, 0, 0, 1);
}

:root, [data-theme="light"] {
${themeVars('light')}
}

@media (prefers-color-scheme: dark) {
  :root:not([data-theme="light"]) {
${themeVars('dark').replace(/^/gm, '  ')}
  }
}

[data-theme="dark"] {
${themeVars('dark')}
}
`;
out('tokens.css', css);

const json = {
  $description: 'Cronlyn design tokens. Generated by brand/build.mjs.',
  palette,
  color: { light: theme.light, dark: theme.dark },
  state: Object.fromEntries(Object.entries(states).map(([n, s]) => [n, { semantic: s.semantic, glyph: s.glyph, light: { fg: s.light, bg: s.lightBg }, dark: { fg: s.dark, bg: s.darkBg } }])),
  semantic,
  ...scales,
};
out('tokens.json', JSON.stringify(json, null, 2) + '\n');

// ---------------------------------------------------------------- daisyui-theme.css (the dashboard's daisyUI theme)
// References to the tokens, not their values: one block serves both themes, and a stylesheet that overrides a token recolours the
// DaisyBlazor components too.
const token = name => `var(--cr-color-${name})`;
const daisyVars = Object.entries({
  'color-base-100': token('surface-raised'), 'color-base-200': token('surface'), 'color-base-300': token('surface-sunken'), 'color-base-content': token('text'),
  'color-primary': token('primary'), 'color-primary-content': token('on-primary'),
  'color-accent': token('accent'), 'color-accent-content': token('on-accent'),
  'color-neutral': token('text'), 'color-neutral-content': token('bg'),
  ...Object.fromEntries(Object.keys(semantic).map(k => [`color-${k}`, token(k)])),
  'radius-field': 'var(--cr-radius-md)', 'radius-box': 'var(--cr-radius-lg)', 'radius-selector': 'var(--cr-radius-full)',
  border: '1px', depth: '0', noise: '0',
}).map(([k, v]) => `  --${k}: ${v};`).join('\n');
out('daisyui-theme.css', `/* The Cronlyn daisyUI theme, for the dashboard's DaisyBlazor components. Generated by brand/build.mjs: edit the script, not this
   file. It names the tokens of tokens.css, which hold the light and the dark values and set color-scheme. Unlayered, so it wins over
   the themes daisyUI registers in its base layer. */

:root, [data-theme="light"], [data-theme="dark"] {
${daisyVars}
}
`);

// ---------------------------------------------------------------- logo geometry (hand-drawn, 1 unit = 1/64 of the mark)
// Mark: a rounded-square C (the recurring schedule) whose top stroke breaks;
// the detached cell is the next run, dispatched on time. Stroke 10, outer radius 17.
const MARK_C = 'M34 9h-8A17 17 0 0 0 9 26v12a17 17 0 0 0 17 17h29V45H26a7 7 0 0 1-7-7V26a7 7 0 0 1 7-7h8z';
const MARK_CELL = 'M43 9h9a3 3 0 0 1 3 3v4a3 3 0 0 1-3 3h-9a3 3 0 0 1-3-3v-4a3 3 0 0 1 3-3z';
// Wordmark "cronlyn": monoline geometric lowercase, stroke 8, x-height 36 (y 24..60), ascender 8, descender 74.
const WORD = [
  'M28 24H14A14 14 0 0 0 0 38v8a14 14 0 0 0 14 14h14v-8H14a6 6 0 0 1-6-6v-8a6 6 0 0 1 6-6h14z', // c
  'M35 60V24h12a12 12 0 0 1 12 12h-8a4 4 0 0 0-4-4h-4v28z', // r
  'M78 24h4a14 14 0 0 1 14 14v8a14 14 0 0 1-14 14h-4a14 14 0 0 1-14-14v-8a14 14 0 0 1 14-14zm0 8a6 6 0 0 0-6 6v8a6 6 0 0 0 6 6h4a6 6 0 0 0 6-6v-8a6 6 0 0 0-6-6z', // o
  'M103 60V24h18a14 14 0 0 1 14 14v22h-8V38a6 6 0 0 0-6-6h-10v28z', // n
  'M142 8h8v38a6 6 0 0 0 6 6h4v8h-4a14 14 0 0 1-14-14z', // l
  'M165 24h8v22a6 6 0 0 0 6 6h10V24h8v36a14 14 0 0 1-14 14h-14v-8h14a6 6 0 0 0 6-6h-10a14 14 0 0 1-14-14z', // y
  'M204 60V24h18a14 14 0 0 1 14 14v22h-8V38a6 6 0 0 0-6-6h-10v28z', // n
].join('');

const svg = (vb, w, h, body, title = 'Cronlyn') =>
  `<svg xmlns="http://www.w3.org/2000/svg" viewBox="${vb}" width="${w}" height="${h}" role="img" aria-label="${title}">\n${body}\n</svg>\n`;
const markBody = (c, cell) => `<path fill="${c}" d="${MARK_C}"/><path fill="${cell}" d="${MARK_CELL}"/>`;
// Lockup: mark scaled so it spans ascender to baseline (y 8..60), wordmark 20 units to its right.
const lockupBody = (c, cell, word) =>
  `<g transform="matrix(1.1304 0 0 1.1304 -10.174 -2.174)">${markBody(c, cell)}</g>\n<path fill="${word}" fill-rule="evenodd" transform="translate(72)" d="${WORD}"/>`;

const L = theme.light, D = theme.dark;
const variants = {
  light: [L['logo-mark'], L.accent, L['logo-word']],
  dark: [D['logo-mark'], D.accent, D['logo-word']],
  'mono-black': ['#000000', '#000000', '#000000'],
  'mono-white': ['#FFFFFF', '#FFFFFF', '#FFFFFF'],
};
for (const [v, [c, cell, word]] of Object.entries(variants)) {
  out(`logo/cronlyn-lockup-${v}.svg`, svg('0 8 308 66', 308, 66, lockupBody(c, cell, word)));
  out(`logo/cronlyn-mark-${v}.svg`, svg('0 0 64 64', 64, 64, markBody(c, cell)));
}
// currentColor versions, for inline SVG that should follow the surrounding text colour.
out('logo/cronlyn-lockup-mono.svg', svg('0 8 308 66', 308, 66, lockupBody('currentColor', 'currentColor', 'currentColor')));
out('logo/cronlyn-mark-mono.svg', svg('0 0 64 64', 64, 64, markBody('currentColor', 'currentColor')));

// Favicon: same mark, tighter crop, switches to the dark palette in dark browser chrome.
out('favicon.svg', `<svg xmlns="http://www.w3.org/2000/svg" viewBox="6 6 52 52" width="32" height="32">
<style>.c{fill:${L['logo-mark']}}.d{fill:${L.accent}}@media (prefers-color-scheme:dark){.c{fill:${D['logo-mark']}}.d{fill:${D.accent}}}</style>
<path class="c" d="${MARK_C}"/><path class="d" d="${MARK_CELL}"/>
</svg>
`);

// ---------------------------------------------------------------- rasters
const rsvg = (src, dst, w) => execFileSync('rsvg-convert', ['-w', String(w), join(dir, src), '-o', join(dir, dst)]);
// NuGet/app icons: the mark only, transparent, built-in 9/64 clear space.
rsvg('logo/cronlyn-mark-light.svg', 'icon-128.png', 128);
rsvg('logo/cronlyn-mark-light.svg', 'icon-512.png', 512);
rsvg('favicon.svg', 'favicon-32.png', 32);
rsvg('favicon.svg', 'favicon-16.png', 16);

// favicon.ico with 16 and 32 px PNG entries (PNG-in-ICO, supported by every current browser).
const pngs = [16, 32].map(s => [s, readFileSync(join(dir, `favicon-${s}.png`))]);
const head = Buffer.alloc(6 + 16 * pngs.length);
head.writeUInt16LE(0, 0); head.writeUInt16LE(1, 2); head.writeUInt16LE(pngs.length, 4);
let offset = head.length;
pngs.forEach(([s, buf], i) => {
  const e = 6 + 16 * i;
  head.writeUInt8(s, e); head.writeUInt8(s, e + 1); head.writeUInt16LE(1, e + 4); head.writeUInt16LE(32, e + 6);
  head.writeUInt32LE(buf.length, e + 8); head.writeUInt32LE(offset, e + 12); offset += buf.length;
});
writeFileSync(join(dir, 'favicon.ico'), Buffer.concat([head, ...pngs.map(p => p[1])]));

// ---------------------------------------------------------------- screenshots (optional)
if (process.argv.includes('--shots')) {
  const chrome = ['/Applications/Google Chrome.app/Contents/MacOS/Google Chrome', '/usr/bin/google-chrome', '/usr/bin/chromium'].find(existsSync);
  // Chrome on macOS can exit non-zero after writing the screenshot (display-link noise): judge by the file.
  const shot = (page, png, w, h) => {
    rmSync(join(dir, png), { force: true });
    try { execFileSync(chrome, ['--headless=new', '--hide-scrollbars', '--force-device-scale-factor=1', '--virtual-time-budget=4000',
      `--window-size=${w},${h}`, `--screenshot=${join(dir, png)}`, 'file://' + join(dir, page)], { stdio: 'ignore' }); }
    catch (e) { if (!existsSync(join(dir, png))) throw e; }
  };
  shot('social-preview.html', 'social-preview.png', 1280, 640);
  shot('brand-board.html', 'brand-board.png', 1440, Number(process.env.BOARD_HEIGHT || 5200));
}
console.log('\nbrand build ok');

// Builds the website into ../_site: the landing, every docs/*.md page, the tutorial, the comparison,
// the benchmarks and the architecture page. Docs are rendered from docs/*.md on every build, never copied
// by hand, so they cannot drift. Every link is relative, so the site works under /Cronlyn/ or anywhere.
// Fails if a script has a syntax error or an internal link or anchor does not resolve.
//
//   cd site && npm ci && node build.mjs
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { execFileSync } from 'node:child_process';
import MarkdownIt from 'markdown-it';
import { createHighlighter } from 'shiki';
import { loadApi } from './api.mjs';

const SITE = path.dirname(fileURLToPath(import.meta.url));
const ROOT = path.resolve(SITE, '..');
const DOCS = path.join(ROOT, 'docs');
const OUT = path.join(ROOT, '_site');
const BASE_URL = 'https://atypical-consulting.github.io/Cronlyn/';
const REPO = 'https://github.com/Atypical-Consulting/Cronlyn';
const OG_IMAGE = BASE_URL + 'brand/social-preview.png';
const NUGET = 'https://www.nuget.org/packages/Cronlyn';

// The version shown on the site is the latest listed stable Cronlyn on nuget.org, read at build time.
// No fallback: a red build beats a published page showing a stale version, and CI always has the network.
const VERSION = await fetch('https://api.nuget.org/v3/registration5-gz-semver2/cronlyn/index.json')
  .then((r) => { if (!r.ok) throw new Error(`HTTP ${r.status}`); return r.json(); })
  .then((d) => d.items.flatMap((p) => p.items ?? []).map((l) => l.catalogEntry)
    .filter((e) => e.listed !== false && !e.version.includes('-')).at(-1)?.version)
  .catch((e) => { throw new Error(`Cannot read the Cronlyn version from nuget.org: ${e.message}`); });
if (!VERSION) throw new Error('nuget.org lists no stable Cronlyn version');

// A syntax error in a page script leaves the whole landing inert, so stop the build on one.
for (const f of fs.readdirSync(path.join(SITE, 'js')).filter((f) => f.endsWith('.js'))) {
  execFileSync(process.execPath, ['--check', path.join(SITE, 'js', f)], { stdio: 'inherit' });
}

const read = (p) => fs.readFileSync(p, 'utf8');
const write = (rel, text) => { const p = path.join(OUT, rel); fs.mkdirSync(path.dirname(p), { recursive: true }); fs.writeFileSync(p, text); };
const copy = (from, rel) => { const p = path.join(OUT, rel); fs.mkdirSync(path.dirname(p), { recursive: true }); fs.cpSync(from, p, { recursive: true }); };
const esc = (s) => String(s).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
const unesc = (s) => s.replace(/&#10;/g, '\n').replace(/&lt;/g, '<').replace(/&gt;/g, '>').replace(/&quot;/g, '"').replace(/&#39;/g, "'").replace(/&amp;/g, '&');

// ---------------------------------------------------------------- highlighting (Shiki, brand themes)
// Colours are brand tokens; each pair clears 4.5:1 on the code surface (light #F1F4F7, dark #141A24).
const theme = (name, type, c) => ({
  name, type,
  colors: { 'editor.background': c.bg, 'editor.foreground': c.fg },
  tokenColors: [
    { scope: ['comment', 'punctuation.definition.comment'], settings: { foreground: c.comment, fontStyle: 'italic' } },
    { scope: ['keyword', 'storage', 'storage.type', 'storage.modifier', 'keyword.operator.new', 'constant.language', 'variable.language'], settings: { foreground: c.keyword } },
    { scope: ['string', 'string.quoted', 'punctuation.definition.string', 'constant.character.escape'], settings: { foreground: c.string } },
    { scope: ['constant.numeric'], settings: { foreground: c.number } },
    { scope: ['entity.name.type', 'entity.name.class', 'support.type', 'support.class', 'entity.other.inherited-class', 'storage.type.cs', 'entity.name.tag'], settings: { foreground: c.type } },
    { scope: ['entity.name.function', 'support.function', 'entity.other.attribute-name', 'support.type.property-name'], settings: { foreground: c.fn } },
  ],
});
const LIGHT = theme('cronlyn-light', 'light', { bg: '#F1F4F7', fg: '#0B1018', comment: '#5B6779', keyword: '#0A5C53', string: '#8A5204', number: '#9A4E09', type: '#454BBF', fn: '#0A5F9C' });
const DARK = theme('cronlyn-dark', 'dark', { bg: '#141A24', fg: '#F1F4F7', comment: '#8D99AA', keyword: '#6FD3C1', string: '#FAC85C', number: '#F2A85B', type: '#A3A8F5', fn: '#6CB6EC' });
const LANGS = { csharp: 'csharp', cs: 'csharp', 'c#': 'csharp', bash: 'bash', sh: 'bash', shell: 'bash', json: 'json', jsonc: 'json', xml: 'xml', csproj: 'xml', html: 'html' };
const shiki = await createHighlighter({ themes: [LIGHT, DARK], langs: ['csharp', 'bash', 'json', 'xml', 'html'] });
function highlight(code, lang) {
  const l = LANGS[(lang || '').toLowerCase()] || 'text';
  return shiki.codeToHtml(code.replace(/\n$/, ''), { lang: l, themes: { light: 'cronlyn-light', dark: 'cronlyn-dark' }, defaultColor: false })
    .replace('<pre class="shiki', `<pre data-lang="${esc(lang || 'text')}" class="shiki`);
}

// ---------------------------------------------------------------- markdown
function slugger() {
  const seen = new Map();
  return (text) => {
    const base = text.trim().toLowerCase().replace(/[^\p{L}\p{N}\s_-]/gu, '').replace(/\s/g, '-');
    const n = seen.get(base) ?? 0; seen.set(base, n + 1);
    return n ? `${base}-${n}` : base;
  };
}
function markdown({ html = false, rewrite = (h) => h } = {}) {
  const md = new MarkdownIt({ html, highlight: (code, lang) => highlight(code, lang) });
  let slug, toc;
  md.core.ruler.push('collect', (state) => {
    slug = slugger(); toc = [];
    const t = state.tokens;
    for (let i = 0; i < t.length; i++) {
      if (t[i].type !== 'heading_open') continue;
      const text = t[i + 1].children.map((c) => c.content).join('');
      const id = slug(text);
      t[i].attrSet('id', id);
      if (t[i].tag === 'h2') toc.push({ id, text, sub: [] });
      else if (t[i].tag === 'h3' && toc.length) toc.at(-1).sub.push({ id, text });
    }
  });
  const link = md.renderer.rules.link_open || ((t, i, o, e, s) => s.renderToken(t, i, o));
  md.renderer.rules.link_open = (t, i, o, e, s) => {
    const href = t[i].attrGet('href');
    if (href) t[i].attrSet('href', rewrite(href));
    return link(t, i, o, e, s);
  };
  // A number and its unit stay on one line (30 s, 1 h, 500 ms, 64 KB).
  const text = md.renderer.rules.text;
  md.renderer.rules.text = (t, i, o, e, s) => text(t, i, o, e, s).replace(/(\d) (ms|s|min|h|d|days?|hours?|minutes?|seconds?|[KMG]B|%)(?![\p{L}\d])/gu, '$1\u00a0$2');
  md.renderer.rules.table_open = () => '<div class="table"><table>\n';
  md.renderer.rules.table_close = () => '</table></div>\n';
  return { render: (src) => { const body = md.render(src); return { body, toc }; } };
}
const plain = (s) => s.replace(/`([^`]*)`/g, '$1').replace(/\[([^\]]*)\]\([^)]*\)/g, '$1').replace(/[*_]/g, '').replace(/\s+/g, ' ').trim();
function describe(src) {
  const para = src.split(/\n\s*\n/).map((b) => b.trim()).find((b) => b && !/^(#|```|\||-|>|<)/.test(b)) || '';
  const t = plain(para);
  return t.length > 158 ? t.slice(0, t.lastIndexOf(' ', 155)) + '...' : t;
}

// ---------------------------------------------------------------- layout for content pages
const LOCKUP = read(path.join(SITE, 'partials', 'lockup.svg')).trim();
// Three sections and GitHub. The tutorial and the architecture live in the docs menu.
const TOP = [
  ['docs/index.html', 'Docs', 'docs'],
  ['compare/index.html', 'Compare', 'compare'],
  ['benchmarks/index.html', 'Benchmarks', 'benchmarks'],
];
// Heading permalinks. Inline code of up to 30 characters never splits (job.RateLimit, CRN-INVALID-REQUEST); a longer
// token may break after its dots and slashes (Cronlyn.<wbr>EntityFrameworkCore), never in the middle of a name.
// Markdown tables get column scopes, are named by the heading above them, and every cell carries its column's name
// (data-label) so a table of three or more columns can stack on a phone. A "<them> | Cronlyn | Note" table (the
// coming-from pages) becomes a mapping: each row a them-to-Cronlyn pair with its note under it.
function cells(table) {
  const heads = [...(table.match(/<thead>[\s\S]*?<\/thead>/)?.[0] ?? '').matchAll(/<th[^>]*>([\s\S]*?)<\/th>/g)].map((m) => text(m[1]));
  const map = heads.length === 3 && heads[1] === 'Cronlyn' && heads[2] === 'Note';
  // The "Page | Covers" tables of docs/index.md follow one another: one column grid for all of them.
  const list = heads.join('|') === 'Page|Covers';
  let col = 0;
  return table
    .replace(/<tr>|<td( style="[^"]*")?>/g, (m, st) => {
      if (m === '<tr>') { col = 0; return m; }
      return `<td${st ?? ''} data-label="${esc(heads[col++] ?? '')}">`;
    })
    .replace('<div class="table">', `<div class="table${map ? ' table--map' : list ? ' table--list' : heads.length >= 3 ? ' table--stack' : ''}">`);
}
function enhance(html) {
  let last = '';
  return html
    .replace(/<(h[23]) id="([^"]+)">([\s\S]*?)<\/\1>/g, (_, h, id, inner) => `<${h} id="${id}">${inner}<a class="anchor" href="#${id}" aria-hidden="true" tabindex="-1">#</a></${h}>`)
    .replace(/<h[1-6] id="([^"]+)"|<div class="table"><table>/g, (m, id) => { if (id) { last = id; return m; } return `<div class="table"><table${last ? ` aria-labelledby="${last}"` : ''}>`; })
    .replace(/<th>|<th style=/g, (m) => (m === '<th>' ? '<th scope="col">' : '<th scope="col" style='))
    .replace(/<td><code>(Scheduled|Enqueued|Running|Succeeded|Skipped|Expired|Cancelled|DeadLettered)<\/code><\/td>/g, (_, st) => `<td><code class="st st--${st.toLowerCase()}">${st}</code></td>`)
    .replace(/<code>([^<]*)<\/code>/g, (_, c) => (unesc(c).length <= 30 ? `<code class="nw">${c}</code>` : `<code>${c.replace(/([./])(?=[A-Za-z])/g, '$1<wbr>')}</code>`))
    .replace(/<div class="table"><table(?: aria-labelledby="[^"]*")?>[\s\S]*?<\/table><\/div>/g, cells);
}
// Static search: one entry per section of every content page, written to search.json.
const SEARCH = [];
const text = (h) => unesc(h.replace(/<a class="anchor"[^>]*>#<\/a>/g, '').replace(/<[^>]+>/g, ' ')).replace(/\s+/g, ' ').trim();
function index(file, title, body) {
  for (const part of body.split(/(?=<h[1-3] id=")/)) {
    const m = part.match(/^<h([1-3]) id="([^"]+)">([\s\S]*?)<\/h\1>/);
    const x = text(m ? part.slice(m[0].length) : part).slice(0, 600);
    if (!m && !x) continue;
    SEARCH.push({ p: title, s: m ? text(m[3]) : title, u: file + (m && m[1] !== '1' ? '#' + m[2] : ''), x });
  }
}
// root: an absolute base for a page served at any depth (404.html), which is also kept out of the index and the search.
function page({ file, title, description, body, active, side = '', toc = [], foot = '', wide = false, root, search = true, cls = '' }) {
  const depth = file.split('/').length - 1;
  const r = root ?? (depth ? '../'.repeat(depth) : './');
  // Search titles carry what Cronlyn is, unless the page title already names it.
  const full = title.includes('Cronlyn') ? title : `${title} · Cronlyn .NET job scheduler`;
  const canonical = BASE_URL + file.replace(/index\.html$/, '');
  const nav = TOP.map(([href, label, key]) =>
    `<a href="${r}${href}"${key === active ? ' aria-current="page"' : ''}>${label}</a>`).join('');
  // H3 sit under their H2; on wide screens docs.js shows only those of the section being read.
  const items = (hs) => `<ol>${hs.map((h) => `<li><a href="#${h.id}">${esc(plain(h.text))}</a>${h.sub?.length ? items(h.sub) : ''}</li>`).join('')}</ol>`;
  const tocList = items(toc);
  const hasToc = toc.length > 1 && !wide;
  const tocHtml = hasToc ? `<nav class="toc" aria-label="On this page"><p class="toc__k">On this page</p>${tocList}</nav>` : '';
  // Phones and tablets: the docs menu and the on-page contents open from the top of the page, not after the article.
  const mbar = side || hasToc ? `<div class="mbar">${side ? `<details class="mnav"><summary>Docs menu <span>${esc(title)}</span></summary><nav aria-label="Documentation">${side}</nav></details>` : ''}${hasToc ? `<details class="mtoc"><summary>On this page</summary><nav aria-label="On this page">${tocList}</nav></details>` : ''}</div>` : '';
  body = enhance(body);
  if (!root && search) index(file, title, body);
  return `<!doctype html>
<html lang="en" data-root="${r}">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>${esc(full)}</title>
<meta name="description" content="${esc(description)}">
${root ? '<meta name="robots" content="noindex">' : `<link rel="canonical" href="${canonical}">`}
<meta property="og:type" content="article">
<meta property="og:site_name" content="Cronlyn">
<meta property="og:title" content="${esc(full)}">
<meta property="og:description" content="${esc(description)}">
<meta property="og:url" content="${canonical}">
<meta property="og:image" content="${OG_IMAGE}">
<meta property="og:image:width" content="1280">
<meta property="og:image:height" content="640">
<meta name="twitter:card" content="summary_large_image">
<meta name="twitter:image" content="${OG_IMAGE}">
<link rel="icon" href="${r}brand/favicon.svg" type="image/svg+xml">
<link rel="icon" href="${r}brand/favicon-32.png" sizes="32x32" type="image/png">
<link rel="preload" href="${r}fonts/inter.woff2" as="font" type="font/woff2" crossorigin>
<link rel="stylesheet" href="${r}brand/tokens.css">
<link rel="stylesheet" href="${r}css/docs.css">
<script src="${r}js/docs.js" defer></script>
</head>
<body>
<a class="skip" href="#content">Skip to content</a>
<header class="top">
  <a class="top__brand" href="${r}index.html" aria-label="Cronlyn home">${LOCKUP}</a>
  <nav class="top__nav" aria-label="Site">${nav}<a href="${REPO}">GitHub</a></nav>
  <button class="search-btn" type="button" data-search hidden aria-haspopup="dialog" aria-label="Search the docs" aria-keyshortcuts="/"><svg viewBox="0 0 16 16" aria-hidden="true"><circle cx="7" cy="7" r="4.75"/><path d="m10.5 10.5 3.25 3.25"/></svg><span>Search</span><kbd>/</kbd></button>
</header>
<div class="layout${side ? '' : ' layout--single'}${wide ? ' layout--wide' : ''}">
  ${side ? `<nav class="side" aria-label="Documentation">${side}</nav>` : ''}
  <main id="content" class="content">
    ${mbar}
    <article class="prose${cls ? ` ${cls}` : ''}">
${body}
    </article>
    ${foot}
  </main>
  ${tocHtml}
</div>
<footer class="site-foot">
  <span>Cronlyn is MIT-licensed. Built by Atypical Consulting. <a href="${NUGET}">Version ${VERSION} on nuget.org</a> · <a href="${r}docs/changelog.html">Changelog</a>.</span>
  <span><a href="${r}benchmarks/index.html">Benchmarks</a> · <a href="${r}architecture/index.html">Architecture</a> · <a href="${r}llms.txt">llms.txt</a> · <a href="${REPO}">GitHub</a></span>
</footer>
</body>
</html>
`;
}

// ---------------------------------------------------------------- start clean
fs.rmSync(OUT, { recursive: true, force: true });
fs.mkdirSync(OUT, { recursive: true });

// Static files and brand assets.
for (const dir of ['css', 'js', 'vendor', 'fonts', 'data']) copy(path.join(SITE, dir), dir);
fs.rmSync(path.join(OUT, 'js', 'cron.check.mjs'), { force: true });
copy(path.join(SITE, 'robots.txt'), 'robots.txt');
for (const f of ['tokens.css', 'favicon.svg', 'favicon.ico', 'favicon-32.png', 'icon-512.png', 'social-preview.png'])
  copy(path.join(ROOT, 'brand', f), `brand/${f}`);
copy(path.join(ROOT, 'brand', 'favicon.ico'), 'favicon.ico');

// Landing: the benchmark claim under the hero, computed from data/benchmarks.json. The build fails when the
// data stops backing it (placeholder data, or another library leads), so the claim can never outlive its numbers.
const benchProof = (() => {
  const data = JSON.parse(read(path.join(SITE, 'data', 'benchmarks.json')));
  if (data.status !== 'measured') throw new Error('the landing claims measured benchmarks, but data/benchmarks.json is not measured');
  const ranked = (scenario, higherWins) => {
    const rows = data.results.filter((r) => r.scenario === scenario).sort((a, b) => (higherWins ? b.value - a.value : a.value - b.value));
    if (rows[0]?.library !== 'Cronlyn') throw new Error(`the landing says Cronlyn leads "${scenario}", data/benchmarks.json says ${rows[0]?.library}: rewrite the hero claim`);
    return rows;
  };
  const [enq, enqNext] = ranked('Enqueue 10,000 jobs', true);
  const [lat, latNext] = ranked('Enqueue to start, no-op job', false);
  const others = [...new Set(data.results.map((r) => r.library).filter((l) => l !== 'Cronlyn'))].sort();
  const n = (v) => v.toLocaleString('en-US');
  return `<a href="benchmarks/index.html"><strong>Fastest in our benchmark</strong> against ${others.slice(0, -1).join(', ')} and ${others.at(-1)}: ` +
    `<strong>${n(enq.value)} jobs/s</strong> enqueued (next best ${n(enqNext.value)}) and <strong>${lat.value} ms</strong> median start latency (next best ${latNext.value} ms). <span class="hero__more">See the benchmarks →</span></a>`;
})();

// Landing: highlight its hand-written code blocks with the same themes.
write('index.html', read(path.join(SITE, 'index.html')).replaceAll('{{version}}', VERSION).replaceAll('{{nuget}}', NUGET).replaceAll('{{benchProof}}', benchProof).replace(
  /<pre( class="[^"]*")?><code class="(cs|sh|json|xml)">([\s\S]*?)<\/code><\/pre>/g,
  (_, cls, lang, code) => highlight(unesc(code), lang).replace('class="shiki', `class="${cls ? cls.slice(8, -1) + ' ' : ''}shiki`)));

// ---------------------------------------------------------------- docs
// Navigation follows the Documentation tables of docs/index.md: one menu section per H3 above a table, Overview first.
const indexSrc = read(path.join(DOCS, 'index.md'));
const order = [['index.md', 'Overview', 'Start']];
let section = 'Start';
for (const m of indexSrc.matchAll(/^### (.+)$|^\|\s*\[([^\]]+)\]\(([\w-]+\.md)\)\s*\|/gm)) {
  if (m[1]) section = m[1].trim();
  else order.push([m[3], m[2], section]);
}
const allDocs = fs.readdirSync(DOCS).filter((f) => f.endsWith('.md'));
for (const f of allDocs) if (!order.some(([o]) => o === f)) order.push([f, f.replace(/\.md$/, ''), 'Other']);

const docLink = (href) => {
  if (href === BASE_URL + 'api/') return '../api/index.html'; // the generated API reference
  if (/^(https?:|mailto:|#)/.test(href)) return href;
  const [p, hash] = href.split('#');
  const h = hash ? '#' + hash : '';
  if (/^[\w-]+\.md$/.test(p)) return p.replace(/\.md$/, '.html') + h;
  if (p === 'architecture/cronlyn.html') return '../architecture/index.html' + h;
  if (p === 'llms.txt') return 'llms.txt' + h;
  if (p === '../CHANGELOG.md') return 'changelog.html' + h;
  if (p.startsWith('images/')) return p + h;
  return `${REPO}/blob/main/${path.posix.normalize('docs/' + p)}${h}`; // anything outside docs: the repository
};
const docsMd = markdown({ rewrite: docLink });
// A docs page minus the `<!-- snippet: skip <reason> -->` markers the specs read before a C# block they must not compile.
const readDoc = (f) => read(path.join(DOCS, f)).replace(/^[ \t]*<!--\s*snippet:[^\n]*-->[ \t]*\n/gm, '');
// The date of a page's last commit. A shallow clone would give every page the date of its newest commit, so it
// shows no date at all (pages.yml checks out the full history).
const git = (...args) => { try { return execFileSync('git', ['-C', ROOT, ...args], { encoding: 'utf8' }).trim(); } catch { return ''; } };
const fullHistory = git('rev-parse', '--is-shallow-repository') === 'false';
const lastCommit = (rel) => (fullHistory ? git('log', '-1', '--format=%cs', '--', rel) : '');
const sourceLine = (rel, what) => {
  const date = lastCommit(rel);
  return `<p class="source">${what} <a href="${REPO}/edit/main/${rel}">Edit this page</a>${date ? ` · Last updated <time datetime="${date}">${date}</time>` : ''}.</p>`;
};
// Icons of the docs menu: 24px line icons drawn in the stroke style of the search button. Unknown pages get a page icon.
const ICONS = {
  'index.md': '<path d="M12 7v14"/><path d="M3 18a1 1 0 0 1-1-1V4a1 1 0 0 1 1-1h5a4 4 0 0 1 4 4 4 4 0 0 1 4-4h5a1 1 0 0 1 1 1v13a1 1 0 0 1-1 1h-6a3 3 0 0 0-3 3 3 3 0 0 0-3-3z"/>',
  'getting-started.md': '<circle cx="12" cy="12" r="10"/><path d="m10 8 6 4-6 4z"/>',
  'jobs.md': '<path d="M21 8a2 2 0 0 0-1-1.73l-7-4a2 2 0 0 0-2 0l-7 4A2 2 0 0 0 3 8v8a2 2 0 0 0 1 1.73l7 4a2 2 0 0 0 2 0l7-4A2 2 0 0 0 21 16z"/><path d="m3.3 7 8.7 5 8.7-5"/><path d="M12 22V12"/>',
  'scheduling.md': '<circle cx="12" cy="12" r="10"/><path d="M12 6v6l4 2"/>',
  'execution.md': '<path d="M13 2 3 14h9l-1 8 10-12h-9l1-8z"/>',
  'workflows.md': '<rect width="8" height="8" x="3" y="3" rx="2"/><path d="M7 11v4a2 2 0 0 0 2 2h4"/><rect width="8" height="8" x="13" y="13" rx="2"/>',
  'storage-and-clustering.md': '<ellipse cx="12" cy="5" rx="9" ry="3"/><path d="M3 5v14a9 3 0 0 0 18 0V5"/><path d="M3 12a9 3 0 0 0 18 0"/>',
  'observability.md': '<path d="M22 12h-4l-3 9L9 3l-3 9H2"/>',
  'alerts.md': '<path d="M6 8a6 6 0 0 1 12 0c0 7 3 9 3 9H3s3-2 3-9"/><path d="M10.3 21a1.94 1.94 0 0 0 3.4 0"/>',
  'integrations.md': '<path d="M9 2v6"/><path d="M15 2v6"/><path d="M12 17v5"/><path d="M5 8h14v3a7 7 0 0 1-14 0z"/>',
  'aspire.md': '<path d="m12 2 10 5-10 5L2 7z"/><path d="m2 17 10 5 10-5"/><path d="m2 12 10 5 10-5"/>',
  'dashboard.md': '<rect width="7" height="9" x="3" y="3" rx="1"/><rect width="7" height="5" x="14" y="3" rx="1"/><rect width="7" height="9" x="14" y="12" rx="1"/><rect width="7" height="5" x="3" y="16" rx="1"/>',
  'security.md': '<path d="M20 13c0 5-3.5 7.5-7.66 8.95a1 1 0 0 1-.67-.01C7.5 20.5 4 18 4 13V6a1 1 0 0 1 1-1c2 0 4.5-1.2 6.24-2.72a1.17 1.17 0 0 1 1.52 0C14.51 3.81 17 5 19 5a1 1 0 0 1 1 1z"/>',
  'llm-jobs.md': '<path d="m12 3 1.9 5.1L19 10l-5.1 1.9L12 17l-1.9-5.1L5 10l5.1-1.9z"/><path d="M19 15v4M17 17h4"/>',
  'python-jobs.md': '<path d="m4 17 6-6-6-6"/><path d="M12 19h8"/>',
  'node-jobs.md': '<path d="m4 17 6-6-6-6"/><path d="M12 19h8"/>',
  'mcp.md': '<path d="M12 22v-5"/><path d="M9 8V2"/><path d="M15 8V2"/><path d="M18 8v5a4 4 0 0 1-4 4h-4a4 4 0 0 1-4-4V8z"/>',
  'api.md': '<path d="M8 3H7a2 2 0 0 0-2 2v5a2 2 0 0 1-2 2 2 2 0 0 1 2 2v5a2 2 0 0 0 2 2h1"/><path d="M16 21h1a2 2 0 0 0 2-2v-5a2 2 0 0 1 2-2 2 2 0 0 1-2-2V5a2 2 0 0 0-2-2h-1"/>',
  'guides.md': '<path d="M3 5h.01"/><path d="M3 12h.01"/><path d="M3 19h.01"/><path d="M8 5h13"/><path d="M8 12h13"/><path d="M8 19h13"/>',
  'from-hangfire.md': '<path d="m16 3 4 4-4 4"/><path d="M20 7H4"/><path d="m8 21-4-4 4-4"/><path d="M4 17h16"/>',
  'from-quartz.md': '<path d="m16 3 4 4-4 4"/><path d="M20 7H4"/><path d="m8 21-4-4 4-4"/><path d="M4 17h16"/>',
  'from-tickerq.md': '<path d="m16 3 4 4-4 4"/><path d="M20 7H4"/><path d="m8 21-4-4 4-4"/><path d="M4 17h16"/>',
  'testing.md': '<path d="M9 3h6"/><path d="M10 3v6.5L4.5 19a1.5 1.5 0 0 0 1.3 2h12.4a1.5 1.5 0 0 0 1.3-2L14 9.5V3"/><path d="M7 15h10"/>',
  'production.md': '<rect width="8" height="4" x="8" y="2" rx="1"/><path d="M16 4h2a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H6a2 2 0 0 1-2-2V6a2 2 0 0 1 2-2h2"/><path d="m9 14 2 2 4-4"/>',
  'troubleshooting.md': '<circle cx="12" cy="12" r="10"/><circle cx="12" cy="12" r="4"/><path d="m4.93 4.93 4.24 4.24M14.83 9.17l4.24-4.24M14.83 14.83l4.24 4.24M9.17 14.83l-4.24 4.24"/>',
  'upgrading.md': '<circle cx="12" cy="12" r="10"/><path d="m16 12-4-4-4 4"/><path d="M12 16V8"/>',
  'reference.md': '<path d="M4 9h16M4 15h16M10 3 8 21M16 3l-2 18"/>',
  tutorial: '<path d="M14.106 5.553a2 2 0 0 0 1.788 0l3.659-1.83A1 1 0 0 1 21 4.619v12.764a1 1 0 0 1-.553.894l-4.553 2.277a2 2 0 0 1-1.788 0l-4.212-2.106a2 2 0 0 0-1.788 0l-3.659 1.83A1 1 0 0 1 3 19.381V6.618a1 1 0 0 1 .553-.894l4.553-2.277a2 2 0 0 1 1.788 0z"/><path d="M15 5.764v15"/><path d="M9 3.236v15"/>',
  architecture: '<rect x="16" y="16" width="6" height="6" rx="1"/><rect x="2" y="16" width="6" height="6" rx="1"/><rect x="9" y="2" width="6" height="6" rx="1"/><path d="M5 16v-3a1 1 0 0 1 1-1h12a1 1 0 0 1 1 1v3"/><path d="M12 12V8"/>',
  apiref: '<path d="m16 18 6-6-6-6"/><path d="m8 6-6 6 6 6"/>',
  changelog: '<path d="M3 12a9 9 0 1 0 9-9 9.75 9.75 0 0 0-6.74 2.74L3 8"/><path d="M3 3v5h5"/><path d="M12 7v5l4 2"/>',
  page: '<path d="M15 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V7z"/><path d="M14 2v5h6"/><path d="M16 13H8M16 17H8M10 9H8"/>',
};
const icon = (key) => `<svg viewBox="0 0 24 24" aria-hidden="true">${ICONS[key] ?? ICONS.page}</svg>`;
// The docs menu: a search field, then one collapsible group per section. Only the group of the current page is open;
// docs.js remembers the groups a reader opens or closes. The tutorial follows Getting started; the architecture is under
// Reference. Hrefs are relative to docs/; a page elsewhere (the tutorial) passes base '../docs/'.
const sideSearch = (up = '') => `<button class="side__search" type="button" data-search hidden aria-haspopup="dialog" aria-keyshortcuts="/"><svg viewBox="0 0 16 16" aria-hidden="true"><circle cx="7" cy="7" r="4.75"/><path d="m10.5 10.5 3.25 3.25"/></svg><span>Search the docs</span><kbd>/</kbd></button>${up}`;
const sections = [...new Set(order.map(([, , sec]) => sec))];
const sideItems = (sec) => [
  ...order.filter(([, , s]) => s === sec).flatMap(([g, l]) => [[g, g.replace(/\.md$/, '.html'), l, g],
    ...(g === 'getting-started.md' ? [['tutorial', '../tutorial/index.html', 'Tutorial', 'tutorial']] : [])]),
  ...(sec === 'Reference' ? [['architecture', '../architecture/index.html', 'Architecture', 'architecture'], ['apiref', '../api/index.html', 'API reference', 'apiref'], ['changelog', 'changelog.html', 'Changelog', 'changelog'], ['llms', 'llms.txt', 'llms.txt', 'page']] : []),
];
const side = (current, base = '') => sideSearch() + sections.map((sec) => {
  const list = sideItems(sec);
  const open = list.some(([key]) => key === current);
  return `<details class="side__g" data-sec="${esc(sec)}"${open ? ' open' : ''}><summary>${esc(sec)}<span class="side__n">${list.length}<span class="vh"> pages</span></span></summary><ol>${list.map(([key, href, l, ic]) =>
    `<li><a href="${base}${href}"${key === current ? ' aria-current="page"' : ''}>${icon(ic)}${esc(l)}</a></li>`).join('')}</ol></details>`;
}).join('');
const pager = (i) => {
  const prev = order[i - 1], next = order[i + 1];
  return `<nav class="pager" aria-label="Previous and next page">
      ${prev ? `<a href="${prev[0].replace(/\.md$/, '.html')}"><span>Previous</span>${esc(prev[1])}</a>` : '<span></span>'}
      ${next ? `<a class="pager__next" href="${next[0].replace(/\.md$/, '.html')}"><span>Next</span>${esc(next[1])}</a>` : '<span></span>'}
    </nav>`;
};
const pages = [];
order.forEach(([f, label], i) => {
  const src = readDoc(f);
  const title = (src.match(/^#\s+(.+)$/m)?.[1] ?? label).trim();
  const { body, toc } = docsMd.render(src);
  const file = `docs/${f.replace(/\.md$/, '.html')}`;
  write(file, page({ file, title: f === 'index.md' ? 'Documentation' : title, description: describe(src), body, active: 'docs', side: side(f), toc, foot: pager(i) + `
    ` + sourceLine(`docs/${f}`, `Generated from <a href="${REPO}/blob/main/docs/${f}">docs/${f}</a>. The executable specs in <code>tests/Cronlyn.Specs/Features</code> win when they disagree.`) }));
  copy(path.join(DOCS, f), `docs/${f}`); // raw Markdown, for llms.txt readers
  pages.push(file);
});
// Changelog: CHANGELOG.md as release-please writes it, rendered on every build. Its links are already absolute.
{
  const src = read(path.join(ROOT, 'CHANGELOG.md'));
  const { body, toc } = docsMd.render(src);
  const file = 'docs/changelog.html';
  write(file, page({ file, title: 'Changelog', description: 'Every Cronlyn release: features, bug fixes and breaking changes, newest first.', body, active: 'docs', side: side('changelog'), cls: 'prose--log', toc: toc.map((h) => ({ ...h, sub: [] })), // releases only, not their Features and Bug fixes
    foot: `<p class="source">Generated from <a href="${REPO}/blob/main/CHANGELOG.md">CHANGELOG.md</a>, written by release-please from the commit messages.</p>` }));
  pages.push(file);
}
// llms.txt: verbatim next to the raw pages, and at the root with links pointing into docs/.
copy(path.join(DOCS, 'llms.txt'), 'docs/llms.txt');
copy(path.join(DOCS, 'images'), 'docs/images');
// llms-full.txt: every docs page in the order of the docs menu, for a reader that wants it all in one request.
write('llms-full.txt', `# Cronlyn documentation, full text\n\n> Every page of ${BASE_URL}docs/, in the order of its menu. Version ${VERSION}.\n\n`
  + order.map(([f]) => `<!-- docs/${f} -->\n\n${readDoc(f).trim()}\n`).join('\n---\n\n'));
write('llms.txt', read(path.join(DOCS, 'llms.txt')).replace(/\]\(([\w-]+\.md(?:#[\w-]+)?)\)/g, '](docs/$1)'));

// ---------------------------------------------------------------- site pages (tutorial, compare, benchmarks)
const siteLink = (href) => {
  if (/^(https?:|mailto:|#|\.\.\/)/.test(href)) return href;
  const [p, hash] = href.split('#');
  const h = hash ? '#' + hash : '';
  const m = p.match(/^docs\/([\w-]+)\.md$/);
  if (m) return `../docs/${m[1]}.html${h}`; // tutorial and friends link docs by their source path
  return href;
};
function frontMatter(src) {
  const m = src.match(/^---\n([\s\S]*?)\n---\n/);
  const meta = {};
  if (m) for (const line of m[1].split('\n')) { const i = line.indexOf(':'); meta[line.slice(0, i).trim()] = line.slice(i + 1).trim(); }
  return { meta, body: m ? src.slice(m[0].length) : src };
}
const siteMd = markdown({ html: true, rewrite: siteLink });
const { renderCompare } = await import('./compare.mjs');
const compareData = JSON.parse(read(path.join(SITE, 'data', 'compare.json')));
// Cronlyn's column shows the version on nuget.org, like the rest of the site, so it never goes stale.
compareData.columns.find((c) => c.key === 'cronlyn').version = VERSION;
const compare = renderCompare(compareData);
for (const name of ['tutorial', 'compare']) {
  const { meta, body: src } = frontMatter(read(path.join(SITE, 'content', `${name}.md`)));
  let { body, toc } = siteMd.render(src);
  if (name === 'compare') body = compare.prose(body.replace('<!-- MATRIX -->', compare.matrix).replace('<!-- SOURCES -->', compare.sources));
  const file = `${name}/index.html`;
  const tutorial = name === 'tutorial';
  write(file, page({ file, title: meta.title, description: meta.description, body, active: tutorial ? 'docs' : name, side: tutorial ? side('tutorial', '../docs/') : '', toc, wide: !tutorial }));
  pages.push(file);
}

// Benchmarks: rendered at build time from data/benchmarks.json.
{
  const { renderBenchmarks } = await import('./bench.mjs');
  const data = JSON.parse(read(path.join(SITE, 'data', 'benchmarks.json')));
  const { meta, body: src } = frontMatter(read(path.join(SITE, 'content', 'benchmarks.md')));
  const rendered = siteMd.render(src);
  const toc = rendered.toc;
  const body = rendered.body.replace('<!-- RESULTS -->', renderBenchmarks(data, esc));
  const file = 'benchmarks/index.html';
  write(file, page({ file, title: meta.title, description: meta.description, body, active: 'benchmarks', toc }));
  pages.push(file);
}

// Architecture: the Archify render, framed by the site chrome.
// The render has no favicon, so the browser asks for /favicon.ico and gets a 404: add the brand one.
// It is the full-screen view of architecture/index.html, which is the page to index.
write('architecture/cronlyn.html', read(path.join(DOCS, 'architecture', 'cronlyn.html'))
  .replace('</head>', '<meta name="robots" content="noindex">\n<link rel="icon" href="../brand/favicon.svg" type="image/svg+xml">\n</head>'));
write('architecture/index.html', page({
  file: 'architecture/index.html', title: 'Architecture', active: 'docs', wide: true,
  description: 'The Cronlyn architecture: packages, storage, endpoints, external systems and trust boundaries.',
  body: `<div class="arch-head"><div>
<h1>Architecture</h1>
<p>Packages, storage, endpoints, external systems and trust boundaries. It follows the documentation; rendered with Archify from <a href="${REPO}/blob/main/docs/architecture/cronlyn.architecture.json">docs/<wbr>architecture/<wbr>cronlyn.architecture.json</a>.</p>
</div><a class="btn-primary" href="cronlyn.html">Open full screen</a></div>
<iframe class="arch" src="cronlyn.html" title="Cronlyn architecture diagram, interactive" loading="lazy"></iframe>`,
}));
pages.push('architecture/index.html');

// ---------------------------------------------------------------- API reference
// api/<package>/<type>.html for every type of every src/*/PublicAPI.Shipped.txt, signatures from that file and
// summaries from the XML documentation of the released package (see api.mjs). The build fails if a type has no page.
{
  const api = (await loadApi(VERSION)).filter((p) => p.types.length);
  // Namespaces and signatures read better without the namespace prefix and the nullable-reference markers.
  const bare = (s) => s.split(/("[^"]*")/).map((p, i) => (i % 2 ? p : p.replace(/(?<=[\w>\])])!/g, '').replace(/default\([^)]*\)/g, 'default').replace(/\b(?:[A-Za-z_]\w*\.)+(?=[A-Za-z_])/g, ''))).join('');
  const sig = (m) => {
    const mods = m.mods.length ? m.mods.join(' ') + ' ' : '';
    if (m.kind === 'property') return bare(`${mods}${m.type} ${m.name} { ${['get', 'set', 'init'].filter((a) => m.accessors.includes(a)).map((a) => a + ';').join(' ')} }`);
    if (m.kind === 'constructor') return bare(`${m.name}(${m.params.join(', ')})`);
    if (m.kind === 'method') return bare(`${mods}${m.ret} ${m.name}(${m.params.join(', ')})`);
    if (m.kind === 'constant') return bare(`${mods}${m.ret} ${m.name} = ${m.value}`);
    if (m.kind === 'value') return `${m.name} = ${m.value}`;
    return bare(`${mods}${m.ret} ${m.name}`);
  };
  const simple = (t) => (t.nested ? t.name.slice(t.nested.length + 1) : t.name.slice(t.name.lastIndexOf('.') + 1));
  // Long type and namespace names in headings break between words on a phone: CronlynDashboard<wbr>Service..., Microsoft.<wbr>Extensions.
  const breakable = (s) => s.replace(/([a-z])(?=[A-Z])|(\.)(?=[A-Za-z])/g, '$1$2<wbr>');
  const namespaceOf = (t) => { let top = t; while (top.nested) top = types.get(top.nested); return top.name.slice(0, top.name.lastIndexOf('.')); };
  const types = new Map(api.flatMap((p) => p.types).map((t) => [t.name, t]));
  const label = (t) => (t.members.some((m) => m.kind === 'value') ? 'Enum' : /^I[A-Z]/.test(simple(t)) ? 'Interface' : 'Type');
  const fileOf = new Map(); // type -> api/<package>/<file>.html
  for (const p of api) {
    const taken = new Set();
    for (const t of p.types) {
      let n = simple(t).replace(/<([^>]*)>/, (_, a) => '-' + a.split(',').length);
      if (taken.has(n.toLowerCase())) n = t.name.replace(/<([^>]*)>/, (_, a) => '-' + a.split(',').length);
      taken.add(n.toLowerCase());
      fileOf.set(t, `api/${p.package}/${n}.html`);
    }
  }
  const sideApi = (up, current) => `${sideSearch()}<p class="side__k">API reference</p><ol><li><a href="${up}index.html"${current === '' ? ' aria-current="page"' : ''}>${icon('apiref')}All packages</a></li>${api.map((p) => `<li><a href="${up}${p.package}/index.html"${p.package === current ? ' aria-current="page"' : ''}>${icon('jobs.md')}${esc(p.package)}</a></li>`).join('')}</ol>
    <p class="side__k">Also</p><ol><li><a href="${up}../docs/reference.html">${icon('reference.md')}Reference</a></li></ol>`;
  const source = (p) => `<p class="source">Generated from <a href="${REPO}/blob/main/src/${p.package}/PublicAPI.Shipped.txt">src/${p.package}/PublicAPI.Shipped.txt</a> and the XML documentation of <a href="https://www.nuget.org/packages/${p.package}/${VERSION}">${p.package} ${VERSION}</a> on nuget.org. A member without a summary was not documented in that release.</p>`;
  const cell = (s) => (s || '<span class="api-none">No summary in the released package.</span>');
  const GROUPS = [['constructor', 'Constructors'], ['property', 'Properties'], ['method', 'Methods'], ['constant', 'Constants'], ['field', 'Fields'], ['value', 'Values']];

  for (const p of api) {
    const written = [];
    for (const t of p.types) {
      const file = fileOf.get(t);
      const ids = new Map();
      const toc = [];
      let body = `<h1>${breakable(esc(simple(t)))}</h1>
<p class="api-meta">${label(t)} in <code>${esc(namespaceOf(t))}</code> · package <a href="index.html">${esc(p.package)}</a>${t.nested ? ` · nested in <a href="${path.basename(fileOf.get(types.get(t.nested)))}">${esc(simple(types.get(t.nested)))}</a>` : ''}</p>
<p>${cell(t.summary)}</p>
`;
      for (const [kind, title] of GROUPS) {
        const ms = t.members.filter((m) => m.kind === kind);
        if (!ms.length) continue;
        const gid = title.toLowerCase();
        toc.push({ id: gid, text: title });
        body += `<h2 id="${gid}">${title}</h2>\n` + ms.map((m) => {
          const base = (kind === 'constructor' ? 'ctor' : m.name).toLowerCase().replace(/[^a-z0-9_-]/g, '-').replace(/-+$/, '') || 'member';
          const n = ids.get(base) ?? 0; ids.set(base, n + 1);
          const id = n ? `${base}-${n}` : base;
          return `<div class="api-m"><h3 id="${id}"><code>${esc(kind === 'constructor' ? simple(t).replace(/<.*/, '') : m.name)}</code></h3>
<pre class="api-sig"><code>${esc(sig(m))}</code></pre>
<p>${cell(m.summary)}</p></div>`;
        }).join('\n') + '\n';
      }
      write(file, page({ file, title: `${simple(t)} (${p.package})`, description: t.summary.replace(/<[^>]+>/g, '') || `API reference of ${t.name}, in the ${p.package} package.`,
        body, active: 'docs', side: sideApi('../', p.package), toc, search: false, foot: source(p) }));
      SEARCH.push({ p: 'API reference', s: `${simple(t)} (${p.package})`, u: file, x: t.summary.replace(/<[^>]+>/g, '').slice(0, 300) });
      pages.push(file);
      written.push(t);
    }
    // One page per type, or no build: a type of PublicAPI.Shipped.txt that did not get its page fails here.
    const missing = p.types.filter((t) => !written.includes(t) || !fs.existsSync(path.join(OUT, fileOf.get(t))));
    if (missing.length) { console.error(`API reference: no page for ${missing.map((t) => t.name).join(', ')}`); process.exit(1); }

    const byNs = Map.groupBy(p.types, namespaceOf);
    const toc = [...byNs.keys()].map((ns) => ({ id: ns.toLowerCase().replace(/[^a-z0-9]+/g, '-'), text: ns }));
    const file = `api/${p.package}/index.html`;
    write(file, page({ file, title: `${p.package} API reference`, description: `Every public type of the ${p.package} package, ${VERSION}: signatures and summaries.`, active: 'docs', side: sideApi('../', p.package), toc, search: false,
      body: `<h1>${esc(p.package)}</h1>\n<p class="api-meta">${p.types.length} public types · <a href="https://www.nuget.org/packages/${p.package}/${VERSION}">version ${VERSION}</a></p>\n` + toc.map(({ id, text }) =>
        `<h2 id="${id}">${breakable(esc(text))}</h2>\n<div class="table"><table><thead><tr><th>Type</th><th>Summary</th></tr></thead><tbody>\n${byNs.get(text).map((t) => `<tr><td><a href="${path.basename(fileOf.get(t))}"><code>${esc(simple(t))}</code></a></td><td>${t.summary || ''}</td></tr>`).join('\n')}\n</tbody></table></div>`).join('\n'),
      foot: source(p) }));
    pages.push(file);
  }
  const file = 'api/index.html';
  write(file, page({ file, title: 'API reference', description: `Every public type of every Cronlyn package, version ${VERSION}: signatures from PublicAPI.Shipped.txt and summaries from the released XML documentation.`, active: 'docs', side: sideApi('', ''), search: false,
    body: `<h1>API reference</h1>
<p>Every public type of every package, generated from <code>PublicAPI.Shipped.txt</code> and the XML documentation of version ${VERSION} on nuget.org, so it matches what you install. For tasks and features, start with the <a href="../docs/index.html">documentation</a>; error codes, analyzers and defaults are in the <a href="../docs/reference.html">Reference</a>.</p>
<div class="table"><table><thead><tr><th>Package</th><th>Public types</th></tr></thead><tbody>
${api.map((p) => `<tr><td><a href="${p.package}/index.html"><code>${esc(p.package)}</code></a></td><td>${p.types.length}</td></tr>`).join('\n')}
</tbody></table></div>` }));
  SEARCH.push({ p: 'API reference', s: 'API reference', u: file, x: 'Every public type of every Cronlyn package.' });
  pages.push(file);
}

// GitHub Pages serves 404.html for any missing path under the site, at any depth: its links are absolute.
write('404.html', page({
  file: '404.html', title: 'Page not found', root: new URL(BASE_URL).pathname,
  description: 'This page does not exist. The Cronlyn docs, tutorial and comparison are one click away.',
  body: `<h1>Page not found</h1>
<p>This page does not exist, or it moved. Try the <a href="${new URL(BASE_URL).pathname}docs/index.html">documentation</a>, the search, or go back to the <a href="${new URL(BASE_URL).pathname}">home page</a>.</p>`,
}));

write('search.json', JSON.stringify(SEARCH));

// ---------------------------------------------------------------- sitemap
const urls = ['index.html', ...pages].map((p) => `  <url><loc>${BASE_URL}${p.replace(/index\.html$/, '')}</loc></url>`);
write('sitemap.xml', `<?xml version="1.0" encoding="UTF-8"?>\n<urlset xmlns="http://www.sitemaps.org/schemas/sitemap/0.9">\n${urls.join('\n')}\n</urlset>\n`);

// ---------------------------------------------------------------- link check
const ids = new Map();
const idsOf = (file) => {
  if (!ids.has(file)) ids.set(file, new Set([...read(file).matchAll(/\sid="([^"]+)"/g)].map((m) => m[1])));
  return ids.get(file);
};
const problems = [];
for (const rel of ['index.html', ...pages]) {
  const file = path.join(OUT, rel);
  for (const m of read(file).matchAll(/\s(?:href|src)="([^"]+)"/g)) {
    const url = unesc(m[1]);
    if (/^(https?:|mailto:|data:)/.test(url)) continue;
    const [p, hash] = url.split('#');
    let target = p ? path.resolve(path.dirname(file), p) : file;
    if (fs.existsSync(target) && fs.statSync(target).isDirectory()) target = path.join(target, 'index.html');
    if (!fs.existsSync(target)) { problems.push(`${rel}: missing ${url}`); continue; }
    if (hash && target.endsWith('.html') && !target.endsWith('architecture/cronlyn.html') && !idsOf(target).has(hash))
      problems.push(`${rel}: no #${hash} in ${path.relative(OUT, target)}`);
  }
}
if (problems.length) { console.error('Broken links:\n  ' + problems.join('\n  ')); process.exit(1); }
console.log(`Built ${pages.length + 1} pages into ${path.relative(process.cwd(), OUT) || OUT}. Links and anchors resolve.`);

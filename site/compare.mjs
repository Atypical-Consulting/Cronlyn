// Renders site/data/compare.json into the comparison matrix and its source list at build time.
// Rows are grouped by theme; each competitor cell carries a verdict mark and footnote links to dated sources.
// Fails the build if a Yes or Partial competitor cell has no source, or a cell names an unknown source.
const MARKS = {
  yes: ['Yes', 'documented and available'],
  partial: ['Partial', 'limited, or in a paid package'],
  no: ['No', 'documented as missing, or not found in its documentation'],
  reported: ['Reported', 'from our review, primary source still to add'],
  unknown: ['Not verified', 'no primary source found by the date above'],
};
// Lucide-style glyphs, 16 px grid, stroke drawn with currentColor.
const GLYPHS = {
  yes: '<circle cx="8" cy="8" r="6.25"/><path d="m5.4 8.2 1.8 1.8 3.4-3.7"/>',
  partial: '<circle cx="8" cy="8" r="6.25"/><path d="M8 1.75v12.5A6.25 6.25 0 0 0 8 1.75z" fill="currentColor" stroke="none"/>',
  no: '<circle cx="8" cy="8" r="6.25"/><path d="M5.25 8h5.5"/>',
  reported: '<circle cx="8" cy="8" r="6.25" stroke-dasharray="2.2 2.2"/><circle cx="8" cy="8" r="1" fill="currentColor" stroke="none"/>',
  unknown: '<circle cx="8" cy="8" r="6.25" stroke-dasharray="2.2 2.2"/>',
};

export function renderCompare(data) {
  const num = new Map(data.sources.map((s, i) => [s.id, i + 1]));
  const byId = new Map(data.sources.map((s) => [s.id, s]));
  const fn = (id, where) => {
    if (!num.has(id)) throw new Error(`compare.json: ${where} names unknown source "${id}"`);
    const s = byId.get(id);
    return `<a class="fn" href="#src-${num.get(id)}" aria-label="Source ${num.get(id)}: ${s.title}, checked ${s.checked}">${num.get(id)}</a>`;
  };
  const mark = (m) => `<span class="mk mk--${m}"><svg class="mk__g" viewBox="0 0 16 16" aria-hidden="true"><use href="#mk-${m}"/></svg>${MARKS[m][0]}</span>`;
  const cols = data.columns;

  const cell = (row, col) => {
    const c = row[col.key];
    if (!c || !MARKS[c.mark]) throw new Error(`compare.json: "${row.feature}" / ${col.key} needs a mark (${Object.keys(MARKS).join(', ')})`);
    const us = col.key === 'cronlyn';
    if (!us && (c.mark === 'yes' || c.mark === 'partial') && !(c.src || []).length)
      throw new Error(`compare.json: "${row.feature}" / ${col.key} says ${c.mark} without a source`);
    const refs = (c.src || []).map((id) => fn(id, `"${row.feature}" / ${col.key}`)).join('');
    const docs = (c.docs || []).map(([href, label]) => `<a href="${href}">${label}</a>`).join(', ');
    const note = [c.text, docs && (c.text ? `(${docs})` : docs)].filter(Boolean).join(' ');
    return `<td role="cell" data-label="${col.label}"${us ? ' class="us"' : ''}>${mark(c.mark)}${note || refs ? `<span class="cmp__note">${note}${refs ? `<span class="fns">${refs}</span>` : ''}</span>` : ''}</td>`;
  };

  // Only the marks the matrix uses: a legend entry with no cell behind it reads as a hidden gap.
  const used = new Set(data.groups.flatMap((g) => g.rows.flatMap((r) => data.columns.map((c) => r[c.key]?.mark))));
  const legend = `<dl class="legend" aria-label="Legend">${Object.entries(MARKS).filter(([k]) => used.has(k)).map(([k, [, d]]) => `<div><dt>${mark(k)}</dt><dd>${d}</dd></div>`).join('')}</dl>`;
  const defs = `<svg class="defs" width="0" height="0" aria-hidden="true" focusable="false">${Object.entries(GLYPHS).map(([k, g]) => `<symbol id="mk-${k}" viewBox="0 0 16 16">${g}</symbol>`).join('')}</svg>`;
  const head = `<thead role="rowgroup"><tr role="row"><th role="columnheader" scope="col">Feature</th>${cols.map((c) =>
    `<th role="columnheader" scope="col"${c.key === 'cronlyn' ? ' class="us"' : ''}>${c.label}${c.version ? ` <span class="cmp__ver">${c.version}</span>` : ''}</th>`).join('')}</tr></thead>`;
  const body = data.groups.map((g) => `<tbody role="rowgroup">
<tr role="row" class="cmp__group"><th role="rowheader" scope="rowgroup" colspan="${cols.length + 1}"><span>${g.label}</span></th></tr>
${g.rows.map((r) => `<tr role="row"><th role="rowheader" scope="row">${r.feature}</th>${cols.map((c) => cell(r, c)).join('')}</tr>`).join('\n')}
</tbody>`).join('\n');

  const matrix = `${defs}${legend}
<div class="matrix" role="region" aria-labelledby="matrix-caption" tabindex="0">
<table class="cmp" role="table">
<caption id="matrix-caption" class="vh">Features of Cronlyn, Hangfire, Quartz.NET and TickerQ, grouped by theme, as of ${data.asOf}</caption>
${head}
${body}
</table>
</div>`;

  const sources = `<ol class="sources">${data.sources.map((s, i) => `<li id="src-${i + 1}"><a href="${s.url}">${s.title}</a>${(s.also || []).map(([u, l]) => `, <a href="${u}">${l}</a>`).join('')} <span class="sources__d">checked <time datetime="${s.checked}">${s.checked}</time></span></li>`).join('\n')}</ol>`;

  // Footnotes in the page's prose: {{src:id}}.
  const prose = (html) => html.replace(/\{\{src:([\w-]+)\}\}/g, (_, id) => `<span class="fns">${fn(id, 'compare.md')}</span>`);
  return { matrix, sources, prose };
}

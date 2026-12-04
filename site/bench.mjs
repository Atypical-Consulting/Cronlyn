// Renders site/data/benchmarks.json into HTML at build time: one table per scenario and metric, the value
// cell carrying a bar scaled to the largest value, then the environments the numbers come from.
// Accepts either an array of rows or { status, note, results: [rows] }.
// Row: { scenario, library, storage, metric, value, unit, environment, date, commit, placeholder? }
// A dataset with status "placeholder", or any row with placeholder: true, is labelled as such everywhere:
// a callout, a tag on every scenario, hatched bars, and "Not measured" instead of a run.
const ORDER = ['Cronlyn', 'Hangfire', 'Quartz.NET', 'TickerQ'];
const LOWER_IS_BETTER = /^(ns|µs|us|ms|s|b|kb|mb|gb|bytes|allocated)$/i;

export function renderBenchmarks(data, esc) {
  const rows = Array.isArray(data) ? data : data.results || [];
  const placeholder = (!Array.isArray(data) && data.status === 'placeholder') || rows.some((r) => r.placeholder);
  const fmt = (v) => (Math.abs(v) >= 100 ? Math.round(v).toLocaleString('en-US') : (+v.toPrecision(3)).toString());
  const rank = (lib) => { const i = ORDER.indexOf(lib); return i < 0 ? ORDER.length : i; };

  const groups = new Map();
  for (const r of rows) {
    const key = `${r.scenario}\u0000${r.metric}\u0000${r.unit}`;
    if (!groups.has(key)) groups.set(key, []);
    groups.get(key).push(r);
  }

  let html = '';
  if (placeholder) {
    html += `<div class="callout callout--placeholder" role="note"><p><strong>Placeholder data.</strong> ${esc(data.note || 'These numbers are illustrative. They only show how the page will look once real BenchmarkDotNet results replace them.')}</p></div>\n`;
  }
  if (!rows.length) return html + '<p>No results yet.</p>';

  for (const list of groups.values()) {
    const { scenario, metric, unit } = list[0];
    list.sort((a, b) => rank(a.library) - rank(b.library) || String(a.storage).localeCompare(String(b.storage)));
    const max = Math.max(...list.map((r) => r.value)) || 1;
    const lower = LOWER_IS_BETTER.test(unit);
    const ph = placeholder || list.some((r) => r.placeholder);
    html += `<section class="bench${ph ? ' bench--placeholder' : ''}">
<h3>${esc(scenario)}${ph ? ' <span class="v v--partial">placeholder</span>' : ''}</h3>
<p class="bench__how">${esc(metric)} in ${esc(unit)}, ${lower ? 'lower is better' : 'higher is better'}.</p>
<div class="table"><table class="bench__t">
<caption class="vh">${esc(scenario)}: ${esc(metric)} in ${esc(unit)}${ph ? ', placeholder data, not measured' : ''}</caption>
<thead><tr><th scope="col">Library</th><th scope="col">Storage</th><th scope="col" class="bench__vh">${esc(metric)} (${esc(unit)})</th><th scope="col">Run</th></tr></thead>
<tbody>
${list.map((r) => {
    const us = r.library === 'Cronlyn';
    const run = r.placeholder || placeholder ? '<span class="bench__none">Not measured</span>' : `${esc(r.date)} <code>${esc(String(r.commit).slice(0, 12))}</code>`;
    return `<tr${us ? ' class="bench__us"' : ''}><th scope="row">${esc(r.library)}</th><td>${esc(r.storage)}</td><td class="bench__v"><span class="bench__bar" style="width:${((r.value / max) * 100).toFixed(1)}%" aria-hidden="true"></span><span class="bench__n">${fmt(r.value)}</span></td><td>${run}</td></tr>`;
  }).join('\n')}
</tbody></table></div>
</section>\n`;
  }

  const envs = [...new Set(rows.filter((r) => !r.placeholder && !placeholder).map((r) => r.environment))];
  html += `<h2>Environment</h2>\n${envs.length ? `<ul>${envs.map((e) => `<li>${esc(e)}</li>`).join('')}</ul>` : '<p>None yet: nothing on this page has been measured. Each real result will name its machine, OS, .NET and database versions here.</p>'}\n`;
  return html;
}

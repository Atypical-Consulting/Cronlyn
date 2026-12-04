// Renders site/data/benchmarks.json into HTML at build time: one bar chart and one table per
// scenario and metric, then the environments the numbers come from.
// Accepts either an array of rows or { status, note, results: [rows] }.
// Row: { scenario, library, storage, metric, value, unit, environment, date, commit, placeholder? }
// A dataset with status "placeholder", or any row with placeholder: true, is labelled as such everywhere.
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
    html += `<div class="callout callout--placeholder" role="note"><p><strong>Placeholder data.</strong> ${esc(data.note || 'These numbers are illustrative, not measured. They only show how the page will look once real BenchmarkDotNet results replace them.')}</p></div>\n`;
  }
  if (!rows.length) return html + '<p>No results yet.</p>';

  for (const list of groups.values()) {
    const { scenario, metric, unit } = list[0];
    list.sort((a, b) => rank(a.library) - rank(b.library) || String(a.storage).localeCompare(String(b.storage)));
    const max = Math.max(...list.map((r) => r.value)) || 1;
    const lower = LOWER_IS_BETTER.test(unit);
    const tag = placeholder || list.some((r) => r.placeholder) ? ' <span class="v v--partial">placeholder</span>' : '';
    html += `<section class="bench">
<h3>${esc(scenario)}: ${esc(metric)}${tag}</h3>
<p class="chart__note">${esc(unit)}, ${lower ? 'lower is better' : 'higher is better'}.</p>
<div class="chart${placeholder ? ' chart--placeholder' : ''}" aria-hidden="true">
${list.map((r) => `<div class="chart__row"><span class="chart__k">${esc(r.library)} <span class="chart__note">${esc(r.storage)}</span></span><span class="chart__track"><span class="chart__bar${r.library === 'Cronlyn' ? ' chart__bar--us' : ''}" style="width:${((r.value / max) * 82).toFixed(1)}%"></span><span class="chart__v" style="left:${((r.value / max) * 82).toFixed(1)}%">${fmt(r.value)} ${esc(unit)}</span></span></div>`).join('\n')}
</div>
<div class="table"><table>
<caption class="vh">${esc(scenario)}, ${esc(metric)} in ${esc(unit)}${placeholder ? ' (placeholder data)' : ''}</caption>
<thead><tr><th scope="col">Library</th><th scope="col">Storage</th><th scope="col">${esc(metric)} (${esc(unit)})</th><th scope="col">Date</th><th scope="col">Commit</th></tr></thead>
<tbody>
${list.map((r) => `<tr><td>${esc(r.library)}</td><td>${esc(r.storage)}</td><td>${fmt(r.value)}</td><td>${esc(r.date)}</td><td><code>${esc(String(r.commit).slice(0, 12))}</code></td></tr>`).join('\n')}
</tbody></table></div>
</section>\n`;
  }

  const envs = [...new Set(rows.map((r) => r.environment))];
  html += `<h2>Environment</h2>\n<ul>${envs.map((e) => `<li>${esc(e)}</li>`).join('')}</ul>\n`;
  return html;
}

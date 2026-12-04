/* Cronlyn landing: the page is a live surface driven by one simulated clock.
   Signature move: scroll is the FakeTimeProvider. Each pinned act owns a window of the clock
   (data-clock="from to", seconds after 2026-12-04 10:00:00 UTC); every panel computes its state
   from that clock, so scrolling back rewinds the scheduler. All data is demo data, in this file. */
/* global ScrollCraft, CronlynCron -- set by vendor/scrollcraft.js and js/cron.js, loaded before this file. */
(function () {
  'use strict';
  var T0 = Date.UTC(2026, 11, 4, 10, 0, 0);
  var reduce = matchMedia('(prefers-reduced-motion: reduce)').matches;
  var mobile = matchMedia('(max-width: 860px)');
  document.documentElement.classList.add('js');
  if (window.ScrollCraft) ScrollCraft.mount(document.body);

  // ------------------------------------------------------------------ helpers
  var $ = function (id) { return document.getElementById(id); };
  var pad = function (n) { return String(n).padStart(2, '0'); };
  function at(t) { return new Date(T0 + Math.round(t * 1000)); }
  function hms(t) { var d = at(t); return pad(d.getUTCHours()) + ':' + pad(d.getUTCMinutes()) + ':' + pad(d.getUTCSeconds()); }
  function iso(d) { return d.toISOString().replace('.000Z', 'Z'); }
  function num(n) { return n.toLocaleString('en-US').replace(/,/g, ' '); }
  function eur(x) { return '€' + x.toFixed(4); }
  function esc(s) { return String(s).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;'); }
  var STATES = {
    scheduled: ['scheduled', 'Scheduled'], enqueued: ['enqueued', 'Enqueued'], running: ['running', 'Running'],
    succeeded: ['succeeded', 'Succeeded'], dead: ['dead', 'DeadLettered']
  };
  function chip(s) { var x = STATES[s]; return '<span class="chip chip--' + s + '"><svg class="g"><use href="#g-' + x[0] + '"/></svg>' + x[1] + '</span>'; }
  function setHTML(el, html) { if (el && el._h !== html) { el.innerHTML = html; el._h = html; } }

  // ------------------------------------------------------------------ the clock
  var acts = [].slice.call(document.querySelectorAll('[data-clock]')).map(function (el) {
    var c = el.getAttribute('data-clock').split(' ').map(Number);
    return { el: el, a: c[0], b: c[1] };
  });
  function progress(el) {
    var r = el.getBoundingClientRect(), travel = r.height - innerHeight;
    if (travel <= 1) return r.top <= 0 ? 1 : 0;
    return Math.min(1, Math.max(0, -r.top / travel));
  }
  function clockNow() {
    var t = acts.length ? acts[0].a : 0;
    acts.forEach(function (x) { var p = progress(x.el); x.p = p; if (p > 0) t = x.a + p * (x.b - x.a); });
    return Math.round(t * 10) / 10;
  }

  // ------------------------------------------------------------------ 1 · overview data
  // Executions: enq = enqueued at, start, dur (seconds after 10:00:00).
  var HERO = [
    { name: 'heartbeat', sched: '*/30 * * * * *', ex: [30, 60, 90, 120].map(function (s) { return { enq: s, start: s, dur: 0.6 }; }) },
    { name: 'send-welcome-email', sched: 'on demand', ex: [{ enq: 0, start: 8, dur: 2.5 }, { enq: 20, start: 26, dur: 2.5 }, { enq: 45, start: 51, dur: 2.5 }] },
    { name: 'summarize-ticket', sched: 'queue ai', ex: [{ enq: 12, start: 40, dur: 34 }] },
    { name: 'nightly-report', sched: '0 2 * * * Europe/Brussels', ex: [] },
    { name: 'sync-invoices', sched: 'on demand', ex: [{ enq: 120, start: 999, dur: 0 }] }
  ];
  function stateOf(job, t) {
    var running = false, waiting = false, done = 0;
    job.ex.forEach(function (e) {
      if (e.start <= t && t < e.start + e.dur) running = true;
      else if (e.start + e.dur <= t) done++;
      else if (e.enq <= t) waiting = true;
    });
    return { state: running ? 'running' : waiting ? 'enqueued' : done ? 'succeeded' : 'scheduled', runs: done };
  }
  var slotsEl = $('slots'), slotCells = [];
  if (slotsEl) {
    HERO.forEach(function (job) {
      for (var c = 0; c < 24; c++) { var s = document.createElement('span'); s.className = 'slot'; slotsEl.appendChild(s); slotCells.push({ el: s, job: job, b0: c * 5, b1: c * 5 + 5 }); }
    });
  }
  function slotState(cell, t) {
    if (cell.b0 > t) return '';
    var out = '';
    cell.job.ex.forEach(function (e) {
      if (e.start < cell.b1 && e.start + e.dur > cell.b0 && e.start <= t) out = e.start + e.dur <= t ? 'succeeded' : 'running';
      else if (!out && e.enq < cell.b1 && e.enq <= t && e.start >= cell.b1) out = 'enqueued';
    });
    return out;
  }
  function renderHero(t) {
    var th = Math.min(t, 120);
    setHTML($('hero-jobs'), HERO.map(function (job) {
      var s = stateOf(job, th);
      if (job.name === 'nightly-report') s = { state: 'scheduled', runs: 0 };
      return '<tr><td>' + job.name + '</td><td class="sched">' + esc(job.sched) + '</td><td>' + chip(s.state) + '</td><td>' + s.runs + '</td></tr>';
    }).join(''));
    slotCells.forEach(function (cell) { var s = slotState(cell, th); if (cell.el._s !== s) { cell.el._s = s; if (s) cell.el.setAttribute('data-s', s); else cell.el.removeAttribute('data-s'); } });
    var st = stateOf(HERO[2], th).state, done = th >= 74;
    setHTML($('hero-pop'),
      '<dt>State</dt><dd>' + chip(st) + '</dd>' +
      '<dt>Queue</dt><dd>ai</dd>' +
      '<dt>Token budget</dt><dd>4 000</dd>' +
      '<dt>llm.alias</dt><dd>' + (done ? 'default' : 'pending') + '</dd>' +
      '<dt>llm.input_tokens</dt><dd>' + (done ? num(1204) : 'pending') + '</dd>' +
      '<dt>llm.output_tokens</dt><dd>' + (done ? num(236) : 'pending') + '</dd>');
  }

  // ------------------------------------------------------------------ 3 · retries
  var RETRY_AT = [0, 2, 6, 14, 30], R0 = 120, SPAN = 32, replayed = false;
  (function buildAxis() {
    var axis = $('retry-axis'); if (!axis) return;
    var html = '';
    RETRY_AT.forEach(function (rel, i) {
      if (i) { var prev = RETRY_AT[i - 1], d = rel - prev; html += '<span class="tick__band" style="left:' + ((prev + 0.8 * d) / SPAN * 100) + '%;width:' + (Math.min(0.4 * d, SPAN - prev - 0.8 * d) / SPAN * 100) + '%"></span>'; }
      html += '<span class="tick" data-i="' + i + '" style="left:' + (rel / SPAN * 100) + '%"><span class="tick__dot"></span>' + (i + 1) + '</span>';
      html += '<span class="axis__lbl" style="left:calc(' + (rel / SPAN * 100) + '% - 0.6rem)">' + (rel ? '+' + rel + 's' : '0s') + '</span>';
    });
    axis.insertAdjacentHTML('beforeend', html);
    var log = $('retry-log');
    log.innerHTML = RETRY_AT.map(function (rel, i) {
      var next = RETRY_AT[i + 1];
      return '<li data-at="' + (R0 + rel) + '"><time>' + hms(R0 + rel) + '</time><span>Attempt ' + (i + 1) + ': <span class="err">HttpRequestException</span> 503 Service Unavailable. ' +
        (next !== undefined ? 'Retry in ' + (next - rel) + 's.' : 'No attempts left.') + '</span></li>';
    }).join('') + '<li data-at="' + (R0 + 30.4) + '"><time>' + hms(R0 + 30.4) + '</time><span><span class="err">DeadLettered.</span> 5 attempts and their exceptions kept in storage.</span></li>';
  })();
  function retryState(t) {
    var rel = t - R0;
    if (rel < 0) return 'scheduled';
    if (rel >= 30.4) return replayed ? 'enqueued' : 'dead';
    for (var i = 0; i < RETRY_AT.length; i++) if (rel >= RETRY_AT[i] && rel < RETRY_AT[i] + 0.4) return 'running';
    return 'scheduled';
  }
  function retryAttempts(t) { var n = 0; RETRY_AT.forEach(function (r) { if (t - R0 >= r + 0.4) n++; }); return n; }
  function renderRetries(t) {
    var rel = Math.max(0, Math.min(SPAN, t - R0));
    if (t - R0 < 30.4 && replayed) { replayed = false; var x = $('retry-log').querySelector('.replay'); if (x) x.remove(); }
    setHTML($('retry-chip'), chip(retryState(t)));
    $('retry-head').style.left = (rel / SPAN * 100) + '%';
    [].forEach.call(document.querySelectorAll('#retry-axis .tick'), function (el) {
      if (t - R0 >= RETRY_AT[+el.getAttribute('data-i')]) el.setAttribute('data-done', ''); else el.removeAttribute('data-done');
    });
    markLog($('retry-log'), t);
    var dead = retryState(t) === 'dead';
    $('replay').disabled = !dead;
    $('replay-note').textContent = replayed ? 'Replayed: attempt 6 starts a fresh retry budget.' : dead ? 'Replays it with a fresh retry budget, as the dashboard does.' : 'Enabled once the job is dead-lettered.';
  }
  $('replay') && $('replay').addEventListener('click', function () {
    replayed = true;
    $('retry-log').insertAdjacentHTML('beforeend', '<li class="replay" data-at="0"><time>' + hms(lastT) + '</time><span><span class="ok">Replayed by you.</span> Attempt 6 enqueued, with a fresh budget of 5 attempts. Recorded in the audit log.</span></li>');
    lastT = -1; tick();
  });

  // log rows: visible once their time has come, the latest highlighted
  function markLog(log, t) {
    if (!log) return;
    var items = log.querySelectorAll('li'), last = null;
    [].forEach.call(items, function (li) {
      var future = +li.getAttribute('data-at') > t;
      li.classList.toggle('is-future', future);
      li.classList.remove('is-now');
      if (!future) last = li;
    });
    if (last) {
      last.classList.add('is-now');
      if (log.scrollHeight > log.clientHeight) log.scrollTop = Math.max(0, last.offsetTop - log.clientHeight + last.offsetHeight + 4);
    }
  }

  // ------------------------------------------------------------------ 5 · LLM job
  var L0 = 154, LSPAN = 32;
  var PRICE_IN = 2.5 / 1e6, PRICE_OUT = 10 / 1e6;
  var CALLS = [{ at: 23, inp: 1450, out: 310 }, { at: 26, inp: 1520, out: 280 }];
  var LLM_LOG = [
    [0, 'Enqueued in queue <span class="key">ai</span>.'],
    [1, 'Running on node-1.'],
    [2, '<span class="warn">Provider: HTTP 429</span>, Retry-After: 20s.'],
    [2.2, 'Rescheduled in 20s. Not counted as a retry. Jobs on chat client "primary" held back too.'],
    [22, 'Running on node-1.'],
    [23, 'Call 1: 1 450 in, 310 out. <span class="warn">Output does not match TicketSummary.</span>'],
    [23.2, 'Structured-output retry 1 of 2, with the validation error added to the prompt.'],
    [26, 'Call 2: 1 520 in, 280 out. <span class="ok">Valid TicketSummary.</span> MaxOutputTokens capped to 2 240.'],
    [26.3, '<span class="key">Output stored</span>, before HandleOutputAsync runs.'],
    [27, '<span class="err">HandleOutputAsync threw TimeoutException.</span> Retry in about 2s.', ''],
    [29, 'Attempt 2 on node-2: <span class="key">stored output reused, provider not called.</span>', 'peak'],
    [30, '<span class="ok">Succeeded.</span> 2 calls billed, 3 560 tokens, €0.0133.']
  ];
  var JOB_SEGS = [[0, 1, 'enqueued'], [1, 2.2, 'running'], [2.2, 22, 'scheduled'], [22, 27, 'running'], [27, 29, 'scheduled'], [29, 30, 'running'], [30, 32, 'succeeded']];
  var PROV_SEGS = [[2, 2.6, '429'], [23, 23.8, 'invalid'], [26, 26.8, 'valid'], [29, 30, 'none', 'not called']];
  (function buildLlm() {
    var log = $('llm-log'); if (!log) return;
    log.innerHTML = LLM_LOG.map(function (e) {
      return '<li data-at="' + (L0 + e[0]) + '"' + (e[2] ? ' class="' + e[2] + '"' : '') + '><time>' + hms(L0 + e[0]) + '</time><span>' + e[1] + '</span></li>';
    }).join('');
    function lane(id, segs) {
      $(id).innerHTML = segs.map(function (s, i) {
        return '<span class="seg seg--' + s[2] + '" data-i="' + i + '" style="left:' + (s[0] / LSPAN * 100) + '%;width:0"></span>';
      }).join('');
    }
    lane('lane-job', JOB_SEGS); lane('lane-provider', PROV_SEGS);
  })();
  function llmUsage(t) {
    var rel = t - L0, u = { tokens: 0, calls: 0, cost: 0 };
    CALLS.forEach(function (c) { if (rel >= c.at) { u.tokens += c.inp + c.out; u.calls++; u.cost += c.inp * PRICE_IN + c.out * PRICE_OUT; } });
    return u;
  }
  function llmState(rel) {
    if (rel < 0) return 'scheduled';
    for (var i = JOB_SEGS.length - 1; i >= 0; i--) if (rel >= JOB_SEGS[i][0]) return JOB_SEGS[i][2];
    return 'enqueued';
  }
  function renderLlm(t) {
    var rel = t - L0, u = llmUsage(t), r = Math.max(0, Math.min(LSPAN, rel));
    setHTML($('llm-chip'), chip(llmState(rel)));
    $('m-tokens').textContent = num(u.tokens);
    $('m-tokens-bar').style.transform = 'scaleX(' + (u.tokens / 4000) + ')';
    $('m-calls').textContent = u.calls;
    $('m-cost').textContent = eur(u.cost);
    var flat = rel >= 29;
    $('m-calls-box').classList.toggle('is-flat', flat);
    $('m-cost-box').classList.toggle('is-flat', flat);
    function grow(id, segs) {
      [].forEach.call($(id).children, function (el, i) {
        var s = segs[i], w = Math.max(0, Math.min(s[1], r) - s[0]);
        el.style.width = (w / LSPAN * 100) + '%';
        el.style.visibility = w > 0 ? 'visible' : 'hidden';
        if (s[3] && w > 0 && !el.firstChild) el.innerHTML = '<span class="seg__lbl">' + s[3] + '</span>';
        if (s[3] && w <= 0 && el.firstChild) el.innerHTML = '';
      });
    }
    grow('lane-job', JOB_SEGS); grow('lane-provider', PROV_SEGS);
    var lanes = $('lane-head').parentNode, track = $('lane-job');
    $('lane-head').style.left = (track.offsetLeft + track.offsetWidth * r / LSPAN) + 'px';
    markLog($('llm-log'), t);
    void lanes;
  }

  // ------------------------------------------------------------------ status bar and nav
  var HERO_LLM = { tokens: 1204 + 236, cost: 1204 * PRICE_IN + 236 * PRICE_OUT };
  function renderStatus(t) {
    var th = Math.min(t, 120), exec = 0;
    HERO.forEach(function (j) { exec += stateOf(j, th).runs; });
    exec += retryAttempts(t);
    var rel = t - L0; if (rel >= 27) exec++; if (rel >= 30) exec++;
    var u = llmUsage(t), heroDone = th >= 74;
    var d = at(t);
    setHTML($('clock'), '<span class="status__date">' + d.getUTCFullYear() + '-' + pad(d.getUTCMonth() + 1) + '-' + pad(d.getUTCDate()) + ' </span>' + hms(t));
    $('clock').setAttribute('datetime', iso(d));
    $('s-exec').textContent = exec;
    $('s-dead').textContent = retryState(t) === 'dead' ? 1 : 0;
    $('s-tokens').textContent = num(u.tokens + (heroDone ? HERO_LLM.tokens : 0));
    $('s-cost').textContent = eur(u.cost + (heroDone ? HERO_LLM.cost : 0));
  }
  var navLinks = [].slice.call(document.querySelectorAll('[data-nav]'));
  var sections = navLinks.map(function (a) { return document.getElementById(a.getAttribute('data-nav')); });
  function renderNav() {
    var mid = innerHeight * 0.4, cur = 0;
    sections.forEach(function (s, i) { if (s && s.getBoundingClientRect().top <= mid) cur = i; });
    // At the bottom of the page nothing comes after the last section: it has finished, not still running.
    var end = innerHeight + scrollY >= document.documentElement.scrollHeight - 2;
    navLinks.forEach(function (a, i) {
      var st = i < cur || (end && i === cur) ? 'succeeded' : i === cur ? 'running' : 'scheduled';
      if (a._st === st) return;
      a._st = st; a.setAttribute('data-state', st);
      a.querySelector('use').setAttribute('href', '#g-' + st);
      if (i === cur) a.setAttribute('aria-current', 'location'); else a.removeAttribute('aria-current');
    });
    return cur;
  }

  // ------------------------------------------------------------------ hero planes (depth)
  var planes = [].slice.call(document.querySelectorAll('[data-plane]'));
  var heroAct = document.getElementById('overview');
  function renderPlanes() {
    if (reduce || !heroAct) return;
    // Phones stack the planes in one column: drifting them would slide the slot grid over the copy.
    if (mobile.matches) { planes.forEach(function (el) { el.style.transform = ''; }); return; }
    var p = progress(heroAct);
    planes.forEach(function (el) { el.style.transform = 'translate3d(0,' + (-p * parseFloat(el.getAttribute('data-plane')) * 110).toFixed(1) + 'px,0)'; });
  }

  // ------------------------------------------------------------------ loop
  var lastT = -1, queued = false, statusEl = $('status');
  function tick() {
    queued = false;
    renderPlanes();
    var cur = renderNav();
    var t = clockNow();
    if (t !== lastT) {
      lastT = t;
      renderHero(t); renderRetries(t); renderLlm(t); renderStatus(t); renderCron();
    }
    statusEl.setAttribute('data-sc-verify-state', t.toFixed(1) + '|' + cur);
  }
  function request() { if (!queued) { queued = true; requestAnimationFrame(tick); } }
  addEventListener('scroll', request, { passive: true });
  addEventListener('resize', function () { lastT = -1; request(); });
  tick();

  // ------------------------------------------------------------------ code files: open on desktop, closed in pinned stages on phones
  if (mobile.matches) [].forEach.call(document.querySelectorAll('.stage details.file, #jobs details.file + details.file'), function (d) { d.open = false; });

  // ------------------------------------------------------------------ copy buttons
  [].forEach.call(document.querySelectorAll('[data-copy]'), function (b) {
    b.addEventListener('click', function () {
      var text = b.getAttribute('data-copy');
      (navigator.clipboard ? navigator.clipboard.writeText(text) : Promise.reject()).then(function () {
        b.setAttribute('data-copied', '');
        var label = b.getAttribute('aria-label');
        if (label) b.setAttribute('aria-label', 'Copied');
        else { b._t = b.textContent; b.textContent = 'Copied'; }
        setTimeout(function () { b.removeAttribute('data-copied'); if (label) b.setAttribute('aria-label', label); else b.textContent = b._t; }, 1600);
      }, function () {});
    });
  });

  // ------------------------------------------------------------------ 6 · MCP tool calls (computed locally from the demo state)
  var JOB_IDS = { 'heartbeat': 'demo-0001', 'send-welcome-email': 'demo-0002', 'summarize-ticket': 'demo-0003', 'nightly-report': 'demo-0004', 'sync-invoices': 'demo-0005' };
  var LABEL = { scheduled: 'Scheduled', enqueued: 'Enqueued', running: 'Running', succeeded: 'Succeeded', dead: 'DeadLettered' };
  function json(o) { return esc(JSON.stringify(o, null, 2)); }
  function audit(tool, args, result) {
    var ol = $('audit'), none = ol.querySelector('.audit__none'); if (none) none.remove();
    ol.insertAdjacentHTML('afterbegin', '<li>' + hms(lastT) + ' ops-agent ' + tool + ' ' + esc(JSON.stringify(args)) + ' <span class="dim">→ ' + esc(result) + '</span></li>');
  }
  var TOOLS = {
    list_jobs: function (t) {
      var th = Math.min(t, 120);
      var items = HERO.map(function (j) {
        var s = j.name === 'sync-invoices' ? retryState(t) : j.name === 'nightly-report' ? 'scheduled' : stateOf(j, th).state;
        if (j.name === 'summarize-ticket' && t >= L0) s = llmState(t - L0);
        var next = j.name === 'heartbeat' ? iso(at((Math.floor(t / 30) + 1) * 30)) : j.name === 'nightly-report' ? '2026-12-05T01:00:00Z' : null;
        return { id: JOB_IDS[j.name], name: j.name, state: LABEL[s], nextRun: next };
      });
      return { args: {}, result: { items: items, cursor: null } };
    },
    explain_failure: function (t) {
      var dead = retryState(t) === 'dead';
      if (!dead) return { args: { jobId: 'demo-0005' }, result: { summary: 'sync-invoices has not failed for good: it is ' + LABEL[retryState(t)] + '. Scroll back to Retries to let it fail.' } };
      return {
        args: { jobId: 'demo-0005' },
        result: {
          summary: 'sync-invoices failed 5 times between 10:02:00 and 10:02:30 with HttpRequestException (503 Service Unavailable).',
          probableCause: 'The invoicing API was unavailable for the whole retry window.',
          suggestedFixes: ['Check the invoicing API status.', 'Replay the job with retry_job once it answers.'],
          basedOn: { attempts: 5, logLines: ['10:02:30 GET https://invoices.example/api/sync?api_key=[REDACTED]', '10:02:30 Response 503 Service Unavailable'] },
          explainer: 'rules (no LLM configured)'
        }
      };
    },
    dry_run: function (t) {
      var args = { jobName: 'generate-report', cron: '0 6 * * MON', dryRun: true };
      var next = CronlynCron.next(CronlynCron.parse(args.cron), at(t), 5).map(iso);
      audit('schedule_job', args, 'dry run, valid, nothing changed');
      return { tool: 'schedule_job', args: args, result: { valid: true, changed: false, nextOccurrences: next } };
    },
    not_exposed: function () {
      var args = { jobName: 'charge-order', payload: { orderId: 981 } };
      audit('schedule_job', args, 'refused, CRN-MCP-JOB-NOT-EXPOSED');
      return { tool: 'schedule_job', args: args, error: true, result: { isError: true, code: 'CRN-MCP-JOB-NOT-EXPOSED', message: 'charge-order is not exposed to MCP.', fix: 'Add it to ExposeJobs, or schedule it from code.', helpLink: 'https://cronlyn.dev/errors/CRN-MCP-JOB-NOT-EXPOSED' } };
    },
    delete_job: function () {
      var args = { jobId: 'demo-0001' };
      audit('delete_job', args, 'refused, CRN-MCP-FORBIDDEN');
      return { args: args, error: true, result: { isError: true, code: 'CRN-MCP-FORBIDDEN', message: 'delete_job needs the jobs:delete permission.', fix: 'Map one of this caller\'s roles, scopes or claims to jobs:delete in cronlyn.Security(...).', helpLink: 'https://cronlyn.dev/errors/CRN-MCP-FORBIDDEN' } };
    }
  };
  [].forEach.call(document.querySelectorAll('[data-tool]'), function (b) {
    b.addEventListener('click', function () {
      var key = b.getAttribute('data-tool'), r = TOOLS[key](lastT);
      var name = r.tool || key;
      [].forEach.call(document.querySelectorAll('[data-tool]'), function (x) { x.setAttribute('aria-pressed', x === b ? 'true' : 'false'); });
      setHTML($('mcp-out'), '<pre><span class="call">→ ' + name + ' ' + json(r.args) + '</span>\n<span class="muted">← tool result (simplified), ' + hms(lastT) + '</span>\n<span class="' + (r.error ? 'err' : 'ok') + '">' + json(r.result) + '</span></pre>');
    });
  });

  // ------------------------------------------------------------------ 8 · try a schedule
  var cronInput = $('cron');
  function renderCron() {
    if (!cronInput || !window.CronlynCron) return;
    var out = $('cron-out'), from = at(Math.max(lastT, 0));
    try {
      var next = CronlynCron.next(CronlynCron.parse(cronInput.value), from, 5);
      setHTML(out, next.length
        ? '<p>Next 5 runs after ' + iso(from) + ' (UTC):</p><ol>' + next.map(function (d) { return '<li>' + iso(d).replace('T', ' ') + '</li>'; }).join('') + '</ol>'
        : '<p>No run in the next 5 years.</p>');
    } catch (e) {
      var unsupported = /not supported by this page/.test(e.message);
      setHTML(out, '<p class="err">' + esc(e.message) + '</p>' + (unsupported ? '' : '<p>Cronlyn reports invalid expressions in code at build time, as CRN010.</p>'));
    }
  }
  cronInput && cronInput.addEventListener('input', renderCron);
  renderCron();
})();

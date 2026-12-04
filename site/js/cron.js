/* A small cron reader for the page: 5 fields, or 6 with seconds first, evaluated in UTC.
   It mirrors the schedules shown on the site, not every Cronlyn feature: no time zones, no L/W/#.
   Exposes globalThis.CronlynCron = { parse, next }. Check: node site/js/cron.check.mjs */
(function (g) {
  'use strict';
  var FIELDS = [
    { name: 'second', min: 0, max: 59 },
    { name: 'minute', min: 0, max: 59 },
    { name: 'hour', min: 0, max: 23 },
    { name: 'day of month', min: 1, max: 31 },
    { name: 'month', min: 1, max: 12, names: ['JAN','FEB','MAR','APR','MAY','JUN','JUL','AUG','SEP','OCT','NOV','DEC'] },
    { name: 'day of week', min: 0, max: 7, names: ['SUN','MON','TUE','WED','THU','FRI','SAT'] }
  ];

  function fail(msg) { var e = new Error(msg); e.cron = true; throw e; }

  function value(tok, f) {
    var up = tok.toUpperCase();
    if (f.names) { var i = f.names.indexOf(up); if (i > -1) return i + (f.name === 'month' ? 1 : 0); }
    if (!/^\d+$/.test(tok)) fail('Invalid cron expression, ' + f.name + ' must be ' + f.min + '-' + f.max);
    var n = +tok;
    if (n < f.min || n > f.max) fail('Invalid cron expression, ' + f.name + ' must be ' + f.min + '-' + f.max);
    return n;
  }

  // Returns { any: bool, set: bool[] } for one field.
  function field(src, f) {
    var set = new Array(f.max + 1).fill(false);
    var any = src === '*' || src === '?';
    if (src === '?' && f.name.indexOf('day') !== 0) fail('Invalid cron expression, ? is only allowed in the day fields');
    src.split(',').forEach(function (part) {
      if (part === '') fail('Invalid cron expression, empty value in ' + f.name);
      var step = 1, range = part, slash = part.indexOf('/');
      if (slash > -1) {
        range = part.slice(0, slash);
        var s = part.slice(slash + 1);
        if (!/^\d+$/.test(s) || +s === 0) fail('Invalid cron expression, step in ' + f.name + ' must be a positive number');
        step = +s;
      }
      var lo, hi;
      if (range === '*' || range === '?') { lo = f.min; hi = f.max; }
      else if (range.indexOf('-') > -1) {
        var ab = range.split('-');
        if (ab.length !== 2) fail('Invalid cron expression, bad range in ' + f.name);
        lo = value(ab[0], f); hi = value(ab[1], f);
        if (lo > hi) fail('Invalid cron expression, range in ' + f.name + ' goes backwards');
      } else { lo = value(range, f); hi = slash > -1 ? f.max : lo; }
      for (var v = lo; v <= hi; v += step) set[v] = true;
    });
    if (f.name === 'day of week' && set[7]) { set[0] = true; }
    return { any: any, set: set };
  }

  function parse(expr) {
    var parts = String(expr).trim().split(/\s+/).filter(Boolean);
    if (parts.length === 1 && parts[0] === '') parts = [];
    if (parts.length !== 5 && parts.length !== 6) fail('Invalid cron expression, expected 5 fields (or 6 with seconds first), got ' + parts.length);
    if (parts.length === 5) parts.unshift('0');
    if (parts.some(function (p) { return /[LW#]/.test(p.toUpperCase().replace(/(JAN|FEB|MAR|APR|MAY|JUN|JUL|AUG|SEP|OCT|NOV|DEC|SUN|MON|TUE|WED|THU|FRI|SAT)/g, '')); }))
      fail('L, W and # are valid in Cronlyn but not supported by this page');
    return parts.map(function (p, i) { return field(p, FIELDS[i]); });
  }

  // Next `count` UTC occurrences strictly after `from` (a Date). Gives up after 5 years.
  function next(fields, from, count) {
    var sec = fields[0], min = fields[1], hr = fields[2], dom = fields[3], mon = fields[4], dow = fields[5];
    var out = [];
    var d = new Date(Math.floor(from.getTime() / 1000) * 1000 + 1000);
    var limit = from.getTime() + 5 * 366 * 864e5;
    function dayOk(x) {
      var a = dom.set[x.getUTCDate()], b = dow.set[x.getUTCDay()];
      if (dom.any && dow.any) return true;
      if (dom.any) return b;
      if (dow.any) return a;
      return a || b; // both restricted: either matches, as in standard cron
    }
    while (out.length < count && d.getTime() <= limit) {
      if (!mon.set[d.getUTCMonth() + 1]) { d = new Date(Date.UTC(d.getUTCFullYear(), d.getUTCMonth() + 1, 1)); continue; }
      if (!dayOk(d)) { d = new Date(Date.UTC(d.getUTCFullYear(), d.getUTCMonth(), d.getUTCDate() + 1)); continue; }
      if (!hr.set[d.getUTCHours()]) { d = new Date(Date.UTC(d.getUTCFullYear(), d.getUTCMonth(), d.getUTCDate(), d.getUTCHours() + 1)); continue; }
      if (!min.set[d.getUTCMinutes()]) { d = new Date(Date.UTC(d.getUTCFullYear(), d.getUTCMonth(), d.getUTCDate(), d.getUTCHours(), d.getUTCMinutes() + 1)); continue; }
      if (sec.set[d.getUTCSeconds()]) out.push(new Date(d.getTime()));
      d = new Date(d.getTime() + 1000);
    }
    return out;
  }

  g.CronlynCron = { parse: parse, next: next };
})(globalThis);

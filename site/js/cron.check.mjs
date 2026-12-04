// Runnable check for js/cron.js: node site/js/cron.check.mjs
import assert from 'node:assert/strict';
import './cron.js';
const { parse, next } = globalThis.CronlynCron;
const at = (s) => new Date(s);
const iso = (ds) => ds.map((d) => d.toISOString().replace('.000Z', 'Z'));

// docs/testing.md: */30 seconds from 10:00:00, strictly after.
assert.deepEqual(iso(next(parse('*/30 * * * * *'), at('2026-12-04T10:00:00Z'), 4)),
  ['2026-12-04T10:00:30Z', '2026-12-04T10:01:00Z', '2026-12-04T10:01:30Z', '2026-12-04T10:02:00Z']);
// Daily at 02:00 UTC.
assert.deepEqual(iso(next(parse('0 2 * * *'), at('2026-12-04T10:03:06Z'), 2)), ['2026-12-05T02:00:00Z', '2026-12-06T02:00:00Z']);
// Names and day of week: Mondays at 06:00. 2026-12-07 is a Monday.
assert.deepEqual(iso(next(parse('0 6 * * MON'), at('2026-12-04T10:00:00Z'), 2)), ['2026-12-07T06:00:00Z', '2026-12-14T06:00:00Z']);
// 7 is Sunday too; ranges and lists.
assert.deepEqual(iso(next(parse('15 9-10 * * 7'), at('2026-12-04T00:00:00Z'), 2)), ['2026-12-06T09:15:00Z', '2026-12-06T10:15:00Z']);
// Day of month and day of week both restricted: either matches.
assert.deepEqual(iso(next(parse('0 0 1 * FRI'), at('2026-12-04T12:00:00Z'), 2)), ['2026-12-11T00:00:00Z', '2026-12-18T00:00:00Z']);
// Leap day.
assert.deepEqual(iso(next(parse('0 0 29 2 *'), at('2026-12-04T00:00:00Z'), 1)), ['2028-02-29T00:00:00Z']);
// Never matches: gives up quietly.
assert.deepEqual(next(parse('0 0 31 2 *'), at('2026-12-04T00:00:00Z'), 1), []);
// Errors carry a readable message.
assert.throws(() => parse('0 24 * * *'), /hour must be 0-23/);
assert.throws(() => parse('* * *'), /expected 5 fields/);
assert.throws(() => parse('0 0 L * *'), /not supported by this page/);
assert.throws(() => parse('*/0 * * * *'), /positive number/);
console.log('cron.js: all checks pass');

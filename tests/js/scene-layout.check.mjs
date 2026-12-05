// node tests/js/scene-layout.check.mjs: checks the factory floor's pure layout (src/Cronlyn.Dashboard/wwwroot/scene/scene-layout.js).
import assert from 'node:assert/strict';
import { anchors, backlog, choose, flow, layout, rates, record, reserve, stack } from '../../src/Cronlyn.Dashboard/wwwroot/scene/scene-layout.js';

const belts = n => Array.from({ length: n }, (_, i) => ({ key: `queue:${i}`, paused: false, waiting: 0 }));
const machines = n => Array.from({ length: n }, (_, i) => ({ key: `worker:${i}`, lost: false, running: 0, belts: [] }));
const pallets = n => Array.from({ length: n }, (_, i) => ({ key: `pallet:${i}`, count: 1 }));
const near = (actual, expected) => assert.ok(Math.abs(actual - expected) < 1e-9, `${actual} is not ${expected}`);

// Three belts stand 1.6 apart around z 0; seven, 1.25 apart.
layout({ belts: belts(3) }).L.map(l => l.z).forEach((z, i) => near(z, [-1.6, 0, 1.6][i]));
const seven = layout({ belts: belts(7) }).L;
for (let i = 1; i < seven.length; i++) near(seven[i].z - seven[i - 1].z, 1.25);

// Nine machines fill three columns, and the dock moves to x 9.8.
const nine = layout({ belts: belts(1), machines: machines(9), pallets: pallets(2) });
assert.deepEqual([...new Set(nine.N.map(n => n.x))], [2.4, 4.4, 6.4]);
near(nine.tray.x, 9.8);
nine.T.forEach(t => near(t.x, 9.8));

// Pallets stand 1.9 apart; the shipping belt runs behind everything.
const dock = layout({ belts: belts(2), machines: machines(2), pallets: pallets(3) });
near(dock.T[1].z - dock.T[0].z, 1.9);
assert.ok(dock.ship.z < Math.min(...dock.L.map(l => l.z), ...dock.N.map(n => n.z), ...dock.T.map(t => t.z)));

// A pallet holds 50; full ones are wrapped, three high at most.
assert.deepEqual(stack(137), { wrapped: 2, open: 37 });
assert.deepEqual(stack(200), { wrapped: 3, open: 0 });
assert.deepEqual(stack(0), { wrapped: 0, open: 0 });

// A belt draws at most 24 waiting crates, two rows past 12.
assert.deepEqual(backlog(30), { cubes: 24, rows: 2 });
assert.deepEqual(backlog(12), { cubes: 12, rows: 1 });
assert.deepEqual(backlog(null), { cubes: 0, rows: 0 });

// Every label has an anchor: four machines fold into one label, an empty dock moves the tray label beside it.
const folded = anchors(layout({ belts: belts(2), machines: machines(4), pallets: [] }));
assert.ok(folded.has('workers:0') && folded.has('queue:1') && folded.has('tray:0') && folded.has('ship:0') && folded.has('more:queues'));
assert.ok(!anchors(layout({ belts: belts(1), machines: machines(3) })).has('workers:0'));

// A frame's crates bound for a pallet are on their way before it draws: the pallet at 49 whose count reads 50 draws 49, then its crate
// lands as the 50th. Crates to the shipping belt are not counted.
const inflight = reserve(new Map([['pallet:1', 2]]), [{ belt: 'queue:0', to: 'pallet:0' }, { belt: 'queue:1', to: 'pallet:1' }, { belt: 'queue:0', to: 'ship' }]);
assert.deepEqual([...inflight].sort(), [['pallet:0', 1], ['pallet:1', 3]]);
assert.deepEqual(stack(50 - inflight.get('pallet:0')), { wrapped: 0, open: 49 });

// The shipping flow remembers a minute of crates bound for the shipping belt, by belt; crates to a pallet move on their own.
const history = record([], [{ belt: 'queue:0', to: 'ship' }, { belt: 'queue:0', to: 'ship' }, { belt: 'queue:1', to: 'pallet:0' }], 1_000);
record(history, [{ belt: 'queue:1', to: 'ship' }], 30_000);
assert.deepEqual([...rates(history, 30_000)], [['queue:0', 2], ['queue:1', 1]]);
assert.deepEqual([...rates(history, 30_000, belt => belt === 'queue:1')], [['queue:0', 2]]);
// A minute later the first two are forgotten, and recording drops them for good.
assert.deepEqual([...rates(history, 61_000)], [['queue:1', 1]]);
assert.equal(record(history, [], 61_000).length, 1);
assert.equal(rates(record([], [], 0), 0).size, 0);

// Nothing shipped: no flow. A calm floor still shows 0.4 crates a second, a busy one at most 3; in between, the minute's share.
assert.equal(flow(0), 0);
near(flow(6), 0.4);
near(flow(90), 1.5);
assert.equal(flow(9000), 3);

// The next crate leaves a belt in proportion to what it shipped: queue:0 shipped 3 of 4.
const perBelt = new Map([['queue:0', 3], ['queue:1', 1]]);
assert.equal(choose(perBelt, 0), 'queue:0');
assert.equal(choose(perBelt, 0.74), 'queue:0');
assert.equal(choose(perBelt, 0.75), 'queue:1');
assert.equal(choose(perBelt, 0.999), 'queue:1');
assert.equal(choose(new Map(), 0.5), null);

console.log('scene-layout: ok');

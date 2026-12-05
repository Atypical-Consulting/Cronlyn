// Cronlyn dashboard: where the factory floor's objects stand, in world units on the x/z plane (y is up). Pure: no DOM, no three.js,
// so scene.js draws it in 3D or as an SVG plan and tests/js/scene-layout.check.mjs checks it with Node. The constants are the approved
// mock's (.impeccable/mocks/hifi/home.html, sceneLayout).

/** A pallet holds this many dead letters, one Retry page; then it is wrapped and a new one goes on top. */
export const PER_PALLET = 50;

/** Wrapped pallets stack at most this high. */
export const MAX_WRAPPED = 3;

/** A belt draws at most this many waiting crates, packed against its gate in rows of 12. */
export const MAX_BACKLOG = 24;

/** The wrapped pallets and the dead letters on the open one: 137 is 2 wrapped and 37 open. */
export function stack(count) {
  return { wrapped: Math.min(Math.floor(count / PER_PALLET), MAX_WRAPPED), open: count % PER_PALLET };
}

/**
 * Counts a frame's crates bound for a pallet as on their way, by pallet key, before the frame draws: its counts already include them, and
 * each is drawn when it lands. Crates to the shipping belt are not counted.
 */
export function reserve(inflight, arrivals) {
  for (const a of arrivals) if (a.to !== 'ship') inflight.set(a.to, (inflight.get(a.to) ?? 0) + 1);
  return inflight;
}

/** The shipping flow's memory: a minute of crates bound for the shipping belt. */
export const WINDOW = 60_000;

/**
 * Records a frame's crates bound for the shipping belt as [time, belt key] and forgets those older than a minute; crates to a
 * pallet are not recorded (each still moves on its own, to the pallet whose count it raised).
 */
export function record(history, arrivals, now) {
  for (const a of arrivals) if (a.to === 'ship') history.push([now, a.belt]);
  while (history.length && history[0][0] <= now - WINDOW) history.shift();
  return history;
}

/** What each belt shipped in the last minute, by belt key, left out the belts <paramref name="skip"> refuses (a paused one). */
export function rates(history, now, skip = () => false) {
  const r = new Map();
  for (const [t, belt] of history) if (t > now - WINDOW && !skip(belt)) r.set(belt, (r.get(belt) ?? 0) + 1);
  return r;
}

/**
 * Crates a second on the floor for what shipped in the last minute: none when nothing did, else that minute's share of a second, at
 * least 0.4 so a calm floor still shows its flow, at most 3 so a busy one stays readable (the mock's bounds). The counts stay exact.
 */
export function flow(perMinute) {
  return perMinute > 0 ? Math.min(Math.max(perMinute / 60, 0.4), 3) : 0;
}

/** The belt the next crate leaves from, drawn in proportion to what each shipped: <paramref name="r"> is a number in [0, 1). */
export function choose(perBelt, r) {
  let left = r * [...perBelt.values()].reduce((a, n) => a + n, 0), last = null;
  for (const [belt, n] of perBelt) {
    last = belt;
    if ((left -= n) < 0) return belt;
  }
  return last;
}

/** The waiting crates a belt draws: at most 24, two rows past 12. */
export function backlog(waiting) {
  const cubes = Math.min(Math.max(waiting ?? 0, 0), MAX_BACKLOG);
  return { cubes, rows: cubes > 12 ? 2 : cubes > 0 ? 1 : 0 };
}

/**
 * Lays out a frame: belts on the left (highest priority at the back), machines in up to three columns, the dock of pallets on the right,
 * the shipping belt behind everything. Every object keeps the frame's key.
 */
export function layout(frame) {
  const belts = frame.belts ?? [], machines = frame.machines ?? [], pallets = frame.pallets ?? [];
  const gap = belts.length > 6 ? 1.25 : belts.length > 3 ? 1.45 : 1.6;
  const L = belts.map((b, i) => ({ ...b, i, z: (i - (belts.length - 1) / 2) * gap, x0: -5.2, x1: 0 }));
  const cols = machines.length > 8 ? 3 : machines.length > 4 ? 2 : 1, rows = Math.ceil(machines.length / cols);
  const N = machines.map((m, i) => ({ ...m, i, x: 2.4 + (i % cols) * 2, z: (Math.floor(i / cols) - (rows - 1) / 2) * 1.6 }));
  const dx = 2.4 + (cols - 1) * 2 + 3.4;
  const T = pallets.map((p, i) => ({ ...p, i, x: dx, z: (i - (pallets.length - 1) / 2) * 1.9 }));
  const zs = [0, ...N.map(n => n.z), ...T.map(t => t.z)];
  const tray = { x: dx, z: T.length ? T[T.length - 1].z : 0 };
  const ship = { x0: 1.7, x1: dx + 1, z: Math.min(...zs, L.length ? L[0].z : 0) - 1.5 };
  const all = [...L.map(l => l.z), ...N.map(n => n.z), ...T.map(t => t.z), 0];
  const bounds = { x0: (L.length ? L[0].x0 : -5.2) - 2.6, x1: tray.x + 1.4, z0: Math.min(ship.z - 0.8, (L.length ? L[0].z : 0) - 0.8), z1: Math.max(...all) + 1.6 };
  return { L, N, T, tray, ship, bounds };
}

/**
 * Where each DOM label points, as [x, z, y], by its data-scene-label key: a belt's at its start, a machine's in front of it, a pallet's at
 * its corner, the tray's below the dock, the shipping label above the belt's end.
 */
export function anchors(lay) {
  const { L, N, T, tray, ship } = lay, at = new Map();
  for (const l of L) at.set(`queue:${l.i}`, [l.x0, l.z, 0]);
  if (N.length > 3) at.set('workers:0', [N.reduce((a, n) => a + n.x, 0) / N.length, Math.max(...N.map(n => n.z)) + 0.95, 0]);
  for (const n of N) at.set(`worker:${n.i}`, [n.x, n.z + 0.65, 0]);
  for (const t of T) at.set(`pallet:${t.i}`, [t.x + 0.6, t.z - 0.6, 0]);
  at.set('tray:0', T.length ? [tray.x, tray.z + 0.8, 0] : [tray.x + 0.6, tray.z - 0.6, 0]);
  at.set('ship:0', [ship.x1 - 0.4, ship.z - 0.5, 0]);
  if (L.length) at.set('more:queues', [L[0].x0, L[L.length - 1].z + 1.5, 0]);
  return at;
}

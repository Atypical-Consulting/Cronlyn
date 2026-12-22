// Cronlyn dashboard: the factory floor (QueuesScene.razor). The server sends one frame a second; this module draws it behind the labels
// Blazor renders: in 3D with the vendored three.js 0.160.0 (loaded on the first frame, only with WebGL), else as a 2D SVG plan. It only
// places the labels (by data-scene-label) and reports a click on an object, which opens the same sheet as its label. Colours come from
// the brand tokens. Crates flow onto the shipping belt at the rate the belts shipped in the last minute; each dead letter moves on its own
// to its pallet. Under reduced motion, while the tab is hidden or the live connection is down, the floor is a still frame and no crate
// moves. Ported from the approved mock (.impeccable/mocks/hifi/home.html).
import { anchors, backlog, choose, flow, layout, rates, record, reserve, stack, MAX_WRAPPED, PER_PALLET } from './scene-layout.js';

const scenes = new WeakMap();
const NARROW = 520; // below this width labels keep their pixel size, so refitting never converges: colliding labels hide until a zoom
let three; // the module promise, shared by every scene on the page

/**
 * Starts a scene on <paramref name="host">: reports whether the browser has WebGL, asks for reduced motion, and the scene is hidden (the
 * overview hides it on phones); then reports when it hides or shows, so a hidden scene neither reads the storage nor receives frames.
 */
export function mount(host, dotnet) {
  const motion = matchMedia('(prefers-reduced-motion: reduce)');
  const s = { history: [], host, dotnet, draw: host.querySelector('.draw'), ov: host.querySelector('.ov'), frame: null, gl: null, webgl: hasWebgl(), reduced: motion.matches, motion, hidden: !host.clientWidth };
  s.onMotion = () => {
    s.reduced = motion.matches;
    dotnet.invokeMethodAsync('MotionChangedAsync', s.reduced).catch(() => {});
    s.gl?.animate();
  };
  motion.addEventListener('change', s.onMotion);
  s.resize = new ResizeObserver(() => {
    if (s.hidden !== !host.clientWidth) {
      s.hidden = !host.clientWidth;
      dotnet.invokeMethodAsync('HiddenChangedAsync', s.hidden).catch(() => {});
    }
    draw(s);
  });
  s.resize.observe(host);
  // A theme switch, the toggle's or the system's, recolours the floor; a dropped connection stills it (CSS dims it).
  s.recolour = () => { s.signature = null; draw(s); };
  s.watch = new MutationObserver(s.recolour);
  s.watch.observe(document.documentElement, { attributes: true, attributeFilter: ['data-theme', 'data-cronlyn-connection'] });
  s.scheme = matchMedia('(prefers-color-scheme: dark)');
  s.scheme.addEventListener('change', s.recolour);
  // The labels' widths change once the web fonts load: refit then.
  document.fonts?.ready.then(() => { s.size = null; draw(s); });
  scenes.set(host, s);
  return { webgl: s.webgl, reducedMotion: s.reduced, hidden: s.hidden };
}

/**
 * Draws a frame. Its arrivals are the executions that finished since the previous poll: those to the shipping belt set the flow's rate,
 * those to a pallet move one by one; they are dropped when nobody can see them move.
 */
export async function update(host, frame) {
  const s = scenes.get(host);
  if (!s) return;
  s.frame = frame;
  record(s.history, frame.arrivals ?? [], performance.now());
  await draw(s, frame.arrivals ?? []);
}

/** Moves the floor page's camera: left, right, in, out or reset. */
export function view(host, move) {
  scenes.get(host)?.gl?.view(move);
}

/** Stops the scene and frees the GPU. */
export function dispose(host) {
  const s = scenes.get(host);
  if (!s) return;
  s.disposed = true; // a draw still waiting for three.js frees its renderer instead of starting it
  s.motion.removeEventListener('change', s.onMotion);
  s.resize.disconnect();
  s.watch.disconnect();
  s.scheme.removeEventListener('change', s.recolour);
  s.gl?.dispose();
  scenes.delete(host);
}

/** Whether the browser has WebGL; the probe's context is released at once, so it does not count against the browser's limit. */
function hasWebgl() {
  try {
    const c = document.createElement('canvas'), gl = c.getContext('webgl2') || c.getContext('webgl');
    gl?.getExtension('WEBGL_lose_context')?.loseContext();
    return !!gl;
  } catch {
    return false;
  }
}

const offline = () => (document.documentElement.dataset.cronlynConnection ?? 'live') !== 'live';
const still = s => s.reduced || s.frame?.still || offline();

// A colour token as three.js reads it. A host's stylesheet may write one in a notation three.js does not know, such as oklch() (daisyUI's) or
// a hex colour with an alpha:
// the browser paints a pixel with it, and the pixel is read back.
const pixel = document.createElement('canvas').getContext('2d', { willReadFrequently: true });
const css = (host, name) => {
  const value = getComputedStyle(host).getPropertyValue(name).trim() || '#888';
  if (/^#([\da-f]{3}|[\da-f]{6})$/i.test(value)) return value;
  pixel.clearRect(0, 0, 1, 1); // or a translucent colour would mix with the one read before
  pixel.fillStyle = '#888';
  pixel.fillStyle = value;
  pixel.fillRect(0, 0, 1, 1);
  return `rgb(${pixel.getImageData(0, 0, 1, 1).data.slice(0, 3).join(', ')})`;
};

/**
 * Draws the last frame and sends its crates, when someone can see them move; three.js loads on the first draw of a visible host (the
 * overview hides its scene on phones).
 */
async function draw(s, arrivals = []) {
  if (s.disposed || !s.frame || !s.host.clientWidth) return; // a hidden host: the resize observer draws it once it shows
  if (s.webgl && !s.gl) {
    try {
      const gl = await (s.loading ??= floor3d(s)); // draws that come while three.js loads wait for the same renderer
      if (s.disposed) return gl.dispose(); // disposed while three.js loaded: free the renderer, never start its loop
      s.gl = gl;
    } catch {
      if (s.disposed) return;
      s.webgl = false; // the renderer could not start (a lost context, a blocked GPU): the plan works everywhere
      s.host.dataset.renderer = 'svg';
      s.dotnet.invokeMethodAsync('PlanAsync').catch(() => {}); // Blazor drops the camera toolbar and keeps the 2D marker
    }
  }
  if (s.gl) s.gl.show(s.frame, still(s) || document.hidden ? [] : arrivals.filter(a => a.to !== 'ship'));
  else plan(s);
}

// ---------------------------------------------------------------- labels

/**
 * Places every label at its anchor through P (world x, z, y to host pixels). Belt and pallet labels stay where they point; the others
 * step down below a label they would cover.
 */
function place(s, P, lay) {
  const at = anchors(lay);
  for (const e of s.ov.querySelectorAll('[data-scene-label]')) {
    const w = at.get(e.dataset.sceneLabel);
    e.hidden = !w;
    if (!w) continue;
    const [x, y] = P(...w);
    e.dataset.w = w.join(',');
    e.style.left = `${x}px`;
    e.style.top = `${y}px`;
    e.style.display = '';
  }
  const all = [...s.ov.children];
  for (const e of s.ov.querySelectorAll('.node-l,.tray-l,.ship-l,.more-l')) {
    for (let n = 0; n < 6; n++) {
      const r = e.getBoundingClientRect(), hit = all.find(q => q !== e && overlap(r, q.getBoundingClientRect()));
      if (!hit) break;
      e.style.top = `${parseFloat(e.style.top) + hit.getBoundingClientRect().bottom - r.top + 4}px`;
    }
  }
}

/** After a camera move: a label that would leave the floor or cover one already placed waits hidden until the view clears. */
function relabel(s, P) {
  const placed = [], hr = s.host.getBoundingClientRect();
  for (const e of s.ov.querySelectorAll('[data-w]')) {
    const [x, y] = P(...e.dataset.w.split(',').map(Number));
    e.style.left = `${x}px`;
    e.style.top = `${y}px`;
    e.style.display = '';
    const r = e.getBoundingClientRect();
    if (r.left < hr.left || r.right > hr.right || r.top < hr.top || r.bottom > hr.bottom || placed.some(q => overlap(r, q))) e.style.display = 'none'; // out of layout: a label waiting off the scene never widens the page
    else placed.push(r);
  }
}

const overlap = (r, q) => r.left + 3 < q.right && q.left + 3 < r.right && r.top + 3 < q.bottom && q.top + 3 < r.bottom;

/** How far, in pixels, the labels spill out of the host (with a 12 px margin), or null when they all fit. */
function spill(s) {
  const hr = s.host.getBoundingClientRect(), ls = [...s.ov.querySelectorAll('[data-w]')].filter(e => !e.hidden).map(e => e.getBoundingClientRect());
  if (!ls.length) return null;
  const o = {
    l: Math.max(0, 12 - Math.min(...ls.map(r => r.left - hr.left))),
    r: Math.max(0, Math.max(...ls.map(r => r.right - hr.left)) - hr.width + 12),
    t: Math.max(0, 12 - Math.min(...ls.map(r => r.top - hr.top))),
    b: Math.max(0, Math.max(...ls.map(r => r.bottom - hr.top)) - hr.height + 12),
  };
  return o.l || o.r || o.t || o.b ? o : null;
}

const grow = (ex, o, k) => ({ l: (ex?.l ?? 0) + o.l * k, r: (ex?.r ?? 0) + o.r * k, t: (ex?.t ?? 0) + o.t * k, b: (ex?.b ?? 0) + o.b * k });

// ---------------------------------------------------------------- the 2D plan

const NS = 'http://www.w3.org/2000/svg';

/** The plan seen from above, without WebGL: the same objects and labels; a click on an object opens its sheet. */
function plan(s, ex = null, pass = 0) {
  const lay = layout(s.frame), { L, N, T, tray, ship, bounds } = lay, W = s.host.clientWidth, H = s.host.clientHeight;
  const x0 = bounds.x0 - (ex?.l ?? 0), x1 = bounds.x1 + (ex?.r ?? 0), z0 = bounds.z0 - (ex?.t ?? 0), z1 = bounds.z1 + (ex?.b ?? 0);
  const k = Math.min(W / (x1 - x0), H / (z1 - z0)), X = x => (x - x0) * k + (W - (x1 - x0) * k) / 2, Y = z => (z - z0) * k + (H - (z1 - z0) * k) / 2;
  const rect = (x, y, w, h, attrs = {}) => `<rect x="${x}" y="${y}" width="${w}" height="${h}" ${Object.entries(attrs).map(([a, v]) => `${a}="${v}"`).join(' ')}/>`;
  let svg = '';
  const hub = N.length ? N.reduce((a, n) => a + n.x, 0) / N.length - 0.6 : 1.8;
  for (const l of L) svg += `<path d="M${X(l.x1)} ${Y(l.z)} C${X(l.x1 + 1)} ${Y(l.z)} ${X(hub - 1)} ${Y(0)} ${X(hub)} ${Y(0)}" class="flow"/>`;
  for (const l of L) {
    svg += rect(X(l.x0), Y(l.z) - 0.3 * k, (l.x1 - l.x0) * k, 0.6 * k, { rx: 4, class: `belt${l.paused ? ' paused' : ''}`, 'data-scene': l.key });
    for (let i = 0; i < Math.min(backlog(l.waiting).cubes, 12); i++) svg += rect(X(l.x1 - 0.7 - i * 0.4), Y(l.z) - 0.14 * k, 0.28 * k, 0.28 * k, { rx: 2, class: 'wait' });
  }
  for (const n of N) {
    svg += rect(X(n.x - 0.7), Y(n.z - 0.6), 1.4 * k, 1.2 * k, { rx: 6, class: `machine${n.lost ? ' lost' : ''}`, 'data-scene': n.key });
    for (let i = 0; i < Math.min(n.running ?? 0, 6); i++) svg += rect(X(n.x - 0.54 + (i % 3) * 0.4), Y(n.z - 0.36 + Math.floor(i / 3) * 0.44), 0.28 * k, 0.28 * k, { rx: 2, class: 'run' });
  }
  svg += rect(X(ship.x0), Y(ship.z) - 0.3 * k, (ship.x1 - ship.x0) * k, 0.6 * k, { rx: 4, class: 'belt', 'data-scene': 'ship:0' });
  for (const t of T) {
    const { wrapped, open } = stack(t.count);
    svg += `<g data-scene="${t.key}">${rect(X(t.x - 0.55), Y(t.z - 0.55), 1.1 * k, 1.1 * k, { rx: 4, class: 'pallet' })}`;
    if (wrapped) svg += `${rect(X(t.x - 0.55), Y(t.z - 0.55), 1.1 * k, 0.3 * k, { rx: 4, class: 'wrap' })}<text x="${X(t.x)}" y="${Y(t.z - 0.4) + 4}" text-anchor="middle">${wrapped} wrapped</text>`;
    for (let i = 0; i < Math.min(open, 25); i++) svg += rect(X(t.x - 0.45 + (i % 5) * 0.19), Y(t.z - 0.2 + Math.floor(i / 5) * 0.15), 0.13 * k, 0.11 * k, { rx: 1, class: 'dead' });
    svg += '</g>';
  }
  if (!T.length) svg += rect(X(tray.x - 0.55), Y(tray.z - 0.55), 1.1 * k, 1.1 * k, { rx: 4, class: 'tray', 'data-scene': 'tray:0' });

  let root = s.draw.querySelector('svg');
  if (!root) {
    root = document.createElementNS(NS, 'svg');
    root.classList.add('plan');
    root.addEventListener('click', ev => {
      const key = ev.target.closest('[data-scene]')?.dataset.scene;
      if (key) s.dotnet.invokeMethodAsync('OpenAsync', key).catch(() => {});
    });
    s.draw.replaceChildren(root);
  }
  root.setAttribute('viewBox', `0 0 ${W} ${H}`);
  root.innerHTML = svg;
  place(s, (x, z) => [X(x), Y(z)], lay);
  if (W < NARROW) return relabel(s, (x, z) => [X(x), Y(z)]);
  const o = pass < 3 && spill(s);
  if (o) plan(s, grow(ex, o, 1 / k), pass + 1);
}

// ---------------------------------------------------------------- the 3D floor

async function floor3d(s) {
  three ??= Promise.all([import('../vendor/three/three.module.min.js'), import('../vendor/three/OrbitControls.js')]);
  const [THREE, { OrbitControls }] = await three;
  const renderer = new THREE.WebGLRenderer({ antialias: true, alpha: true });
  renderer.setPixelRatio(Math.min(devicePixelRatio, 2));
  renderer.shadowMap.enabled = true;
  renderer.shadowMap.type = THREE.PCFSoftShadowMap;
  s.draw.replaceChildren(renderer.domElement);

  const scene = new THREE.Scene(), world = new THREE.Group(), moving = new THREE.Group();
  scene.add(world, moving);
  const cam = new THREE.OrthographicCamera(-1, 1, 1, -1, 0.1, 200);
  scene.add(new THREE.HemisphereLight(0xffffff, 0x333344, 1.1));
  const sun = new THREE.DirectionalLight(0xffffff, 1.6);
  sun.position.set(-6, 14, 8);
  sun.castShadow = true;
  sun.shadow.mapSize.set(2048, 2048);
  Object.assign(sun.shadow.camera, { left: -20, right: 20, top: 16, bottom: -16 });
  sun.shadow.radius = 6;
  scene.add(sun);
  const controls = new OrbitControls(cam, renderer.domElement);
  Object.assign(controls, { enabled: false, minZoom: 0.6, maxZoom: 5, minPolarAngle: 0.25, maxPolarAngle: 1.3 });

  const V = (x, y, z) => new THREE.Vector3(x, y, z), color = n => new THREE.Color(css(s.host, n));
  const mat = (c, o = {}) => new THREE.MeshStandardMaterial({ color: c, roughness: 0.85, metalness: 0, ...o });
  let lay, mats = {}, picks = [], heads = new Map(), towers = new Map(), belts = [], running = [], flows = [], pops = [], corners = [], hover = null, lastP = null, raf = 0, last = 0, spawnAcc = 0;
  const inflight = new Map(); // crates on their way to each pallet: drawn when they land, so a rebuild meanwhile does not draw them twice
  const laneT = new Map();

  const box = (w, h, d, m, x, y, z, key, group = world) => {
    const b = new THREE.Mesh(new THREE.BoxGeometry(w, h, d), m);
    b.position.set(x, y, z);
    b.castShadow = b.receiveShadow = true;
    group.add(b);
    if (key) { b.userData.key = key; picks.push(b); }
    return b;
  };
  const free = o => o.traverse(c => { c.geometry?.dispose(); c.material?.map?.dispose(); c.material?.dispose(); });

  /** A belt's surface: token-coloured slats on a canvas texture, whose offset moves while the floor is live. */
  function surface(len, base, slat, run) {
    const c = document.createElement('canvas');
    c.width = 64; c.height = 4;
    const g = c.getContext('2d');
    g.fillStyle = base; g.fillRect(0, 0, 64, 4);
    g.fillStyle = slat; g.globalAlpha = 0.55; g.fillRect(0, 0, 10, 4);
    const t = new THREE.CanvasTexture(c);
    t.wrapS = THREE.RepeatWrapping;
    t.repeat.set(len * 3, 1);
    t.colorSpace = THREE.SRGBColorSpace;
    t.userData.moving = run;
    belts.push(t);
    return t;
  }
  const wrapAt = (t, h, key) => {
    const y = 0.04 + h * 0.5;
    return [box(1.1, 0.1, 1.1, mats.pallet, t.x, y + 0.05, t.z, key), box(1, 0.38, 1, mats.dead, t.x, y + 0.29, t.z, key), box(1.04, 0.4, 1.04, mats.film, t.x, y + 0.3, t.z, key)];
  };
  const cell = (t, level, i) => { const j = i % 25; return V(t.x - 0.4 + (j % 5) * 0.2, 0.04 + level * 0.5 + 0.185 + Math.floor(i / 25) * 0.19, t.z - 0.4 + Math.floor(j / 5) * 0.2); };
  const addCube = (T, i) => { const c = cell(T.t, T.level, i); T.cubes.push(box(0.17, 0.17, 0.17, mats.dead, c.x, c.y, c.z, T.key)); };

  function build(frame) {
    free(world);
    world.clear();
    picks = []; heads = new Map(); towers = new Map(); belts = []; running = []; hover = null;
    lay = layout(frame);
    const dark = getComputedStyle(s.host).colorScheme === 'dark' || document.documentElement.dataset.theme === 'dark';
    const sunken = css(s.host, '--cr-color-surface-sunken'), edge = css(s.host, '--cr-color-border-strong'), slab = color(dark ? '--cr-color-border' : '--cr-color-border-strong');
    const ground = new THREE.Mesh(new THREE.PlaneGeometry(80, 60), new THREE.ShadowMaterial({ opacity: dark ? 0.45 : 0.12 }));
    ground.rotation.x = -Math.PI / 2;
    ground.receiveShadow = true;
    world.add(ground);
    mats = {
      wait: mat(color('--cr-state-enqueued')),
      run: mat(color('--cr-state-running'), { emissive: color('--cr-state-running'), emissiveIntensity: 0.15 }),
      dead: mat(color('--cr-state-dead-lettered')),
      pallet: mat(color('--cr-state-dead-lettered-bg')),
      film: mat(color(dark ? '--cr-color-text' : '--cr-color-border-strong'), { transparent: true, opacity: dark ? 0.2 : 0.35, roughness: 0.3 }),
      edge: mat(new THREE.Color(edge)),
      idle: mat(color('--cr-color-text-subtle')),
      lost: mat(color('--cr-state-expired')),
      floor: mat(color('--cr-color-surface-raised')),
      dock: mat(new THREE.Color(sunken)),
    };
    const beltAt = (x0, x1, z, key, run, ghost) => {
      const len = x1 - x0, cx = (x0 + x1) / 2;
      const b = box(len, 0.2, 0.72, mat(slab, ghost ? { transparent: true, opacity: ghost } : {}), cx, 0.1, z, key);
      box(len - 0.2, 0.04, 0.4, new THREE.MeshStandardMaterial({ map: surface(len - 0.2, sunken, edge, run), roughness: 0.9 }), cx, 0.21, z, key);
      return b;
    };
    // Belts: the backlog packs against the gate at the machine end, 24 crates at most.
    for (const l of lay.L) {
      heads.set(l.key, beltAt(l.x0, l.x1, l.z, l.key, !l.paused, l.paused ? 0.45 : 0));
      box(0.08, 0.26, 0.72, mats.edge, l.x1 - 0.04, 0.33, l.z, l.key);
      for (let i = 0; i < backlog(l.waiting).cubes; i++) box(0.3, 0.3, 0.3, mats.wait, l.x1 - 0.3 - (i % 12) * 0.4, 0.38 + Math.floor(i / 12) * 0.31, l.z, l.key);
    }
    // Machines: an intake port facing the belts, an output port facing the dock, a status lamp at the back.
    for (const n of lay.N) {
      const p = box(1.4, 0.7, 1.2, mat(slab, n.lost ? { transparent: true, opacity: 0.3 } : {}), n.x, 0.35, n.z, n.key);
      heads.set(n.key, p);
      const e = new THREE.LineSegments(new THREE.EdgesGeometry(p.geometry), new THREE.LineBasicMaterial({ color: new THREE.Color(edge), transparent: true, opacity: n.lost ? 0.25 : 0.6 }));
      e.position.copy(p.position);
      world.add(e);
      if (!n.lost) for (const sx of [-0.72, 0.72]) box(0.06, 0.34, 0.5, mats.edge, n.x + sx, 0.3, n.z, n.key);
      const lamp = new THREE.Mesh(new THREE.CylinderGeometry(0.07, 0.07, 0.22, 16), n.lost ? mats.lost : n.running ? mats.run : mats.idle);
      lamp.position.set(n.x - 0.58, 0.81, n.z - 0.48);
      world.add(lamp);
      if (!n.lost) for (let i = 0; i < Math.min(n.running ?? 0, 6); i++) running.push(box(0.28, 0.28, 0.28, mats.run, n.x - 0.4 + (i % 3) * 0.4, 0.84, n.z - 0.22 + Math.floor(i / 3) * 0.44, n.key));
    }
    // The shipping belt at the back: succeeded crates leave the floor on it.
    heads.set('ship:0', beltAt(lay.ship.x0, lay.ship.x1, lay.ship.z, 'ship:0', true, 0));
    // The dock: one pallet per error code; a full pallet is wrapped and the open one sits on top, three wrapped high at most.
    for (const t of lay.T) {
      const shown = Math.max(0, t.count - (inflight.get(t.key) ?? 0)), { wrapped, open } = stack(shown);
      box(1.25, 0.03, 1.25, mats.dock, t.x, 0.015, t.z, t.key);
      for (let h = 0; h < wrapped; h++) wrapAt(t, h, t.key);
      // Its own material: a hover lights this pallet only.
      const T = { t, key: t.key, level: wrapped, shown, cubes: [], base: box(1.1, 0.1, 1.1, mats.pallet.clone(), t.x, 0.04 + wrapped * 0.5 + 0.05, t.z, t.key) };
      heads.set(t.key, T.base);
      for (let i = 0; i < open; i++) addCube(T, i);
      towers.set(t.key, T);
    }
    if (!lay.T.length) heads.set('tray:0', box(1.1, 0.1, 1.1, mats.pallet, lay.tray.x, 0.09, lay.tray.z, 'tray:0'));
    const { x0, x1, z0, z1 } = lay.bounds;
    box(x1 - x0 - 1.4, 0.08, z1 - z0 - 0.4, mats.floor, (x0 + x1) / 2 + 0.7, -0.05, (z0 + z1) / 2);
    corners = [V(x0, 0, z0), V(x0, 0, z1), V(x1, 0, z0), V(x1, 0, z1), V(x1, 2.1, z0), V(x0 + 2.6, 0.6, z0)];
  }

  /** Frames the floor; the camera looks at its middle so the floor page turns around it. Up to three refits keep every label inside. */
  function fit(ex = null, pass = 0) {
    const W = s.host.clientWidth, H = s.host.clientHeight;
    renderer.setSize(W, H, false);
    cam.position.set(12, 14, 15); cam.up.set(0, 1, 0); cam.lookAt(0, 0, 0); cam.zoom = 1;
    Object.assign(cam, { left: -1, right: 1, top: 1, bottom: -1 });
    cam.updateProjectionMatrix(); cam.updateMatrixWorld();
    let a = 1e9, b = -1e9, c = 1e9, e = -1e9;
    for (const p of corners) { const v = p.clone().applyMatrix4(cam.matrixWorldInverse); a = Math.min(a, v.x); b = Math.max(b, v.x); c = Math.min(c, v.y); e = Math.max(e, v.y); }
    if (ex) { a -= ex.l; b += ex.r; c -= ex.b; e += ex.t; }
    let hw = (b - a) / 2 * 1.04, hh = (e - c) / 2 * 1.06;
    const cx = (a + b) / 2, cy = (c + e) / 2;
    if (hw / hh < W / H) hw = hh * W / H; else hh = hw * H / W;
    const shift = V(0, 0, 0).setFromMatrixColumn(cam.matrixWorld, 0).multiplyScalar(cx).add(V(0, 0, 0).setFromMatrixColumn(cam.matrixWorld, 1).multiplyScalar(cy));
    const dir = V(-12, -14, -15).normalize(), target = shift.addScaledVector(dir, -shift.y / dir.y);
    controls.target.copy(target);
    cam.position.copy(target).add(V(12, 14, 15));
    cam.lookAt(target);
    Object.assign(cam, { left: -hw, right: hw, top: hh, bottom: -hh });
    cam.updateProjectionMatrix(); cam.updateMatrixWorld();
    controls.update();
    controls.saveState();
    const P = (x, z, y) => { const v = V(x, y || 0, z).project(cam); return [(v.x + 1) / 2 * W, (1 - v.y) / 2 * H]; };
    lastP = P;
    place(s, P, lay);
    if (W < NARROW) return relabel(s, P);
    const o = pass < 3 && spill(s);
    if (o) fit(grow(ex, o, 2 * hw / W * 1.5), pass + 1);
  }

  const render = () => renderer.render(scene, cam);
  controls.addEventListener('change', () => { render(); if (lastP) relabel(s, lastP); });
  controls.addEventListener('start', () => { s.moved = true; });

  // Picking: a hover lights the object up; a click (not a drag of more than 5 px) opens its sheet.
  const ray = new THREE.Raycaster(), ptr = new THREE.Vector2();
  const pick = ev => {
    const r = renderer.domElement.getBoundingClientRect();
    ptr.set((ev.clientX - r.left) / r.width * 2 - 1, -((ev.clientY - r.top) / r.height) * 2 + 1);
    ray.setFromCamera(ptr, cam);
    return ray.intersectObjects(picks, false)[0]?.object.userData.key ?? null;
  };
  const setHover = key => {
    if (key === hover) return;
    if (hover) heads.get(hover)?.material.emissive.setScalar(0);
    const m = key && heads.get(key)?.material;
    if (m) { m.emissive.copy(color('--cr-color-primary')); m.emissiveIntensity = 0.35; }
    hover = key;
    renderer.domElement.style.cursor = key ? 'pointer' : '';
    if (!raf) render();
  };
  let down = [0, 0];
  renderer.domElement.addEventListener('pointermove', ev => setHover(pick(ev)));
  renderer.domElement.addEventListener('pointerleave', () => setHover(null));
  renderer.domElement.addEventListener('pointerdown', ev => { down = [ev.clientX, ev.clientY]; });
  renderer.domElement.addEventListener('click', ev => {
    if (Math.hypot(ev.clientX - down[0], ev.clientY - down[1]) > 5) return;
    const key = pick(ev);
    if (!key) return;
    setHover(null);
    s.dotnet.invokeMethodAsync('OpenAsync', key).catch(() => {});
  });

  // A crate's life is a list of legs: drop onto its belt, ride, hop into a machine, wait, emerge, ride out or land on a pallet.
  const ease = t => 1 - Math.pow(1 - t, 3), SPEED = 3.2;
  const crate = c => { const m = new THREE.Mesh(new THREE.BoxGeometry(0.24, 0.24, 0.24), new THREE.MeshStandardMaterial({ color: c, roughness: 0.6, transparent: true })); m.castShadow = true; moving.add(m); return m; };
  const drop = p => ({ d: 0.35, f: (k, m) => { m.position.set(p.x, p.y + 1.4 * (1 - k * k), p.z); m.scale.setScalar(1); m.material.opacity = Math.min(1, k * 3); } });
  const ride = (a, b) => ({ d: Math.max(a.distanceTo(b) / SPEED, 0.05), f: (k, m) => m.position.lerpVectors(a, b, k) });
  const hop = (a, b, h, s1 = 1) => ({ d: 0.6, f: (k, m) => { m.position.lerpVectors(a, b, ease(k)); m.position.y += Math.sin(k * Math.PI) * h; m.scale.setScalar(1 + (s1 - 1) * k); } });
  const into = (a, b) => ({ d: 0.3, f: (k, m) => { m.position.lerpVectors(a, b, k); m.scale.setScalar(1 - k); } });
  const hold = d => ({ d, f: (k, m) => m.scale.setScalar(0) });
  const emerge = p => ({ d: 0.25, f: (k, m) => { m.position.copy(p); m.scale.setScalar(k); } });
  const fade = () => ({ d: 0.3, f: (k, m) => { m.material.opacity = 1 - k; } });
  const act = fn => ({ d: 0.001, end: fn });

  /**
   * A crate's way from belt <paramref name="l"> into a machine serving it, after <paramref name="wait"> seconds: it drops at the head and
   * rides to the gate; with a backlog, it joins the back of the line and the crate at the front leaves the gate in its place.
   */
  function enter(l, m, wait) {
    const live = lay.N.filter(n => !n.lost), mine = live.filter(n => n.belts?.includes(l.key)), n = (mine.length ? mine : live)[Math.floor(Math.random() * (mine.length || live.length))];
    const y = 0.35, head = V(l.x0 + 0.3, y, l.z), gate = V(l.x1 - 0.3, y, l.z), back = Math.min(backlog(l.waiting).cubes, 12);
    m.scale.setScalar(0);
    const legs = [hold(wait)];
    if (back) {
      const tail = V(Math.max(l.x1 - 0.3 - back * 0.4, head.x), y, l.z), j = crate(color('--cr-state-enqueued'));
      j.scale.setScalar(0);
      flows.push({ m: j, t: 0, i: 0, legs: [hold(wait), drop(head), ride(head, tail), fade()] });
      const front = V(l.x1 + 0.25, y, l.z);
      legs.push(emerge(front));
      if (!n) return { legs, out: front };
      legs.push(hop(front, V(n.x - 0.9, y, n.z), 0.8));
    } else {
      legs.push(drop(head), ride(head, gate));
      if (!n) return { legs, out: gate };
      legs.push(hop(gate, V(n.x - 0.9, y, n.z), 0.8));
    }
    const out = V(n.x + 0.9, y, n.z);
    legs.push(into(V(n.x - 0.9, y, n.z), V(n.x - 0.3, y, n.z)), hold(0.4 + Math.random() * 0.5), emerge(out));
    return { legs, out };
  }

  /** Crates on one belt never overlap: the next leaves 650 ms after the previous one. Returns how long it waits, in seconds. */
  function slot(l) {
    const now = performance.now(), wait = Math.max(0, 650 - (now - (laneT.get(l.key) ?? -1e9))) / 1000;
    laneT.set(l.key, now + wait * 1000);
    return wait;
  }

  /** From the machine's output port onto the shipping belt, out of the floor. */
  function ship(legs, out, m) {
    const sh = lay.ship, y = 0.35, a = V(Math.min(Math.max(out.x, sh.x0 + 0.3), sh.x1 - 0.6), y, sh.z), b = V(sh.x1 - 0.25, y, sh.z);
    legs.push(act(() => m.material.color.copy(color('--cr-state-succeeded'))), hop(out, a, 1.1), ride(a, b), fade());
    flows.push({ m, t: 0, i: 0, legs });
  }

  /**
   * The flow: one crate from a belt that shipped in the last minute (paused belts left out), drawn in proportion to what each shipped,
   * unless that belt sent one in the last 650 ms.
   */
  function spawn(perBelt) {
    const key = choose(perBelt, Math.random()), l = lay.L.find(b => b.key === key);
    if (!l || performance.now() - (laneT.get(l.key) ?? -1e9) < 650) return;
    const m = crate(color('--cr-state-enqueued')), { legs, out } = enter(l, m, slot(l));
    ship(legs, out, m);
  }

  /** Sends one crate dead-lettered since the last poll from its belt, through a machine serving it, to its pallet. */
  function send(arrival) {
    const l = lay.L.find(b => b.key === arrival.belt);
    if (!l) return void (arrival.to !== 'ship' && land(arrival.to)); // no belt to start from: a crate show() reserved lands at once
    const m = crate(color('--cr-state-enqueued')), { legs, out } = enter(l, m, slot(l));
    const T = towers.get(arrival.to);
    if (T) {
      // show() counted it in inflight before drawing the frame; it aims at the cell after the crates already flying to this pallet.
      const idx = T.shown + flows.filter(f => f.to === T.key).length, c = cell(T.t, Math.min(Math.floor(idx / PER_PALLET), MAX_WRAPPED), idx % PER_PALLET);
      legs.push(act(() => m.material.color.copy(color('--cr-state-dead-lettered'))), hop(out, c, 1.4, 0.17 / 0.24));
      flows.push({ m, t: 0, i: 0, legs, to: T.key, end: () => land(arrival.to) });
    } else ship(legs, out, m);
    animate();
  }

  /** A crate lands on its pallet: the fiftieth wraps it and a new open pallet goes on top. */
  function land(key) {
    inflight.set(key, Math.max(0, (inflight.get(key) ?? 1) - 1));
    const T = towers.get(key);
    if (!T) return;
    T.shown++;
    if (T.shown % PER_PALLET !== 0) return addCube(T, (T.shown - 1) % PER_PALLET);
    for (const c of T.cubes) { world.remove(c); c.geometry.dispose(); picks.splice(picks.indexOf(c), 1); }
    T.cubes = [];
    if (T.level < MAX_WRAPPED) {
      pops.push(...wrapAt(T.t, T.level, T.key).map(w => ({ m: w, t: 0 })));
      T.level++;
      T.base.position.y = 0.04 + T.level * 0.5 + 0.05;
    }
  }

  function step(f, dt) {
    f.t += dt;
    while (f.i < f.legs.length && f.t >= f.legs[f.i].d) { const L = f.legs[f.i]; L.f?.(1, f.m); L.end?.(); f.t -= L.d; f.i++; }
    if (f.i < f.legs.length) return f.legs[f.i].f?.(f.t / f.legs[f.i].d, f.m);
    f.done = true;
    moving.remove(f.m);
    f.m.geometry.dispose();
    f.m.material.dispose();
    f.end?.();
  }

  function tick(now) {
    const dt = Math.min((now - (last || now)) / 1000, 0.1);
    last = now;
    if (!still(s)) {
      const perBelt = rates(s.history, now, key => !!lay.L.find(b => b.key === key)?.paused);
      spawnAcc = Math.min(spawnAcc + dt * flow([...perBelt.values()].reduce((a, n) => a + n, 0)), 2);
      while (spawnAcc >= 1) { spawnAcc--; spawn(perBelt); }
    } else spawnAcc = 0;
    for (const f of flows) step(f, dt);
    flows = flows.filter(f => !f.done);
    for (const p of pops) { p.t += dt; const k = Math.min(p.t / 0.35, 1); p.m.scale.setScalar(0.3 + 0.7 * ease(k)); p.done = k >= 1; }
    pops = pops.filter(p => !p.done);
    const sc = 1 + 0.06 * Math.sin(now / 420);
    for (const r of running) r.scale.setScalar(sc);
    for (const b of belts) if (b.userData.moving) b.offset.x -= dt * 0.9;
    render();
    raf = still(s) && !flows.length ? 0 : requestAnimationFrame(tick);
  }

  /** Runs the loop while the floor is live; a still floor finishes the crates already moving, then rests on one frame. */
  function animate() {
    if (still(s)) {
      for (const r of running) r.scale.setScalar(1);
      if (!flows.length) { cancelAnimationFrame(raf); raf = 0; render(); return; }
    }
    if (!raf) { last = 0; raf = requestAnimationFrame(tick); }
  }

  let gone = false;
  return {
    /** Draws a frame, then sends its crates; those bound for a pallet count as on their way first, since the frame's counts include them. */
    show(frame, arrivals = []) {
      reserve(inflight, arrivals);
      controls.enabled = !!frame.floor;
      renderer.domElement.style.touchAction = frame.floor ? 'none' : 'auto';
      const signature = JSON.stringify([frame.belts, frame.machines, frame.pallets]), changed = signature !== s.signature;
      if (changed) {
        s.signature = signature;
        build(frame);
      }
      const size = `${s.host.clientWidth}x${s.host.clientHeight}`;
      // A camera the operator turned stays; otherwise the floor refits to keep the labels Blazor re-rendered inside.
      if (size !== s.size || !lastP || (changed && !s.moved)) { s.size = size; fit(); }
      else place(s, lastP, lay); // the labels Blazor re-rendered (a new pallet, a new count) keep the camera of a turned floor
      if (controls.enabled && lastP) relabel(s, lastP);
      animate();
      render();
      for (const a of arrivals) send(a);
    },
    animate,
    view(move) {
      s.moved = move !== 'reset';
      if (move === 'reset') controls.reset();
      else if (move === 'in' || move === 'out') { cam.zoom = Math.min(5, Math.max(0.6, cam.zoom * (move === 'in' ? 1.25 : 0.8))); cam.updateProjectionMatrix(); }
      else {
        const off = cam.position.clone().sub(controls.target).applyAxisAngle(V(0, 1, 0), (move === 'left' ? 1 : -1) * Math.PI / 8);
        cam.position.copy(controls.target).add(off);
        cam.lookAt(controls.target);
      }
      controls.update();
      render();
      if (lastP) relabel(s, lastP);
    },
    dispose() {
      if (gone) return; // every draw that waited for three.js after a dispose frees it: once is enough
      gone = true;
      cancelAnimationFrame(raf);
      controls.dispose();
      free(world);
      free(moving);
      renderer.dispose();
      renderer.forceContextLoss();
      renderer.domElement.remove();
    },
  };
}

// The API reference: reads src/*/PublicAPI.Shipped.txt (signatures) and the XML documentation shipped in the
// released nupkg on nuget.org (summaries), and joins them by member. Used by build.mjs; `node api.mjs` self-checks.
import fs from 'node:fs';
import path from 'node:path';
import zlib from 'node:zlib';
import { fileURLToPath } from 'node:url';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const KEYWORDS = { int: 'Int32', string: 'String', bool: 'Boolean', long: 'Int64', object: 'Object', double: 'Double', float: 'Single', byte: 'Byte', short: 'Int16', char: 'Char', decimal: 'Decimal', void: 'Void', uint: 'UInt32', ulong: 'UInt64' };

// Splits on commas outside (), <>, {}, [] and string literals.
function splitTop(s) {
  const out = []; let depth = 0, q = false, cur = '';
  for (const c of s) {
    if (c === '"') q = !q;
    if (!q && '(<{['.includes(c)) depth++;
    if (!q && ')>}]'.includes(c)) depth--;
    if (c === ',' && !depth && !q) { out.push(cur.trim()); cur = ''; } else cur += c;
  }
  if (cur.trim()) out.push(cur.trim());
  return out;
}
const stripGenerics = (s) => { let d = 0, o = ''; for (const c of s) { if (c === '<' || c === '{') d++; else if (c === '>' || c === '}') d--; else if (!d) o += c; } return o; };
// A parameter type reduced to what both formats agree on: its last name segment, no generic arguments, no nullability.
const norm = (t) => {
  t = stripGenerics(t.replace(/[!?@]/g, '').trim());
  const arr = /\[\]$/.test(t) ? '[]' : '';
  const name = t.replace(/\[\]$/, '').split('.').pop();
  return name.startsWith('`') ? '*' : (KEYWORDS[name] ?? name) + arr;
};
const apiParamType = (p) => {
  p = p.replace(/\s=\s.*$/, '').replace(/^(this|ref|out|in|params)\s+/, '');
  const i = p.lastIndexOf(' ');
  return i < 0 ? p : p.slice(0, i);
};

// ---------------------------------------------------------------- PublicAPI.Shipped.txt
export function parseShipped(text) {
  const lines = text.split(/\r?\n/).map((l) => l.trim()).filter((l) => l && !l.startsWith('#'));
  const types = new Map();
  for (const l of lines) if (!l.includes(' -> ')) types.set(l, { name: l, key: stripGenerics(l), members: [] });
  const byLength = [...types.keys()].sort((a, b) => b.length - a.length);
  for (const t of types.values()) t.nested = byLength.find((o) => o !== t.name && t.name.startsWith(o + '.')) ?? null;
  const props = new Map();
  for (const raw of lines) {
    if (!raw.includes(' -> ')) continue;
    const line = raw.replace(/^~/, '');
    const arrow = line.lastIndexOf(' -> ');
    let head = line.slice(0, arrow);
    const ret = line.slice(arrow + 4);
    const mods = [];
    for (let m; (m = head.match(/^(const|static|override|virtual|abstract|readonly|sealed|new)\s+/));) { mods.push(m[1]); head = head.slice(m[0].length); }
    const paren = head.indexOf('(');
    const eq = head.indexOf(' = ');
    const full = paren >= 0 ? head.slice(0, paren) : eq >= 0 ? head.slice(0, eq) : head;
    const accessor = paren < 0 && eq < 0 && full.match(/\.(get|set|init)$/);
    const target = accessor ? full.slice(0, -accessor[0].length) : full;
    const owner = byLength.find((o) => target.startsWith(o + '.'));
    if (!owner) throw new Error(`PublicAPI: no type for ${raw}`);
    const name = target.slice(owner.length + 1);
    if (name.startsWith('<')) continue; // compiler-generated (<Clone>$)
    const type = types.get(owner);
    const short = stripGenerics(owner).split('.').pop();
    if (accessor) {
      const k = owner + '|' + name;
      let p = props.get(k);
      if (!p) { p = { kind: 'property', name, mods, accessors: [], type: '', owner: type }; props.set(k, p); type.members.push(p); }
      p.accessors.push(accessor[1]);
      if (accessor[1] === 'get') p.type = ret;
      continue;
    }
    const params = paren >= 0 ? splitTop(head.slice(paren + 1, head.lastIndexOf(')'))) : null;
    const kind = params ? (name === short ? 'constructor' : 'method') : mods.includes('const') ? 'constant' : eq >= 0 ? 'value' : 'field';
    type.members.push({ kind, name, mods, params, ret, value: eq >= 0 ? head.slice(eq + 3) : null, owner: type });
  }
  return [...types.values()];
}

// ---------------------------------------------------------------- the released XML documentation
function inflateEntry(buf, wanted) {
  let e = buf.length - 22;
  while (e >= 0 && buf.readUInt32LE(e) !== 0x06054b50) e--;
  let p = buf.readUInt32LE(e + 16);
  for (let n = buf.readUInt16LE(e + 10); n--;) {
    const nameLen = buf.readUInt16LE(p + 28), extra = buf.readUInt16LE(p + 30), comment = buf.readUInt16LE(p + 32);
    const name = buf.toString('utf8', p + 46, p + 46 + nameLen);
    if (wanted(name)) {
      const local = buf.readUInt32LE(p + 42);
      const data = local + 30 + buf.readUInt16LE(local + 26) + buf.readUInt16LE(local + 28);
      const raw = buf.subarray(data, data + buf.readUInt32LE(p + 20));
      return buf.readUInt16LE(p + 10) === 0 ? raw : zlib.inflateRawSync(raw);
    }
    p += 46 + nameLen + extra + comment;
  }
  return null;
}
const SHORT = (c) => c.replace(/^[A-Z]:/, '').replace(/\(.*$/, '').replace(/`\d+/g, '').split('.').filter((s) => s !== '#ctor').pop();
// An XML summary as inline HTML. The text is already XML-escaped, which HTML reads the same way.
const html = (s) => s
  .replace(/<see cref="([^"]+)"\s*\/>/g, (_, c) => `<code>${SHORT(c)}</code>`)
  .replace(/<see langword="([^"]+)"\s*\/>/g, '<code>$1</code>')
  .replace(/<(?:paramref|typeparamref) name="([^"]+)"\s*\/>/g, '<code>$1</code>')
  .replace(/<c>/g, '<code>').replace(/<\/c>/g, '</code>')
  .replace(/<(?!\/?code>)[^>]*>/g, ' ').replace(/\s+/g, ' ').trim();

// -> { types: Map(type key -> summary), members: Map('owner|name' -> [{ params, summary }]) }
export function parseXml(xml) {
  const types = new Map(), members = new Map();
  for (const m of xml.matchAll(/<member name="([A-Z]):([^"]+)">([\s\S]*?)<\/member>/g)) {
    const summary = html(m[3].match(/<summary>([\s\S]*?)<\/summary>/)?.[1] ?? '');
    if (!summary) continue;
    const id = m[2].replace(/`+\d+/g, '');
    if (m[1] === 'T') { types.set(id, summary); continue; }
    const paren = id.indexOf('(');
    const head = paren < 0 ? id : id.slice(0, paren);
    const i = head.lastIndexOf('.');
    const key = head.slice(0, i) + '|' + head.slice(i + 1);
    const params = paren < 0 ? [] : splitTop(id.slice(paren + 1, -1)).map(norm);
    members.set(key, [...(members.get(key) ?? []), { params, summary }]);
  }
  return { types, members };
}
function summaryOf(docs, member) {
  if (!docs) return '';
  const key = member.owner.key + '|' + (member.kind === 'constructor' ? '#ctor' : stripGenerics(member.name));
  let c = docs.members.get(key) ?? [];
  if (member.params) {
    c = c.filter((x) => x.params.length === member.params.length);
    if (c.length > 1) {
      const want = member.params.map((p) => norm(apiParamType(p)));
      c = c.filter((x) => x.params.every((t, i) => t === '*' || want[i] === '*' || t === want[i]));
    }
  }
  return c.length === 1 ? c[0].summary : '';
}

async function releasedXml(pkg, version) {
  const id = pkg.toLowerCase();
  const res = await fetch(`https://api.nuget.org/v3-flatcontainer/${id}/${version}/${id}.${version}.nupkg`);
  if (!res.ok) throw new Error(`HTTP ${res.status}`);
  const buf = Buffer.from(await res.arrayBuffer());
  const xml = inflateEntry(buf, (n) => n === `lib/net10.0/${pkg}.xml`) ?? inflateEntry(buf, (n) => /^lib\/[^/]+\/[^/]+\.xml$/.test(n) && n.endsWith(`/${pkg}.xml`));
  if (!xml) throw new Error('no XML documentation in the package');
  return xml.toString('utf8');
}

// loadApi(version) -> [{ package, types: [{ name, key, nested, summary, members: [{ kind, name, mods, ..., summary }] }] }]
// A package whose documentation cannot be fetched keeps its signatures and warns, as the version fetch does.
export async function loadApi(version) {
  const out = [];
  for (const dir of fs.readdirSync(path.join(ROOT, 'src')).sort()) {
    const file = path.join(ROOT, 'src', dir, 'PublicAPI.Shipped.txt');
    if (!fs.existsSync(file)) continue;
    const types = parseShipped(fs.readFileSync(file, 'utf8'));
    let docs = null;
    if (types.length) {
      try { docs = parseXml(await releasedXml(dir, version)); }
      catch (e) { console.warn(`Warning: no XML documentation for ${dir} ${version} (${e.message}); its API pages show signatures only.`); }
    }
    for (const t of types) {
      t.summary = docs?.types.get(t.key) ?? '';
      for (const m of t.members) m.summary = summaryOf(docs, m);
    }
    out.push({ package: dir, types });
  }
  return out;
}

// ---------------------------------------------------------------- self-check: node api.mjs [version]
if (process.argv[1] === fileURLToPath(import.meta.url)) {
  const assert = (await import('node:assert/strict')).default;
  const core = (await loadApi(process.argv[2] ?? '0.2.0')).find((p) => p.package === 'Cronlyn');
  const t = core.types.find((x) => x.name === 'Cronlyn.IJobScheduler');
  const shipped = fs.readFileSync(path.join(ROOT, 'src/Cronlyn/PublicAPI.Shipped.txt'), 'utf8').split('\n')
    .filter((l) => l.startsWith('Cronlyn.IJobScheduler.')).length;
  assert.equal(t.members.length, shipped, 'IJobScheduler lists every member of PublicAPI.Shipped.txt');
  assert.ok(t.summary, 'IJobScheduler has a summary');
  assert.ok(t.members.find((m) => m.name === 'CancelAsync').summary, 'CancelAsync has its XML summary');
  const all = core.types.flatMap((x) => x.members);
  console.log(`api.mjs: IJobScheduler has ${t.members.length} members; ${all.filter((m) => m.summary).length} of ${all.length} Cronlyn members have a summary.`);
}

// DashboardHostTheme.feature: runs the dashboard's cronlyn.js on a stub of the browser and prints the theme it leaves on <html>.
// argv[2]: { script, attributes, storage, dark, then: [{ store: { key: value } } | { dark: bool }] }
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const { script, attributes, storage, dark, then } = JSON.parse(process.argv[2]);
const listeners = { window: {}, system: {} };
const listen = on => (type, run) => (listeners[on][type] ??= []).push(run);
const raise = (on, type) => (listeners[on][type] ?? []).forEach(run => run({ type }));
const root = { dataset: {} };
const system = { matches: dark, addEventListener: listen('system') };

vm.runInNewContext(readFileSync(script, 'utf8'), {
  document: { documentElement: root, currentScript: { dataset: attributes }, addEventListener() {} },
  localStorage: { getItem: key => storage[key] ?? null },
  matchMedia: () => system,
  addEventListener: listen('window'),
  navigator: { platform: 'MacIntel' },
});

for (const change of then) {
  if (change.store) {
    Object.assign(storage, change.store);
    raise('window', 'storage');
  } else {
    system.matches = change.dark;
    raise('system', 'change');
  }
}
process.stdout.write(root.dataset.theme ?? 'none');

// Cronlyn dashboard: the theme toggle. The page follows the system's light or dark setting until the operator picks one with the
// toggle in the top bar; the choice is kept in localStorage. Loaded in <head>, before the first paint. The toggle's label and icon come
// from CSS (they follow data-theme), so Blazor can re-render the button without this script.
(() => {
  const root = document.documentElement;
  const key = 'cronlyn-theme';
  const read = () => { try { return localStorage.getItem(key); } catch { return null; } };
  const theme = read();
  if (theme === 'light' || theme === 'dark') root.dataset.theme = theme;

  const isDark = () => (root.dataset.theme ?? (matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light')) === 'dark';
  document.addEventListener('click', event => {
    if (!(event.target instanceof Element) || !event.target.closest('[data-theme-toggle]')) return;
    const next = isDark() ? 'light' : 'dark';
    root.dataset.theme = next;
    try { localStorage.setItem(key, next); } catch { /* private mode: the choice lasts until the page closes */ }
  });
})();

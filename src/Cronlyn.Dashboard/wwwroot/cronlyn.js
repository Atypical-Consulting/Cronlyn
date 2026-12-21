// Cronlyn dashboard: the theme toggle. The page follows the system's light or dark setting until the operator picks one with the
// toggle in the top bar; the choice is kept in localStorage. Loaded in <head>, before the first paint. The toggle's label and icon come
// from CSS (they follow data-theme), so Blazor can re-render the button without this script.
// With CronlynDashboardOptions.ThemeStorageKey, the page follows the theme the host application stored instead, and has no toggle.
(() => {
  const root = document.documentElement;
  const read = name => { try { return localStorage.getItem(name); } catch { return null; } };

  const { hostThemeKey, hostThemes } = document.currentScript.dataset;
  if (hostThemeKey) {
    const themes = new Map(Object.entries(JSON.parse(hostThemes)));
    const dark = matchMedia('(prefers-color-scheme: dark)');
    const apply = () => { root.dataset.theme = themes.get(read(hostThemeKey)) ?? (dark.matches ? 'dark' : 'light'); };
    apply();
    addEventListener('storage', apply); // the host's page, in another tab
    dark.addEventListener('change', apply);
    return;
  }

  const key = 'cronlyn-theme';
  const theme = read(key);
  if (theme === 'light' || theme === 'dark') root.dataset.theme = theme;

  const isDark = () => (root.dataset.theme ?? (matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light')) === 'dark';
  document.addEventListener('click', event => {
    if (!(event.target instanceof Element) || !event.target.closest('[data-theme-toggle]')) return;
    const next = isDark() ? 'light' : 'dark';
    root.dataset.theme = next;
    try { localStorage.setItem(key, next); } catch { /* private mode: the choice lasts until the page closes */ }
  });
})();

// Cronlyn dashboard: the keyboard. ⌘K or Ctrl+K opens the command palette (the top bar's search button), "/" focuses the page's name
// filter. Off Apple platforms the button's key cap reads "Ctrl K"; Blazor may re-create the button, so the cap is rewritten each time.
(() => {
  const apple = /Mac|iPhone|iPad/.test(navigator.platform);
  const typing = target => target instanceof Element && target.closest('input, textarea, select, [contenteditable="true"]');
  document.addEventListener('keydown', event => {
    if (event.key.toLowerCase() === 'k' && (event.metaKey || event.ctrlKey) && !event.altKey && !event.shiftKey) {
      const search = document.querySelector('[data-command-palette]');
      if (!search) return;
      event.preventDefault();
      search.focus(); // the palette's dialog gives the focus back to it when it closes
      search.click();
    } else if (event.key === '/' && !event.metaKey && !event.ctrlKey && !event.altKey && !typing(event.target)) {
      const filter = document.querySelector('input[name=name]');
      if (!filter) return;
      event.preventDefault();
      filter.focus();
    }
  });
  if (!apple) {
    new MutationObserver(() => {
      for (const cap of document.querySelectorAll('[data-shortcut]:not([data-off-apple])')) {
        cap.dataset.offApple = '';
        cap.textContent = 'Ctrl K';
      }
    }).observe(document.documentElement, { childList: true, subtree: true });
  }
})();

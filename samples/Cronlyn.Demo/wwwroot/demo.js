// The demo's home page: refetches the page every 5 seconds while the tab is visible and swaps in the parts marked data-live
// (skipping the one that has the keyboard focus), and copies the MCP commands. Without JavaScript the page is complete, only static.
(() => {
  const announcer = document.getElementById('announcer');

  async function refresh() {
    if (document.hidden) return;
    try {
      const response = await fetch(location.pathname, { headers: { Accept: 'text/html' }, cache: 'no-store' });
      if (!response.ok) return;
      const next = new DOMParser().parseFromString(await response.text(), 'text/html');
      for (const current of document.querySelectorAll('[data-live][id]')) {
        if (current.contains(document.activeElement)) continue;
        const replacement = next.getElementById(current.id);
        if (replacement && replacement.innerHTML !== current.innerHTML) current.replaceWith(replacement);
      }
    } catch {
      // The demo stopped or restarted: keep the last page and try again on the next tick.
    }
  }

  setInterval(refresh, 5000);
  document.addEventListener('visibilitychange', () => { if (!document.hidden) refresh(); });

  // The "payment confirmed" notice is shown once; a reload should not show it again.
  if (location.search) history.replaceState(null, '', location.pathname + location.hash);

  document.addEventListener('click', async (event) => {
    const button = event.target.closest('[data-copy]');
    if (!button) return;
    const text = document.getElementById(button.dataset.copy).textContent.trim();
    const label = button.querySelector('span');
    try {
      await navigator.clipboard.writeText(text);
      button.dataset.state = 'copied';
      label.textContent = 'Copied';
      announcer.textContent = 'Copied to the clipboard.';
    } catch {
      label.textContent = 'Select and copy';
    }
    setTimeout(() => { delete button.dataset.state; label.textContent = 'Copy'; }, 2000);
  });
})();

// Cronlyn dashboard: the dialog for a lost live connection (App.razor). blazor.web.js puts the connection's state in the dialog's class
// (the CSS shows the matching block) and raises components-reconnect-state-changed on it; this script opens and closes the dialog,
// moves the focus to the state's action and runs the buttons. Adapted from the Blazor Web App template's ReconnectModal.
const dialog = document.getElementById('components-reconnect-modal');
const states = ['show', 'hide', 'retrying', 'failed', 'rejected', 'paused', 'resume-failed'].map(s => `components-reconnect-${s}`);

const setState = state => {
  dialog.classList.remove(...states);
  dialog.classList.add(`components-reconnect-${state}`);
};

// The visible block's main action, or the dialog itself while it only waits, so that the focus stays inside it.
const focusAction = () => {
  const buttons = [...dialog.querySelectorAll('.btn-primary')].filter(b => b.checkVisibility());
  (buttons[0] ?? dialog).focus();
};

const retryWhenVisible = () => {
  if (document.visibilityState === 'visible') retry();
};

async function retry() {
  document.removeEventListener('visibilitychange', retryWhenVisible);
  setState('show');
  dialog.classList.add('reconnect-manual'); // the automatic attempts' counter means nothing here
  focusAction();
  try {
    // true: reconnected, and blazor.web.js hides the dialog. false: the server answered but no longer holds this page's circuit.
    if (!await Blazor.reconnect()) {
      if (await Blazor.resumeCircuit()) dialog.close();
      else setState('rejected');
    }
  } catch {
    // The server is still unreachable.
    setState('failed');
    document.addEventListener('visibilitychange', retryWhenVisible);
  } finally {
    dialog.classList.remove('reconnect-manual');
    if (dialog.open) focusAction();
  }
}

async function resume() {
  try {
    if (!await Blazor.resumeCircuit()) setState('rejected');
  } catch {
    setState('resume-failed');
  }
  if (dialog.open) focusAction();
}

dialog.addEventListener('components-reconnect-state-changed', event => {
  const { state } = event.detail;
  if (state === 'hide') {
    document.removeEventListener('visibilitychange', retryWhenVisible);
    if (dialog.open) dialog.close();
    return;
  }
  if (!dialog.open) dialog.showModal();
  if (state === 'failed') document.addEventListener('visibilitychange', retryWhenVisible);
  if (state !== 'retrying') focusAction();
});

dialog.addEventListener('click', event => {
  const action = event.target instanceof Element ? event.target.closest('[data-reconnect]')?.dataset.reconnect : undefined;
  if (action === 'retry') retry();
  else if (action === 'resume') resume();
  else if (action === 'reload') location.reload();
});

// Escape would leave a page that no longer updates and whose buttons do nothing.
dialog.addEventListener('cancel', event => event.preventDefault());

// Cronlyn dashboard: the dialog for a lost live connection (App.razor). blazor.web.js puts the connection's state in the dialog's class
// (the CSS shows the matching block) and raises components-reconnect-state-changed on it; this script opens and closes the dialog,
// moves the focus to the state's action, runs the buttons and marks the connection on <html> for the top bar's indicator. Adapted from
// the Blazor Web App template's ReconnectModal.
const dialog = document.getElementById('components-reconnect-modal');
const states = ['show', 'hide', 'retrying', 'failed', 'rejected', 'paused', 'resume-failed'].map(s => `components-reconnect-${s}`);

// <html data-cronlyn-connection>: the top bar's indicator (DashboardLayout.razor) reads Live, Reconnecting or Offline from it.
const markConnection = state => {
  const connection = state === 'hide' ? 'live' : state === 'show' || state === 'retrying' ? 'reconnecting' : 'lost';
  document.documentElement.dataset.cronlynConnection = connection;
};

const setState = state => {
  markConnection(state);
  dialog.classList.remove(...states);
  dialog.classList.add(`components-reconnect-${state}`);
};

// The visible block's main action, or the dialog itself while it only waits, so that the focus stays inside it.
const focusAction = () => {
  const buttons = [...dialog.querySelectorAll('.btn-primary')].filter(b => b.checkVisibility());
  (buttons[0] ?? dialog).focus();
};

// While blazor.web.js retries, the dialog is the banner under the top bar (show(): the page stays readable, cronlyn.css draws it);
// when it gives up or needs the operator, a modal dialog (showModal()) with the state's action.
const open = state => {
  const banner = state === 'show' || state === 'retrying';
  if (dialog.open && dialog.matches(':modal') === banner) dialog.close();
  if (!dialog.open) {
    if (banner) dialog.show();
    else dialog.showModal();
  }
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
      if (await Blazor.resumeCircuit()) {
        markConnection('hide');
        dialog.close();
      } else {
        setState('rejected');
      }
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
  markConnection(state);
  if (state === 'hide') {
    document.removeEventListener('visibilitychange', retryWhenVisible);
    if (dialog.open) dialog.close();
    return;
  }
  open(state);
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

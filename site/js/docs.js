/* Content pages: copy buttons on code blocks, the current section in the on-page contents,
   and a static search over search.json (built from every page, loaded on first use). */
(function () {
  'use strict';
  var root = document.documentElement.getAttribute('data-root') || './';

  // ---------------------------------------------------------------- code blocks: language and copy
  [].forEach.call(document.querySelectorAll('.prose pre.shiki'), function (pre) {
    var box = document.createElement('div');
    box.className = 'code';
    pre.parentNode.insertBefore(box, pre);
    box.appendChild(pre);
    var lang = pre.getAttribute('data-lang');
    var bar = document.createElement('div');
    bar.className = 'code__bar';
    bar.innerHTML = (lang && lang !== 'text' ? '<span class="code__lang">' + lang + '</span>' : '') + '<button type="button" class="code__copy">Copy</button>';
    box.insertBefore(bar, pre);
    var btn = bar.querySelector('button');
    btn.addEventListener('click', function () {
      if (!navigator.clipboard) return;
      navigator.clipboard.writeText(pre.innerText.replace(/\n$/, '')).then(function () {
        btn.textContent = 'Copied';
        setTimeout(function () { btn.textContent = 'Copy'; }, 1600);
      });
    });
  });

  // ---------------------------------------------------------------- on-page contents: mark the section being read
  var links = [].slice.call(document.querySelectorAll('.toc a[href^="#"]'));
  var heads = links.map(function (a) { return document.getElementById(decodeURIComponent(a.hash.slice(1))); }).filter(Boolean);
  if (heads.length) {
    var current = null;
    var spy = function () {
      var line = innerHeight * 0.3, cur = heads[0];
      heads.forEach(function (h) { if (h.getBoundingClientRect().top <= line) cur = h; });
      if (innerHeight + scrollY >= document.documentElement.scrollHeight - 2) cur = heads[heads.length - 1];
      if (cur === current) return;
      current = cur;
      links.forEach(function (a) {
        if (a.hash === '#' + cur.id) a.setAttribute('aria-current', 'location'); else a.removeAttribute('aria-current');
      });
    };
    var queued = false;
    addEventListener('scroll', function () { if (!queued) { queued = true; requestAnimationFrame(function () { queued = false; spy(); }); } }, { passive: true });
    spy();
  }
  // ---------------------------------------------------------------- docs menu: the groups a reader opens or closes stay so
  // The current page's group is always open; the others keep the last state the reader gave them (closed by default).
  // The desktop menu and the mobile one show the same groups, so a toggle in one is mirrored in the other.
  var KEY = 'cronlyn.docs.groups', groups = [].slice.call(document.querySelectorAll('details.side__g'));
  if (groups.length) {
    var saved = {};
    try { saved = JSON.parse(localStorage.getItem(KEY)) || {}; } catch { /* storage off: defaults only */ }
    groups.forEach(function (g) {
      var sec = g.getAttribute('data-sec');
      if (!g.querySelector('[aria-current="page"]') && sec in saved) g.open = saved[sec];
      g.addEventListener('toggle', function () {
        if (g.querySelector('[aria-current="page"]')) return;
        saved[sec] = g.open;
        groups.forEach(function (o) { if (o !== g && o.getAttribute('data-sec') === sec && o.open !== g.open) o.open = g.open; });
        try { localStorage.setItem(KEY, JSON.stringify(saved)); } catch { /* storage off */ }
      });
    });
  }

  // The mobile contents closes once a section is picked.
  [].forEach.call(document.querySelectorAll('.mtoc a'), function (a) {
    a.addEventListener('click', function () { a.closest('details').open = false; });
  });
  // The current page stays visible in the horizontally scrolling site navigation.
  var here = document.querySelector('.top__nav [aria-current="page"]');
  if (here && here.parentNode.scrollWidth > here.parentNode.clientWidth) here.parentNode.scrollLeft = here.offsetLeft - 16;

  // ---------------------------------------------------------------- search
  var opens = [].slice.call(document.querySelectorAll('[data-search]'));
  if (!opens.length || !window.HTMLDialogElement) return;
  opens.forEach(function (b) { b.hidden = false; });
  var dlg = document.createElement('dialog');
  dlg.className = 'search';
  dlg.setAttribute('aria-label', 'Search the site');
  dlg.innerHTML = '<form method="dialog" class="search__form" role="search"><label class="vh" for="q">Search the docs, tutorial and comparison</label>' +
    '<input id="q" type="search" placeholder="Search the docs" autocomplete="off" spellcheck="false" aria-controls="search-results" aria-describedby="search-status">' +
    '<button type="submit" class="search__close" value="close">Esc</button></form>' +
    '<p class="search__status" id="search-status" aria-live="polite"></p><ol class="search__results" id="search-results"></ol>';
  document.body.appendChild(dlg);
  var q = dlg.querySelector('input'), list = dlg.querySelector('ol'), status = dlg.querySelector('.search__status');
  var data = null;
  function load() {
    if (data) return Promise.resolve(data);
    return fetch(root + 'search.json').then(function (r) { return r.json(); }).then(function (d) { data = d; return d; });
  }
  function esc(s) { return s.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;'); }
  function mark(s, terms) {
    var out = esc(s);
    terms.forEach(function (t) { out = out.replace(new RegExp('(' + t.replace(/[.*+?^${}()|[\]\\]/g, '\\$&') + ')', 'gi'), '<mark>$1</mark>'); });
    return out;
  }
  function snippet(x, terms) {
    var i = x.toLowerCase().indexOf(terms[0]);
    if (i < 0) return x.slice(0, 140);
    var a = Math.max(0, i - 50);
    return (a ? '...' : '') + x.slice(a, a + 150) + (a + 150 < x.length ? '...' : '');
  }
  function run() {
    var terms = q.value.toLowerCase().split(/\s+/).filter(Boolean);
    if (!terms.length) { list.innerHTML = ''; status.textContent = ''; return; }
    var hits = data.map(function (e) {
      var s = e.s.toLowerCase(), p = e.p.toLowerCase(), x = e.x.toLowerCase(), score = 0;
      for (var i = 0; i < terms.length; i++) {
        var t = terms[i], w = (s.indexOf(t) >= 0 ? 6 : 0) + (p.indexOf(t) >= 0 ? 2 : 0) + (x.indexOf(t) >= 0 ? 1 : 0);
        if (!w) return null;
        score += w;
      }
      return { e: e, score: score };
    }).filter(Boolean).sort(function (a, b) { return b.score - a.score; }).slice(0, 12);
    status.textContent = hits.length ? hits.length + (hits.length === 12 ? '+' : '') + ' results' : 'No results. Try fewer words, or a code like CRN010.';
    list.innerHTML = hits.map(function (h) {
      var e = h.e;
      return '<li><a href="' + root + e.u + '"><span class="search__where">' + esc(e.p) + (e.s !== e.p ? ' <span aria-hidden="true">›</span> ' + mark(e.s, terms) : '') + '</span>' +
        '<span class="search__x">' + mark(snippet(e.x, terms), terms) + '</span></a></li>';
    }).join('');
  }
  function show() {
    dlg.showModal();
    q.select();
    load().then(run);
  }
  opens.forEach(function (b) { b.addEventListener('click', show); });
  q.addEventListener('input', function () { load().then(run); });
  dlg.addEventListener('click', function (e) { if (e.target === dlg) dlg.close(); });
  dlg.addEventListener('keydown', function (e) {
    var items = [].slice.call(list.querySelectorAll('a'));
    var i = items.indexOf(document.activeElement);
    if (e.key === 'ArrowDown') { e.preventDefault(); (items[i + 1] || items[0] || q).focus(); }
    else if (e.key === 'ArrowUp') { e.preventDefault(); (i > 0 ? items[i - 1] : q).focus(); }
    else if (e.key === 'Enter' && document.activeElement === q && items[0]) { e.preventDefault(); location.href = items[0].href; }
  });
  list.addEventListener('click', function (e) { if (e.target.closest('a')) dlg.close(); });
  addEventListener('keydown', function (e) {
    if (e.key !== '/' || dlg.open || e.metaKey || e.ctrlKey || e.altKey) return;
    if (/^(INPUT|TEXTAREA|SELECT)$/.test(document.activeElement.tagName) || document.activeElement.isContentEditable) return;
    e.preventDefault();
    show();
  });
})();

/* Architecture: the Archify frame takes the height of its document, so the page scrolls and the frame never shows a
   scrollbar. The render sizes its diagram from the viewport, but its height stays bounded, so the fit settles in a few passes. */
(function () {
  'use strict';
  var frame = document.querySelector('iframe.arch');
  if (!frame) return;
  function watch() {
    var doc = frame.contentDocument;
    if (!doc || !doc.body) return;
    function fit() {
      var h = Math.ceil(doc.body.getBoundingClientRect().bottom + doc.defaultView.scrollY + parseFloat(getComputedStyle(doc.body).marginBottom));
      if (Math.abs(frame.clientHeight - h) > 1) frame.style.height = h + frame.offsetHeight - frame.clientHeight + 'px';
    }
    // Resized on the next frame, not inside the observer's callback: the frame's new height lays the render out again, which a
    // change made during delivery would report as a ResizeObserver loop.
    new ResizeObserver(function () { requestAnimationFrame(fit); }).observe(doc.body);
    fit();
  }
  frame.addEventListener('load', watch);
  if (frame.contentDocument && frame.contentDocument.readyState === 'complete' && frame.contentDocument.URL !== 'about:blank') watch();
})();

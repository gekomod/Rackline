/* rackline.pl — język, menu na telefonie, pliki z najnowszego wydania na GitHubie, lista zmian. */
(function () {
  'use strict';
  var KEY = 'rackline-lang';
  var REPO = 'https://api.github.com/repos/gekomod/Rackline';
  var RELEASES = 'https://github.com/gekomod/Rackline/releases';

  function lang() {
    var saved = null;
    try { saved = localStorage.getItem(KEY); } catch (e) { /* tryb prywatny */ }
    if (saved === 'pl' || saved === 'en') return saved;
    return String(navigator.language || '').toLowerCase().indexOf('pl') === 0 ? 'pl' : 'en';
  }

  // Zapisuje wybór tylko po kliknięciu; przy wejściu język wynika z przeglądarki, dopóki ktoś nie wybierze.
  function setLang(l) {
    l = l === 'en' ? 'en' : 'pl';
    try { localStorage.setItem(KEY, l); } catch (e) { /* bez zapisu */ }
    apply(l);
  }

  function apply(l) {
    var html = document.documentElement;
    html.dataset.lang = l;
    html.lang = l;
    var en = document.body && document.body.getAttribute('data-title-en');
    if (en) {
      if (!html.dataset.titlePl) html.dataset.titlePl = document.title;
      document.title = l === 'en' ? en : html.dataset.titlePl;
    }
    var btns = document.querySelectorAll('[data-set-lang]');
    for (var i = 0; i < btns.length; i++) btns[i].setAttribute('aria-pressed', String(btns[i].getAttribute('data-set-lang') === l));
    render();
  }

  // Pliki aplikacji: nigdy nic z „server” w nazwie; MSI w języku strony.
  function pickApp(assets, l) {
    var app = (assets || []).filter(function (a) { return !/server/i.test(a.name); });
    var find = function (re) { return app.find(function (a) { return re.test(a.name); }); };
    return {
      exe: find(/setup.*\.exe$/i) || find(/\.exe$/i),
      msi: find(l === 'en' ? /en-US\.msi$/i : /pl-PL\.msi$/i) || find(/\.msi$/i)
    };
  }

  function pickServer(assets) {
    var rules = [['exe', /server-setup.*\.exe$/i], ['deb', /_amd64\.deb$/i], ['tar', /linux-x64\.tar\.gz$/i]];
    var out = [];
    rules.forEach(function (r) {
      var a = (assets || []).find(function (x) { return r[1].test(x.name); });
      if (a) out.push({ key: r[0], asset: a });
    });
    return out;
  }

  // Opis wydania (Markdown) → [[rodzaj, tekst]]; wydanie w dwóch językach ma blok na język.
  function parseNotes(body, pl) {
    var tagOf = function (h) { return /nowe|nowo|new|dodan|added|feature|funkcj/i.test(h) ? 'new' : /poprawk|napraw|fix|bug|błąd/i.test(h) ? 'fix' : /zmian|change|improv|ulepsz/i.test(h) ? 'change' : null; };
    var clean = function (t) { return t.replace(/\[([^\]]+)\]\([^)]*\)/g, '$1').replace(/\*\*|__|`/g, '').trim(); };
    var blocks = [];
    String(body || '').split(/\r?\n/).forEach(function (raw) {
      var line = raw.trim();
      if (!blocks.length || /^#{1,2}\s/.test(line)) blocks.push([]);
      blocks[blocks.length - 1].push(line);
    });
    var pick = blocks;
    if (blocks.length > 1) {
      var polish = function (blk) { var t = blk.join(' '); return (t.match(/[ąćęłńóśźż]/gi) || []).length >= t.length * 0.01; };
      var own = blocks.filter(function (blk) { return polish(blk) === !!pl; });
      if (own.length) pick = own;
    }
    var out = [], cur = 'change';
    [].concat.apply([], pick).forEach(function (line) {
      var h = /^(#{1,6})\s+(.*)$/.exec(line);
      if (h) {
        var title = clean(h[2]), tag = tagOf(title);
        if (/^(pliki|files|assets|pobieranie|downloads?|sumy kontrolne|checksums)\b/i.test(title)) cur = null;
        else if (/^(inne|other|misc)/i.test(title)) cur = 'change';
        else if (tag) cur = tag;
        else if (h[1].length >= 3) { out.push(['new', title]); cur = null; }
        else cur = 'new';
        return;
      }
      var m = /^[-*]\s+(.*)$/.exec(line);
      if (m && cur) out.push([cur, clean(m[1])]);
    });
    return out;
  }

  var state = { rel: null, err: false };
  var mb = function (a) { return Math.round(a.size / 1048576) + ' MB'; };
  var each = function (sel, fn) { var n = document.querySelectorAll(sel); for (var i = 0; i < n.length; i++) fn(n[i]); };
  var esc = function (s) { return String(s).replace(/[&<>"]/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]; }); };

  function render() {
    var l = document.documentElement.dataset.lang || lang(), pl = l === 'pl';
    var rel = state.rel || [], latest = rel[0];
    var assets = latest && Array.isArray(latest.assets) ? latest.assets : [];
    var files = {};
    var app = pickApp(assets, l);
    if (app.exe) files.exe = app.exe;
    if (app.msi) files.msi = app.msi;
    pickServer(assets).forEach(function (s) { files['srv-' + s.key] = s.asset; });
    each('[data-dl]', function (el) {
      var f = files[el.getAttribute('data-dl')];
      if (f) el.href = f.browser_download_url;
    });
    each('[data-dl-name]', function (el) {
      var f = files[el.getAttribute('data-dl-name')];
      if (f) el.textContent = f.name + ' · ' + mb(f);
    });
    each('[data-sha]', function (el) {
      var d = app.exe && app.exe.digest;
      el.textContent = d ? 'SHA-256 (' + app.exe.name + ') · ' + String(d).replace(/^sha256:/i, '') : '';
      el.hidden = !d;
    });
    if (latest) {
      var ver = 'v' + String(latest.tag_name || '').replace(/^v/i, '');
      each('[data-ver]', function (el) { el.textContent = ver; });
    }
    each('[data-changelog]', function (box) {
      var tagLabel = { new: pl ? 'nowe' : 'new', fix: pl ? 'poprawka' : 'fix', change: pl ? 'zmiana' : 'change' };
      var msg = state.err ? (pl ? 'Nie udało się pobrać listy wydań z GitHuba — zobacz „Wszystkie wydania”.' : 'Could not load releases from GitHub — see “All releases”.')
        : state.rel === null ? (pl ? 'Wczytywanie wydań…' : 'Loading releases…')
        : !rel.length ? (pl ? 'Brak opublikowanych wydań.' : 'No releases published yet.') : '';
      if (msg) { box.innerHTML = '<p class="muted">' + esc(msg) + '</p>'; return; }
      box.innerHTML = rel.slice(0, 6).map(function (r, i) {
        var items = parseNotes(r.body, pl);
        if (!items.length) items = [['change', pl ? 'Szczegóły w opisie wydania na GitHubie' : 'See the release notes on GitHub']];
        var d = r.published_at || r.created_at;
        var date = d ? new Date(d).toLocaleDateString(pl ? 'pl-PL' : 'en-US', { day: 'numeric', month: 'short', year: 'numeric' }) : '';
        return '<article class="cl-item' + (i === 0 ? ' cl-latest' : '') + '"><header><a href="' + esc(r.html_url) + '">v' +
          esc(String(r.tag_name || '').replace(/^v/i, '')) + '</a><time>' + esc(date) + '</time></header><ul>' +
          items.map(function (it) { return '<li><span class="tag tag-' + it[0] + '">' + tagLabel[it[0]] + '</span>' + esc(it[1]) + '</li>'; }).join('') +
          '</ul></article>';
      }).join('');
    });
  }

  function load() {
    if (window.RACKLINE_NO_FETCH || !document.querySelector('[data-dl],[data-ver],[data-changelog]')) return;
    fetch(REPO + '/releases?per_page=10')
      .then(function (r) { return r.ok ? r.json() : Promise.reject(r.status); })
      .then(function (list) { state.rel = (Array.isArray(list) ? list : []).filter(function (r) { return !r.draft && !r.prerelease; }); state.err = false; render(); })
      .catch(function () { state.err = true; render(); });
  }

  function init() {
    each('[data-set-lang]', function (b) { b.addEventListener('click', function () { setLang(b.getAttribute('data-set-lang')); }); });
    each('.menu-btn', function (b) {
      b.addEventListener('click', function () {
        var head = b.closest('.site-head');
        var open = head.classList.toggle('open');
        b.setAttribute('aria-expanded', String(open));
      });
    });
    apply(lang());
    load();
  }

  window.Rackline = { lang: lang, setLang: setLang, pickApp: pickApp, pickServer: pickServer, parseNotes: parseNotes, releasesPage: RELEASES };
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', init); else init();
})();

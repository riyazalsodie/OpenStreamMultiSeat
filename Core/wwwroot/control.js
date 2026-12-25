// Control tab: block websites and applications, either on the OpenStreamMS seats only
// (main desktop unaffected) or on the whole PC.
// Backend: GET /api/block/status, PUT /api/block/sites, PUT /api/block/apps, PUT /api/block/scope.
(function () {
  'use strict';

  let ctrlState = null;

  const APP_PRESETS = ['chrome.exe', 'msedge.exe', 'brave.exe', 'firefox.exe', 'discord.exe', 'steam.exe', 'telegram.exe'];

  function el(id) { return document.getElementById(id); }

  function errText(res) {
    return res.text().then(txt => {
      if (!txt) return 'Error ' + res.status;
      try {
        const j = JSON.parse(txt);
        return j.message || j.detail || j.title || txt;
      } catch (_) { return txt; }
    }).catch(() => 'Error ' + res.status);
  }

  function showErr(which, msg) {
    const box = el(which === 'sites' ? 'ctrl-sites-error' : 'ctrl-apps-error');
    if (!box) return;
    if (!msg) { box.classList.add('hidden'); box.textContent = ''; return; }
    box.textContent = msg;
    box.classList.remove('hidden');
  }

  function rowButton(label, cls, fn) {
    const b = document.createElement('button');
    b.type = 'button';
    b.className = 'btn btn-sm ' + cls;
    b.textContent = label;
    b.addEventListener('click', fn);
    return b;
  }

  function makeRow(name, sub, actionLabel, actionCls, actionFn) {
    const row = document.createElement('div');
    row.className = 'ctrl-row';
    const main = document.createElement('span');
    main.className = 'ctrl-row-main';
    const n = document.createElement('span');
    n.className = 'ctrl-row-name';
    n.textContent = name;
    const s = document.createElement('span');
    s.className = 'ctrl-row-sub';
    s.textContent = sub;
    main.appendChild(n);
    main.appendChild(s);
    row.appendChild(main);
    row.appendChild(rowButton(actionLabel, actionCls, actionFn));
    return row;
  }

  function isSeatsScope() { return !ctrlState || ctrlState.scope !== 'all'; }

  function renderControl() {
    const s = ctrlState;
    if (!s) return;

    // ── Scope (seats only / whole PC) ──
    const seats = isSeatsScope();
    const bSeats = el('ctrl-scope-seats');
    const bAll = el('ctrl-scope-all');
    if (bSeats) {
      bSeats.classList.toggle('active', seats);
      bSeats.setAttribute('aria-pressed', seats ? 'true' : 'false');
    }
    if (bAll) {
      bAll.classList.toggle('active', !seats);
      bAll.setAttribute('aria-pressed', !seats ? 'true' : 'false');
    }
    const scopeStatus = el('ctrl-scope-status');
    if (scopeStatus) {
      if (seats) {
        const users = s.seatUsers || [];
        scopeStatus.textContent = users.length
          ? 'Applied only on OpenStreamMS seats: ' + users.join(', ') + '. The main desktop is not affected.'
          : 'No seat with its own Windows user is configured, so seat-only blocking has no effect yet.';
      } else {
        scopeStatus.textContent = 'Applied on the whole PC: the main desktop and every seat.';
      }
    }

    const enabled = el('ctrl-enabled');
    if (enabled) enabled.checked = !!s.sitesEnabled;

    // ── Websites ──
    const sites = el('ctrl-sites-list');
    if (sites) {
      sites.textContent = '';
      const domains = s.domains || [];
      if (!domains.length) {
        const empty = document.createElement('div');
        empty.className = 'ctrl-empty';
        empty.textContent = 'No websites blocked yet. Add a domain above (for example facebook.com).';
        sites.appendChild(empty);
      } else {
        domains.forEach(d => sites.appendChild(makeRow(
          d,
          seats ? 'blocked in seat browsers (system proxy)' : 'blocked via hosts file · all sessions',
          'Unblock', 'btn-danger',
          () => ctrlRemoveSite(d)
        )));
      }
      const note = el('ctrl-hosts-note');
      if (note) {
        if (seats) {
          note.textContent = 'Seat-only mode: blocks via the Windows proxy (PAC) for the seat account(s). The main PC opens these sites normally. Apps that ignore the system proxy (some games or command-line tools) may still reach them.';
        } else {
          note.textContent = 'Windows hosts file: ' + (s.hostsPath || '') + (s.sitesEnabled ? '' : ' · website blocking is paused');
        }
      }
    }

    // ── Apps ──
    const apps = el('ctrl-apps-list');
    if (apps) {
      apps.textContent = '';
      const list = s.apps || [];
      if (!list.length) {
        const empty = document.createElement('div');
        empty.className = 'ctrl-empty';
        empty.textContent = 'No applications blocked yet. Add an executable name above (for example chrome.exe).';
        apps.appendChild(empty);
      } else {
        list.forEach(a => apps.appendChild(makeRow(
          a,
          seats ? 'blocked from running on seats' : 'blocked from running on this PC',
          'Unblock', 'btn-danger',
          () => ctrlRemoveApp(a)
        )));
      }
    }

    const appsNote = el('ctrl-apps-note');
    if (appsNote) {
      appsNote.textContent = seats
        ? 'Seat-only mode: launching this program inside a seat shows a short notice instead, and copies already open in a seat are closed. It still opens normally on the main desktop. Works by executable name; core Windows processes cannot be blocked.'
        : 'Whole-PC mode: launching this program anywhere (main desktop and seats) shows a short notice instead, and copies already open are closed. Works by executable name; core Windows processes cannot be blocked.';
    }

    const presets = el('ctrl-app-presets');
    if (presets) {
      presets.textContent = '';
      const label = document.createElement('span');
      label.className = 'ctrl-presets-label';
      label.textContent = 'Quick add:';
      presets.appendChild(label);
      const list = s.apps || [];
      APP_PRESETS.forEach(p => {
        const b = document.createElement('button');
        b.type = 'button';
        b.className = 'ctrl-preset';
        b.textContent = p;
        if (list.some(x => x.toLowerCase() === p)) {
          b.disabled = true;
          b.title = 'Already blocked';
        } else {
          b.addEventListener('click', () => ctrlAddAppByName(p));
        }
        presets.appendChild(b);
      });
    }
  }

  async function loadControl() {
    try {
      const res = await api('GET', '/api/block/status');
      if (!res || !res.ok) { toast('Could not load website and app blocking settings', true); return; }
      ctrlState = await res.json();
      renderControl();
    } catch (e) {
      toast('Could not load website and app blocking settings', true);
    }
  }

  async function saveSites(domains, enabled) {
    showErr('sites', '');
    const res = await api('PUT', '/api/block/sites', { enabled: !!enabled, domains });
    if (!res) { toast('Connection error', true); return false; }
    if (!res.ok) { showErr('sites', await errText(res)); return false; }
    ctrlState = await res.json();
    renderControl();
    return true;
  }

  async function saveApps(apps) {
    showErr('apps', '');
    const res = await api('PUT', '/api/block/apps', { apps });
    if (!res) { toast('Connection error', true); return false; }
    if (!res.ok) { showErr('apps', await errText(res)); return false; }
    ctrlState = await res.json();
    renderControl();
    return true;
  }

  async function ctrlSetScope(scope) {
    if (!ctrlState || ctrlState.scope === scope) return;
    showErr('sites', '');
    showErr('apps', '');
    const res = await api('PUT', '/api/block/scope', { scope });
    if (!res) { toast('Connection error', true); return; }
    if (!res.ok) { toast(await errText(res), true); return; }
    ctrlState = await res.json();
    renderControl();
    toast(scope === 'all' ? 'Blocking now applies to the whole PC' : 'Blocking now applies to seats only');
  }

  async function ctrlToggleEnabled(on) {
    if (!ctrlState) return;
    const ok = await saveSites(ctrlState.domains || [], !!on);
    if (ok) toast(on ? 'Website blocking enabled' : 'Website blocking paused');
    else if (el('ctrl-enabled')) el('ctrl-enabled').checked = !!ctrlState.sitesEnabled;
  }

  async function ctrlAddSite(ev) {
    if (ev) ev.preventDefault();
    if (!ctrlState) return;
    const input = el('ctrl-site-input');
    const value = (input.value || '').trim();
    if (!value) { showErr('sites', 'Enter a website address, for example facebook.com.'); return; }
    const ok = await saveSites([...(ctrlState.domains || []), value], ctrlState.sitesEnabled);
    if (ok) {
      input.value = '';
      toast('Website blocked');
    }
  }

  async function ctrlRemoveSite(domain) {
    if (!ctrlState) return;
    const ok = await saveSites((ctrlState.domains || []).filter(d => d !== domain), ctrlState.sitesEnabled);
    if (ok) toast('Website unblocked');
  }

  async function ctrlAddAppByName(name) {
    if (!ctrlState) return false;
    const ok = await saveApps([...(ctrlState.apps || []), name]);
    if (ok) toast('App blocked');
    return ok;
  }

  async function ctrlAddApp(ev) {
    if (ev) ev.preventDefault();
    if (!ctrlState) return;
    const input = el('ctrl-app-input');
    const value = (input.value || '').trim();
    if (!value) { showErr('apps', 'Enter a program name, for example chrome.exe.'); return; }
    const ok = await ctrlAddAppByName(value);
    if (ok) input.value = '';
  }

  async function ctrlRemoveApp(name) {
    if (!ctrlState) return;
    const ok = await saveApps((ctrlState.apps || []).filter(a => a !== name));
    if (ok) toast('App unblocked');
  }

  window.loadControl = loadControl;
  window.ctrlSetScope = ctrlSetScope;
  window.ctrlToggleEnabled = ctrlToggleEnabled;
  window.ctrlAddSite = ctrlAddSite;
  window.ctrlRemoveSite = ctrlRemoveSite;
  window.ctrlAddApp = ctrlAddApp;
  window.ctrlRemoveApp = ctrlRemoveApp;
})();

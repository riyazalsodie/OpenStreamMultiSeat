// Control tab: block websites (Windows hosts file) and applications (IFEO) on this PC.
// Backend: GET /api/block/status, PUT /api/block/sites, PUT /api/block/apps.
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

  function makeRow(name, sub, actionLabel, actionCls, actionFn, extra) {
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
    if (extra) row.appendChild(extra);
    row.appendChild(rowButton(actionLabel, actionCls, actionFn));
    return row;
  }

  function renderControl() {
    const s = ctrlState;
    if (!s) return;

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
          'blocks ' + d + ' and www.' + d,
          'Unblock', 'btn-danger',
          () => ctrlRemoveSite(d)
        )));
      }
      const note = el('ctrl-hosts-note');
      if (note) note.textContent = s.hostsPath ? 'Windows hosts file: ' + s.hostsPath + (s.sitesEnabled ? '' : ' · website blocking is paused') : '';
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
          'blocked from running on this PC',
          'Unblock', 'btn-danger',
          () => ctrlRemoveApp(a)
        )));
      }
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
  window.ctrlToggleEnabled = ctrlToggleEnabled;
  window.ctrlAddSite = ctrlAddSite;
  window.ctrlRemoveSite = ctrlRemoveSite;
  window.ctrlAddApp = ctrlAddApp;
  window.ctrlRemoveApp = ctrlRemoveApp;
})();

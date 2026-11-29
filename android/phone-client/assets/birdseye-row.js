/* Shared phone/TV presentation. The caller supplies authorized observations and
   explicit local-monotonic presence.receivedAt. Rendering never probes a host,
   grants control, reads storage, or calls a native bridge. */
(function (scope) {
  'use strict';
  const NS = 'http://www.w3.org/2000/svg';
  const triggerLabels = {'host-online':'Host came online','viewer-joined':'Viewer joined','transfer-started':'Transfer started','codex-connected':'Codex connected','codex-activity':'Codex activity','codex-tool':'Codex tool','mcp-live-view':'MCP live view started','cli-live-view':'CLI live view started'};
  function toolEvent(event) {
    return event?.kind === 'codex-tool' && ['mcp','cli'].includes(event.source) &&
      typeof event.tool === 'string' && /^[a-z][a-z0-9_.-]{0,79}$/i.test(event.tool) &&
      typeof event.id === 'string' && /^[a-f0-9]{32}$/i.test(event.id.replaceAll('-','')) &&
      typeof event.at === 'string' && Number.isFinite(Date.parse(event.at));
  }
  function eventLabel(event) {
    const label = toolEvent(event) ? event.source.toUpperCase() + ' · ' + event.tool : triggerLabels[event.kind];
    const actor = event.actor;
    if (['codex','cli'].includes(actor?.clientKind) && typeof actor.agentThread === 'string' &&
        /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(actor.agentThread)) return label + ' · Codex ' + actor.agentThread.toLowerCase();
    if (actor?.clientKind === 'codex' || event.source === 'mcp' || ['codex-connected','codex-activity'].includes(event.kind))
      return label + ' · Session unavailable';
    return label + (typeof event.actor?.name === 'string' ? ' · ' + event.actor.name + (event.actor.verified === true ? '' : ' (device-reported)') : '');
  }
  function subMillisecond(stamp) {
    const fraction = /\.(\d+)(?:z|[+-]\d{2}:\d{2})$/i.exec(stamp)?.[1] || '';
    return Number(fraction.padEnd(7, '0').slice(3, 7));
  }
  function renderHistory(container, records, emptyText) {
    const signature = JSON.stringify(records.map(({event, machine}) => [event.id, event.kind, event.at, eventLabel(event), machine]));
    if (container.dataset.content === signature) return;
    const scroll = container.scrollTop;
    container.replaceChildren(...records.map(({event, machine}) => {
      const item = document.createElement('li'), label = document.createElement('span'), time = document.createElement('time');
      label.textContent = (machine ? machine + ' · ' : '') + eventLabel(event);
      time.dateTime = event.at; time.textContent = new Date(event.at).toLocaleString(); item.append(label, time); return item;
    }));
    if (!records.length) { const empty = document.createElement('li'); empty.textContent = emptyText; container.append(empty); }
    container.scrollTop = scroll;
    container.dataset.content = signature;
  }
  const path = {
    eye: 'M1 10C10-3 22-3 31 10C22 23 10 23 1 10Z',
    attention: 'M3 15C6 12 4 4 10 4C16 4 14 12 17 15ZM10 2V4M8 17Q10 20 12 17',
    failed: 'M10 2L19 18H1ZM10 7V11.5M10 14.5V14.8',
    reconnecting: 'M5 4V8H15V4M10 1V4M7 8V10M13 8V10M5 16V12H15V16M10 16V19'
  };
  function svg(shape, count) {
    const node = document.createElementNS(NS, 'svg');
    node.setAttribute('viewBox', shape === 'eye' ? '0 0 32 20' : '0 0 20 20');
    node.setAttribute('aria-hidden', 'true');
    const line = document.createElementNS(NS, 'path'); line.setAttribute('d', path[shape]);
    line.setAttribute('fill', 'none'); line.setAttribute('stroke', 'currentColor');
    line.setAttribute('stroke-width', shape === 'eye' ? '1.3' : '1.65');
    line.setAttribute('stroke-linecap', 'round'); line.setAttribute('stroke-linejoin', 'round');
    if (shape === 'reconnecting') line.setAttribute('transform', 'rotate(-45 10 10)');
    node.append(line);
    if (shape === 'eye') {
      const text = document.createElementNS(NS, 'text'); text.setAttribute('x', '16'); text.setAttribute('y', '10.6');
      text.setAttribute('text-anchor', 'middle'); text.setAttribute('dominant-baseline', 'central');
      text.setAttribute('fill', 'currentColor'); text.setAttribute('font-size', '12'); text.setAttribute('font-weight', '700');
      text.textContent = count === null ? '—' : String(count); node.append(text);
    }
    return node;
  }
  function mount(container, options) {
    const design = options.design;
    const showRecentActivity = options.showRecentActivity !== false;
    const showCodexHeader = showRecentActivity && options.showCodexHeader !== false;
    if (design.format !== 1 || design.columns.map(c => c.key).join(',') !== 'online,machine,viewers,activity,notice,local')
      throw new Error('Unsupported Bird’s Eye design.');
    const now = options.now || (() => performance.now());
    const root = document.createElement('section'); root.className = 'bird-eye'; root.setAttribute('aria-label', design.labels.title);
    root.style.setProperty('--bird-columns', design.columns.map(c => c.width ? c.width + 'px' : 'minmax(0,1fr)').join(' '));
    root.style.setProperty('--bird-row-height', design.rowHeight + 'px');
    root.style.setProperty('--bird-name-size', design.nameFontPoints * 4 / 3 + 'px');
    root.style.setProperty('--bird-version-size', design.versionFontPoints * 4 / 3 + 'px');
    const title = document.createElement('h2'); title.textContent = design.labels.title;
    const codexHeader = document.createElement('section'); codexHeader.className = 'bird-codex-header'; codexHeader.setAttribute('aria-label', 'Codex activity');
    const latestCodex = document.createElement('div'); latestCodex.className = 'bird-codex-latest'; latestCodex.setAttribute('role', 'status');
    const codexDetails = document.createElement('details'); codexDetails.className = 'bird-recent bird-codex-recent';
    const codexExpander = document.createElement('summary'); codexExpander.textContent = 'Recent activity'; codexExpander.tabIndex = 0;
    codexExpander.dataset.key = 'bird-codex-recent'; codexExpander.setAttribute('aria-label', 'Recent Codex activity');
    const codexHistory = document.createElement('ul'); codexHistory.className = 'bird-triggers';
    codexHistory.tabIndex = 0; codexHistory.dataset.key = 'bird-codex-history';
    codexHistory.setAttribute('aria-label', 'Last 50 recorded Codex tool actions');
    codexHistory.addEventListener('keydown', event => {
      const step = event.key === 'ArrowDown' ? 36 : event.key === 'ArrowUp' ? -36 : 0;
      if (!step || step < 0 && codexHistory.scrollTop <= 0 ||
          step > 0 && codexHistory.scrollTop + codexHistory.clientHeight >= codexHistory.scrollHeight - 1) return;
      codexHistory.scrollTop += step;
      event.preventDefault(); event.stopPropagation();
    });
    codexDetails.append(codexExpander, codexHistory); codexHeader.append(latestCodex, codexDetails);
    const search = document.createElement('input'); search.type = 'search'; search.placeholder = design.labels.search;
    search.setAttribute('aria-label', design.labels.search); search.dataset.key = 'bird-search';
    const list = document.createElement('div'); list.className = 'bird-list';
    const summary = document.createElement('div'); summary.className = 'bird-summary'; summary.setAttribute('role', 'status');
    root.append(title);
    if (showCodexHeader) root.append(codexHeader);
    root.append(search, list, summary); container.replaceChildren(root);
    let models = [], nestCodex = [], disposed = false, failure = '';
    const rows = new Map(), disconnected = new Map(), previousOnline = new Map();
    function button(label, key, action) {
      const node = document.createElement('button'); node.type = 'button'; node.className = 'bird-cell';
      node.setAttribute('aria-label', label); node.dataset.key = key;
      node.addEventListener('click', () => { const item = models.find(h => h.id === node.dataset.host); if (item) action(item); });
      return node;
    }
    function createRow(host) {
      const row = document.createElement('div'); row.className = 'bird-row'; row.dataset.host = host.id;
      const dot = document.createElement('span'); dot.className = 'bird-dot-cell bird-cell';
      const lamp = document.createElement('span'); lamp.className = 'bird-dot'; dot.append(lamp);
      const machine = button('', 'bird-machine-' + host.id, h => options.onOpen?.(h)); machine.classList.add('bird-machine');
      const name = document.createElement('span'); name.className = 'bird-name';
      const version = document.createElement('span'); version.className = 'bird-version'; machine.append(name, version);
      const viewers = button('Inspect connected viewers', 'bird-viewers-' + host.id, h => options.onViewers?.(h));
      viewers.classList.add('bird-viewers');
      const activity = options.onActivity ? button('Activity', 'bird-activity-' + host.id, h => options.onActivity(h)) : document.createElement('span');
      activity.className += ' bird-cell bird-activity';
      const notice = button('Machine status', 'bird-notice-' + host.id, h => options.onNotice?.(h)); notice.classList.add('bird-notice');
      const local = button('Local route', 'bird-local-' + host.id, h => options.onLocal?.(h)); local.classList.add('bird-local');
      const transfer = document.createElement('span'); transfer.className = 'bird-transfer'; machine.append(transfer);
      const details = document.createElement('details'); details.className = 'bird-recent';
      const expander = document.createElement('summary'); expander.textContent = 'Recent activity'; expander.tabIndex = 0; expander.dataset.key = 'bird-recent-' + host.id;
      expander.setAttribute('aria-label', 'Recent activity for ' + (host.name || host.id));
      const history = document.createElement('ul'); history.className = 'bird-triggers'; details.append(expander, history);
      for (const node of [machine, viewers, activity, notice, local]) node.dataset.host = host.id;
      row.append(dot, machine, viewers, activity, notice, local);
      if (showRecentActivity) row.append(details);
      return {row, dot, machine, name, version, viewers, activity, notice, local, transfer, details, expander, history};
    }
    function fresh(host) {
      const age = now() - host.presence?.receivedAt;
      return host.online === true && Number.isFinite(age) && age >= 0 && age <= design.semantics.presenceFreshnessSeconds * 1000;
    }
    function renderCodexHistory() {
      const codex = models.flatMap(host => (Array.isArray(host.recentCodexTriggers) ? host.recentCodexTriggers : [])
        .filter(toolEvent).map(event => ({event, machine:host.name || host.id})))
        .concat(nestCodex.filter(toolEvent).map(event => ({event, machine:event.machineName})))
        .sort((a,b) => Date.parse(b.event.at) - Date.parse(a.event.at) ||
          subMillisecond(b.event.at) - subMillisecond(a.event.at) || a.event.id.localeCompare(b.event.id));
      const seen = new Set();
      const eventId = record => record.event.id.replaceAll('-','').toLowerCase();
      const knownMachines = new Set(codex.filter(record => record.machine).map(eventId));
      const recentCodex = codex.filter(record => {
        const id = eventId(record);
        if (!record.machine && knownMachines.has(id)) return false;
        if (seen.has(id)) return false;
        seen.add(id); return true;
      }).slice(0,50).map(record => ({...record, machine:record.machine || 'Nest'}));
      const newest = recentCodex[0];
      const latestText = newest ? newest.machine + ' · ' + eventLabel(newest.event) + ' · ' + new Date(newest.event.at).toLocaleString() : 'No recorded Codex tool activity';
      if (latestCodex.textContent !== latestText) latestCodex.textContent = latestText;
      latestCodex.title = latestText;
      renderHistory(codexHistory, recentCodex, 'No recorded Codex tool activity');
    }
    function render() {
      if (disposed) return;
      const active = root.contains(document.activeElement) ? document.activeElement?.dataset.key : null;
      const scroll = list.scrollTop;
      if (showCodexHeader) renderCodexHistory();
      const ids = new Set(models.map(h => h.id));
      for (const [id, record] of rows) if (!ids.has(id)) { record.row.remove(); rows.delete(id); }
      let index = 0;
      for (const host of models) {
        const view = rows.get(host.id) || createRow(host); rows.set(host.id, view);
        const match = String(host.name || '').toLowerCase().includes(search.value.trim().toLowerCase()); view.row.hidden = !match;
        if (list.children[index] !== view.row) list.insertBefore(view.row, list.children[index] || null); index++;
        const current = fresh(host), presence = current ? host.presence : null;
        const count = Array.isArray(presence?.viewers) ? presence.viewers.length : null;
        view.dot.classList.toggle('online', host.online === true);
        view.dot.classList.toggle('unknown', typeof host.online !== 'boolean');
        view.dot.title = host.online === true ? 'Host online' : host.online === false ? 'Host offline' : 'Host status not reported';
        view.dot.setAttribute('aria-label', view.dot.title);
        view.name.textContent = host.name || '';
        view.name.classList.toggle('controlled', !!presence?.controller);
        const version = typeof host.hostVersion === 'string' ? host.hostVersion.split('+', 1)[0] : '';
        view.version.textContent = version ? (host.online === true ? design.labels.versionPrefix : design.labels.offlineVersionPrefix) + version : design.labels.unknownVersion;
        view.machine.disabled = host.allowed === false || host.online === false;
        view.machine.setAttribute('aria-label', [host.name, view.version.textContent].join(', '));
        view.machine.title = (host.name || '') + '\nLast reported host version: ' + (host.hostVersion || 'Not reported') +
          '\nHost build: ' + (host.hostBuild || 'Not reported') + '\nLast check-in: ' + (host.lastCheckIn || 'Not reported');
        view.viewers.replaceChildren(svg('eye', count));
        view.viewers.title = count === null ? 'Viewer details unavailable' : count + ' connected';
        view.viewers.setAttribute('aria-label', view.viewers.title + '. Inspect connected viewers.');
        const actor = presence?.activity;
        const kind = actor?.kind;
        const image = kind && options.icons?.[kind];
        view.activity.replaceChildren();
        if (image) { const logo = document.createElement('img'); logo.src = image; logo.alt = kind === 'android' ? 'Android viewer' : kind === 'cli' ? 'CLI activity' : 'Codex'; view.activity.append(logo); }
        if (kind === 'codex' && actor.platform === 'android' && options.icons?.androidOverlay) {
          const layer = document.createElement('img'); layer.src = options.icons.androidOverlay;
          layer.className = 'bird-android-overlay'; layer.alt = 'Android interaction'; view.activity.append(layer);
        }
        view.activity.classList.toggle('active', kind === 'codex' && actor.connected === true && actor.persistent === true);
        if (view.activity.tagName === 'BUTTON') view.activity.disabled = !image;
        view.activity.title = kind ? actor.connected ? 'Active ' + kind + ' connection' : kind + ' activity' : 'No recent Codex or CLI activity';
        view.transfer.hidden = !(actor?.connected === true && actor.transferring === true);
        let notification = host.notice;
        if (!notification && host.allowed === false) notification = {kind: 'attention', description: 'Blocked in Nest. Review this machine’s access settings.'};
        if (!notification && host.reviewRequired) notification = {kind: 'attention', description: 'This machine’s changed certificate needs administrator review.'};
        if (!notification && disconnected.has(host.id) && now() - disconnected.get(host.id) < 30000) notification = {kind: 'reconnecting', description: 'Connection lost. Waiting for the host to reconnect.'};
        const noticeKind = ['attention', 'failed', 'reconnecting'].includes(notification?.kind) ? notification.kind : null;
        view.notice.replaceChildren(...(noticeKind ? [svg(noticeKind)] : []));
        view.notice.dataset.kind = noticeKind || ''; view.notice.title = notification?.description || 'No notifications';
        view.notice.disabled = !noticeKind;
        view.notice.setAttribute('aria-label', view.notice.title);
        const verified = host.online === true && host.allowed !== false && !host.reviewRequired && host.local?.verified === true;
        view.local.textContent = verified ? design.labels.verifiedLocal : '';
        view.local.disabled = !verified;
        view.local.title = host.local?.description || 'Local route has not been verified.';
        if (showRecentActivity) {
          view.expander.setAttribute('aria-label', 'Recent activity for ' + (host.name || host.id));
          const triggers = (Array.isArray(host.recentTriggers) ? host.recentTriggers : []).filter(event =>
            event && triggerLabels[event.kind] && (event.kind !== 'codex-tool' || toolEvent(event)) &&
            typeof event.at === 'string' && Number.isFinite(Date.parse(event.at))).slice(0, 10);
          renderHistory(view.history, triggers.map(event => ({event})), 'No recorded activity');
        }
      }
      list.scrollTop = scroll;
      if (active && document.activeElement?.dataset.key !== active) {
        const target = [...root.querySelectorAll('[data-key]')].find(e => e.dataset.key === active && !e.disabled && !e.closest('[hidden]'));
        target?.focus({preventScroll: true});
      }
      summary.textContent = failure || models.filter(h => h.online === true).length + ' online · ' + models.length + ' machines';
    }
    search.addEventListener('input', render);
    const timer = options.timers === false ? null : setInterval(render, 1000);
    const api = {
      update(hosts, recentNestCodex = []) {
        const ids = new Set();
        if (!Array.isArray(hosts)) throw new Error('Invalid Bird’s Eye inventory.');
        for (const host of hosts) {
          if (!host || typeof host.id !== 'string' || !host.id || ids.has(host.id)) throw new Error('Invalid Bird’s Eye inventory.');
          ids.add(host.id);
        }
        const stamp = now();
        for (const host of hosts) {
          if (previousOnline.get(host.id) === true && host.online === false) disconnected.set(host.id, stamp);
          if (host.online === true) disconnected.delete(host.id);
          previousOnline.set(host.id, host.online);
        }
        for (const id of previousOnline.keys()) if (!ids.has(id)) { previousOnline.delete(id); disconnected.delete(id); }
        models = hosts; nestCodex = Array.isArray(recentNestCodex) ? recentNestCodex : []; failure = ''; render();
      },
      theme(name, icons) {
        const colors = design.themes[name]; if (!colors) throw new Error('Unknown Bird’s Eye theme.');
        for (const [key, value] of Object.entries(colors)) root.style.setProperty('--bird-' + key, value);
        root.style.setProperty('--bird-transfer-color', name === 'light' ? '#185aa8' : '#9bc6ff');
        root.style.setProperty('--bird-transfer-track', name === 'light' ? '#77879e' : '#718198');
        if (icons) { options.icons = icons; render(); }
      },
      refresh: render,
      error(message) { models = []; nestCodex = []; previousOnline.clear(); disconnected.clear(); failure = message || 'Could not refresh Nest.'; render(); },
      dispose() { disposed = true; if (timer !== null) clearInterval(timer); root.remove(); rows.clear(); },
      element: root
    };
    api.theme(options.theme || 'dark'); return api;
  }
  scope.BirdEyeRows = {mount};
})(typeof window !== 'undefined' ? window : globalThis);

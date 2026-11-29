(function () {
  'use strict';

  const SESSION_KEY = 'bird_web_session_v1';

  const els = {
    userPill: document.getElementById('user-pill'),
    btnLogout: document.getElementById('btn-logout'),
    privacyBanner: document.getElementById('privacy-banner'),
    viewLogin: document.getElementById('view-login'),
    viewDashboard: document.getElementById('view-dashboard'),
    viewSession: document.getElementById('view-session'),
    loginForm: document.getElementById('login-form'),
    inputUsername: document.getElementById('input-username'),
    inputPassword: document.getElementById('input-password'),
    mfaField: document.getElementById('mfa-field'),
    inputTotp: document.getElementById('input-totp'),
    loginError: document.getElementById('login-error'),
    btnSso: document.getElementById('btn-sso'),
    oidcStatus: document.getElementById('oidc-status'),
    selectWidth: document.getElementById('select-width'),
    checkAudio: document.getElementById('check-audio'),
    btnRefresh: document.getElementById('btn-refresh'),
    dashboardError: document.getElementById('dashboard-error'),
    birdseyeHost: document.getElementById('birdseye-host'),
    sessionHostName: document.getElementById('session-host-name'),
    sessionCodecBadge: document.getElementById('session-codec-badge'),
    sessionSyncBadge: document.getElementById('session-sync-badge'),
    sessionLatencyBadge: document.getElementById('session-latency-badge'),
    btnControl: document.getElementById('btn-control'),
    btnAudioToggle: document.getElementById('btn-audio-toggle'),
    btnCodecToggle: document.getElementById('btn-codec-toggle'),
    btnCad: document.getElementById('btn-cad'),
    btnFullscreen: document.getElementById('btn-fullscreen'),
    btnDisconnect: document.getElementById('btn-disconnect'),
    sessionBanner: document.getElementById('session-banner'),
    stageWrap: document.getElementById('stage-wrap'),
    canvas: document.getElementById('desktop-canvas'),
    textSendForm: document.getElementById('text-send-form'),
    inputRemoteText: document.getElementById('input-remote-text')
  };

  let authState = loadAuth();
  let design = null;
  let birdseyeApi = null;
  let refreshTimer = null;
  let profilesCache = [];
  let adminMachinesCache = [];

  let activeSession = null;

  function loadAuth() {
    try {
      const raw = sessionStorage.getItem(SESSION_KEY);
      if (!raw) return null;
      const parsed = JSON.parse(raw);
      return parsed && typeof parsed.token === 'string' ? parsed : null;
    } catch {
      return null;
    }
  }

  function saveAuth(next) {
    authState = next;
    try {
      if (next) sessionStorage.setItem(SESSION_KEY, JSON.stringify(next));
      else sessionStorage.removeItem(SESSION_KEY);
    } catch { }
  }

  async function relayPost(body, token) {
    const headers = { 'Content-Type': 'application/json' };
    if (token) headers.Authorization = 'Bearer ' + token;
    const resp = await fetch('/relay', {
      method: 'POST',
      headers,
      body: JSON.stringify(body),
      cache: 'no-store'
    });
    let json = null;
    try { json = await resp.json(); } catch { }
    return { status: resp.status, ok: resp.ok, json };
  }

  function showError(node, message) {
    if (!message) {
      node.hidden = true;
      node.textContent = '';
    } else {
      node.hidden = false;
      node.textContent = message;
    }
  }

  function setScreen(screen) {
    els.viewLogin.hidden = screen !== 'login';
    els.viewDashboard.hidden = screen !== 'dashboard';
    els.viewSession.hidden = screen !== 'session';
    const signedIn = !!authState?.token;
    els.userPill.hidden = !signedIn;
    els.btnLogout.hidden = !signedIn;
    if (signedIn) els.userPill.textContent = authState.username + ' (' + (authState.role || 'User') + ')';
  }

  async function loadDesignAndAuthMethods() {
    try {
      const d = await fetch('/relay/web/birdseye.json', { cache: 'no-cache' });
      if (d.ok) design = await d.json();
    } catch { }

    try {
      const { ok, json } = await relayPost({ op: 'auth-methods' });
      const am = json?.authMethods;
      if (ok && am?.oidcEnabled) {
        els.btnSso.hidden = false;
        els.btnSso.textContent = am.oidcProviderName
          ? 'Sign in with ' + am.oidcProviderName
          : 'Sign in with SSO';
      }
    } catch { }
  }

  async function handleLoginSubmit(ev) {
    ev.preventDefault();
    showError(els.loginError, '');
    const username = els.inputUsername.value.trim();
    const password = els.inputPassword.value;
    const totpCode = els.inputTotp.value.trim() || null;

    const { status, ok, json } = await relayPost({ op: 'login', username, password, totpCode });
    if (json?.mfaRequired) {
      els.mfaField.hidden = false;
      els.inputTotp.focus();
      showError(els.loginError, json.error || 'Enter your 6-digit authenticator code or recovery code.');
      return;
    }
    if (!ok || !json?.login?.token) {
      showError(els.loginError, json?.error || ('Sign-in failed (' + status + ').'));
      return;
    }
    if (json.login.mustChange) {
      showError(els.loginError, 'Password rotation is required in the native BiRD client before using Web Viewer.');
      return;
    }
    saveAuth({ token: json.login.token, username: json.login.username, role: json.login.role });
    els.inputPassword.value = '';
    els.inputTotp.value = '';
    els.mfaField.hidden = true;
    await openDashboard();
  }

  async function handleSsoClick() {
    showError(els.loginError, '');
    els.oidcStatus.hidden = false;
    els.oidcStatus.textContent = 'Starting Single Sign-On…';
    const { ok, json } = await relayPost({ op: 'oidc-login-start' });
    const link = json?.oidcLink;
    if (!ok || !link?.authorizeUrl || !link?.id || !link?.secret) {
      els.oidcStatus.hidden = true;
      showError(els.loginError, json?.error || 'Single Sign-On could not be started.');
      return;
    }
    window.open(link.authorizeUrl, '_blank', 'noopener,noreferrer');
    els.oidcStatus.textContent = 'Complete authentication in the opened SSO tab…';

    const deadline = Date.now() + 180000;
    while (Date.now() < deadline && !authState?.token) {
      await new Promise(r => setTimeout(r, 1500));
      const claim = await relayPost({ op: 'oidc-login-claim', oidcLink: { id: link.id, secret: link.secret } });
      if (claim.ok && claim.json?.login?.token) {
        saveAuth({ token: claim.json.login.token, username: claim.json.login.username, role: claim.json.login.role });
        els.oidcStatus.hidden = true;
        await openDashboard();
        return;
      }
      if (!claim.ok) {
        els.oidcStatus.hidden = true;
        showError(els.loginError, claim.json?.error || 'Single Sign-On failed.');
        return;
      }
    }
    els.oidcStatus.hidden = true;
    showError(els.loginError, 'Single Sign-On timed out.');
  }

  async function openDashboard() {
    setScreen('dashboard');
    if (design && !birdseyeApi && window.BirdEyeRows?.mount) {
      birdseyeApi = window.BirdEyeRows.mount(els.birdseyeHost, {
        design,
        theme: 'dark',
        showRecentActivity: true,
        showCodexHeader: false,
        onOpen: host => connectToMachine(host)
      });
    }
    await refreshDashboard();
    if (refreshTimer) clearInterval(refreshTimer);
    refreshTimer = setInterval(() => {
      if (!els.viewDashboard.hidden && authState?.token) refreshDashboard();
    }, 5000);
  }

  async function refreshDashboard() {
    if (!authState?.token) return;
    showError(els.dashboardError, '');
    const listRes = await relayPost({ op: 'list' }, authState.token);
    if (listRes.status === 401) {
      saveAuth(null);
      setScreen('login');
      return;
    }
    if (!listRes.ok) {
      showError(els.dashboardError, listRes.json?.error || 'Could not load machines.');
      return;
    }
    profilesCache = Array.isArray(listRes.json?.profiles) ? listRes.json.profiles : [];
    const nowMono = performance.now();
    const rowModels = [];
    const seenHosts = new Set();

    for (const p of profilesCache) {
      const hostId = p.endpoint?.cloud?.[0]?.hostId || p.id;
      seenHosts.add(hostId);
      rowModels.push({
        id: 'profile:' + p.id,
        profileId: p.id,
        hostId,
        name: p.name,
        online: p.online,
        hostVersion: p.hostVersion,
        hostBuild: p.hostBuild,
        lastCheckIn: p.lastCheckIn,
        allowed: true,
        reviewRequired: false,
        presence: (p.controller || p.viewers || p.activity)
          ? { receivedAt: nowMono, controller: p.controller, viewers: p.viewers, activity: p.activity }
          : null,
        recentTriggers: p.recentTriggers || [],
        recentCodexTriggers: p.recentCodexTriggers || []
      });
    }

    if (authState.role === 'Admin') {
      const adminRes = await relayPost({ op: 'admin-machines' }, authState.token);
      if (adminRes.ok && Array.isArray(adminRes.json?.inventory)) {
        adminMachinesCache = adminRes.json.inventory;
        for (const m of adminMachinesCache) {
          if (seenHosts.has(m.id)) continue;
          rowModels.push({
            id: 'host:' + m.id,
            profileId: null,
            hostId: m.id,
            name: m.name + ' (Admin)',
            online: m.online,
            hostVersion: m.hostVersion,
            hostBuild: m.hostBuild,
            lastCheckIn: m.lastCheckIn,
            allowed: m.allowed !== false,
            reviewRequired: !!m.reviewRequired,
            presence: (m.controller || m.viewers || m.activity)
              ? { receivedAt: nowMono, controller: m.controller, viewers: m.viewers, activity: m.activity }
              : null,
            recentTriggers: m.recentTriggers || [],
            recentCodexTriggers: m.recentCodexTriggers || []
          });
        }
      }
    }

    if (birdseyeApi) birdseyeApi.update(rowModels);
  }

  class AvSyncClock {
    constructor(playoutDelayMs) {
      this.playoutDelayMs = playoutDelayMs || 400;
      this.hostOffsetUs = null;
    }
    observeServerSync(hostUs) {
      const nowUs = performance.now() * 1000;
      const sample = hostUs - nowUs;
      if (this.hostOffsetUs === null) this.hostOffsetUs = sample;
      else this.hostOffsetUs = this.hostOffsetUs * 0.8 + sample * 0.2;
    }
    targetMs(hostTsUs) {
      if (this.hostOffsetUs === null) {
        this.hostOffsetUs = hostTsUs - performance.now() * 1000;
      }
      return (hostTsUs - this.hostOffsetUs) / 1000 + this.playoutDelayMs;
    }
  }

  function aacAudioSpecificConfig(sampleRate) {
    // Audio Object Type = 2 (AAC-LC), Stereo = 2
    // freqIdx: 48000 -> 3 (0x11 0x90), 44100 -> 4 (0x12 0x10)
    return sampleRate === 44100
      ? new Uint8Array([0x12, 0x10])
      : new Uint8Array([0x11, 0x90]);
  }

  function connectToMachine(machine) {
    disconnectSession();
    if (!authState?.token) return;

    const width = Number(els.selectWidth.value) || 1280;
    const wantAudio = !!els.checkAudio.checked;
    const hasWebCodecs = typeof window.VideoDecoder === 'function' && typeof window.EncodedVideoChunk === 'function';
    const initialCodec = hasWebCodecs ? 'h264' : 'jpeg';

    setScreen('session');
    els.sessionHostName.textContent = machine.name || machine.hostId;
    els.sessionCodecBadge.textContent = 'Connecting (' + initialCodec.toUpperCase() + ')…';
    els.sessionSyncBadge.textContent = 'Sync: 400 ms';
    els.sessionLatencyBadge.textContent = 'RTT: --';
    showError(els.sessionBanner, '');

    const proto = location.protocol === 'https:' ? 'wss:' : 'ws:';
    const ws = new WebSocket(proto + '//' + location.host + '/relay/web/session');
    ws.binaryType = 'arraybuffer';

    const state = {
      ws,
      disposed: false,
      codec: initialCodec,
      audioEnabled: wantAudio,
      display: { x: 0, y: 0, width: 1280, height: 720 },
      videoFormat: null,
      clock: new AvSyncClock(400),
      videoDecoder: null,
      videoQueue: [],
      audioDecoder: null,
      audioCtx: null,
      nextAudioTime: 0,
      hasControl: false,
      dragging: false,
      lastMoveSent: 0,
      pingTimer: null,
      rafId: 0
    };
    activeSession = state;

    const ctx = els.canvas.getContext('2d');

    function sendCmd(obj) {
      if (state.disposed || ws.readyState !== WebSocket.OPEN) return;
      ws.send(JSON.stringify(obj));
    }

    function clearVideoQueue() {
      while (state.videoQueue.length) {
        const item = state.videoQueue.shift();
        try { item.frame.close(); } catch { }
      }
    }

    function ensureVideoDecoder() {
      if (state.videoDecoder || typeof window.VideoDecoder !== 'function') return;
      state.videoDecoder = new VideoDecoder({
        output: frame => {
          if (state.disposed) { try { frame.close(); } catch { } return; }
          const targetMs = state.clock.targetMs(frame.timestamp);
          while (state.videoQueue.length >= 32) {
            const dropped = state.videoQueue.shift();
            try { dropped.frame.close(); } catch { }
          }
          state.videoQueue.push({ frame, targetMs });
        },
        error: () => {
          try { state.videoDecoder?.close(); } catch { }
          state.videoDecoder = null;
          clearVideoQueue();
          if (state.codec === 'h264') {
            state.codec = 'jpeg';
            els.sessionCodecBadge.textContent = 'JPEG fallback';
            sendCmd({ op: 'switch-codec', codec: 'jpeg', width });
          }
        }
      });
      state.videoDecoder.configure({
        codec: 'avc1.42E028',
        optimizeForLatency: true,
        hardwareAcceleration: 'prefer-hardware'
      });
    }

    function ensureAudioDecoder(sampleRate) {
      if (typeof window.AudioDecoder !== 'function') return;
      if (!state.audioCtx) {
        const AudioCtx = window.AudioContext || window.webkitAudioContext;
        if (AudioCtx) state.audioCtx = new AudioCtx({ sampleRate });
      }
      if (state.audioCtx?.state === 'suspended') {
        state.audioCtx.resume().catch(() => { });
      }
      if (state.audioDecoder) {
        try { state.audioDecoder.close(); } catch { }
        state.audioDecoder = null;
      }
      state.audioDecoder = new AudioDecoder({
        output: audioData => {
          try {
            if (state.disposed || !state.audioCtx || !state.audioEnabled) return;
            const frames = audioData.numberOfFrames;
            const channels = audioData.numberOfChannels || 2;
            const buf = state.audioCtx.createBuffer(channels, frames, audioData.sampleRate);
            const interleaved = new Float32Array(frames * channels);
            const isPlanar = String(audioData.format || '').includes('planar');
            if (isPlanar) {
              const plane = new Float32Array(frames);
              for (let ch = 0; ch < channels; ch++) {
                audioData.copyTo(plane, { planeIndex: ch, format: 'f32-planar' });
                buf.copyToChannel(plane, ch);
              }
            } else {
              audioData.copyTo(interleaved, { planeIndex: 0, format: 'f32' });
              for (let ch = 0; ch < channels; ch++) {
                const chData = buf.getChannelData(ch);
                for (let i = 0; i < frames; i++) chData[i] = interleaved[i * channels + ch];
              }
            }
            const src = state.audioCtx.createBufferSource();
            src.buffer = buf;
            src.connect(state.audioCtx.destination);
            const targetMs = state.clock.targetMs(audioData.timestamp);
            const deltaSec = (targetMs - performance.now()) / 1000;
            const desiredAt = state.audioCtx.currentTime + Math.max(0.01, deltaSec);
            if (!state.nextAudioTime || Math.abs(state.nextAudioTime - desiredAt) > 0.045) {
              state.nextAudioTime = desiredAt;
            }
            src.start(state.nextAudioTime);
            state.nextAudioTime += frames / audioData.sampleRate;
          } finally {
            try { audioData.close(); } catch { }
          }
        },
        error: () => { }
      });
      state.audioDecoder.configure({
        codec: 'mp4a.40.2',
        sampleRate,
        numberOfChannels: 2,
        description: aacAudioSpecificConfig(sampleRate)
      });
    }

    function renderLoop() {
      if (state.disposed) return;
      const nowMs = performance.now();
      let ready = null;
      while (state.videoQueue.length && state.videoQueue[0].targetMs <= nowMs) {
        if (ready) {
          try { ready.frame.close(); } catch { }
        }
        ready = state.videoQueue.shift();
      }
      if (ready && ctx) {
        try {
          const w = ready.frame.displayWidth || ready.frame.codedWidth;
          const h = ready.frame.displayHeight || ready.frame.codedHeight;
          if (w && h && (els.canvas.width !== w || els.canvas.height !== h)) {
            els.canvas.width = w;
            els.canvas.height = h;
          }
          ctx.drawImage(ready.frame, 0, 0, els.canvas.width, els.canvas.height);
        } finally {
          try { ready.frame.close(); } catch { }
        }
      }
      state.rafId = requestAnimationFrame(renderLoop);
    }
    state.rafId = requestAnimationFrame(renderLoop);

    function mapCoords(clientX, clientY) {
      const rect = els.canvas.getBoundingClientRect();
      const fmt = state.videoFormat || state.display;
      const srcW = fmt.sourceWidth || fmt.width || 1280;
      const srcH = fmt.sourceHeight || fmt.height || 720;
      const orgX = fmt.originX || fmt.x || 0;
      const orgY = fmt.originY || fmt.y || 0;
      const relX = rect.width > 0 ? (clientX - rect.left) / rect.width : 0;
      const relY = rect.height > 0 ? (clientY - rect.top) / rect.height : 0;
      return {
        x: Math.round(orgX + Math.min(1, Math.max(0, relX)) * srcW),
        y: Math.round(orgY + Math.min(1, Math.max(0, relY)) * srcH)
      };
    }

    function buttonName(btn) {
      return btn === 2 ? 'right' : btn === 1 ? 'middle' : 'left';
    }

    function collectMods(ev) {
      const mods = [];
      if (ev.ctrlKey) mods.push('ctrl');
      if (ev.altKey) mods.push('alt');
      if (ev.shiftKey) mods.push('shift');
      if (ev.metaKey) mods.push('win');
      return mods.length ? mods : null;
    }

    const onPointerDown = ev => {
      els.canvas.focus();
      const pt = mapCoords(ev.clientX, ev.clientY);
      const button = buttonName(ev.button);
      if (button === 'left') {
        state.dragging = true;
        sendCmd({ op: 'drag-start', x: pt.x, y: pt.y, button });
      } else {
        sendCmd({ op: 'click', x: pt.x, y: pt.y, button });
      }
    };
    const onPointerMove = ev => {
      const now = performance.now();
      if (now - state.lastMoveSent < 22) return;
      state.lastMoveSent = now;
      const pt = mapCoords(ev.clientX, ev.clientY);
      sendCmd({ op: state.dragging ? 'drag-move' : 'move', x: pt.x, y: pt.y, button: 'left' });
    };
    const onPointerUp = ev => {
      const pt = mapCoords(ev.clientX, ev.clientY);
      if (state.dragging && ev.button === 0) {
        state.dragging = false;
        sendCmd({ op: 'drag-end', x: pt.x, y: pt.y, button: 'left' });
      }
    };
    const onWheel = ev => {
      ev.preventDefault();
      const pt = mapCoords(ev.clientX, ev.clientY);
      sendCmd({ op: 'scroll', x: pt.x, y: pt.y, delta: Math.round(-ev.deltaY) });
    };
    const onContextMenu = ev => ev.preventDefault();
    const onKeyDown = ev => {
      if (document.activeElement === els.inputRemoteText) return;
      ev.preventDefault();
      const modifiers = collectMods(ev);
      if (ev.key.length === 1 && !modifiers?.some(m => m === 'ctrl' || m === 'alt' || m === 'win')) {
        sendCmd({ op: 'text', text: ev.key });
      } else {
        sendCmd({ op: 'key', text: ev.key, modifiers });
      }
    };

    els.canvas.addEventListener('pointerdown', onPointerDown);
    els.canvas.addEventListener('pointermove', onPointerMove);
    els.canvas.addEventListener('pointerup', onPointerUp);
    els.canvas.addEventListener('wheel', onWheel, { passive: false });
    els.canvas.addEventListener('contextmenu', onContextMenu);
    els.canvas.addEventListener('keydown', onKeyDown);

    state.cleanupEvents = () => {
      els.canvas.removeEventListener('pointerdown', onPointerDown);
      els.canvas.removeEventListener('pointermove', onPointerMove);
      els.canvas.removeEventListener('pointerup', onPointerUp);
      els.canvas.removeEventListener('wheel', onWheel);
      els.canvas.removeEventListener('contextmenu', onContextMenu);
      els.canvas.removeEventListener('keydown', onKeyDown);
    };

    ws.onopen = () => {
      ws.send(JSON.stringify({
        op: 'web-auth',
        token: authState.token,
        profileId: machine.profileId,
        hostId: machine.hostId,
        width,
        audio: wantAudio,
        codec: initialCodec
      }));
      state.pingTimer = setInterval(() => sendCmd({ op: 'ping', ts: Date.now() }), 5000);
    };

    ws.onmessage = async ev => {
      if (state.disposed) return;
      if (typeof ev.data === 'string') {
        let msg = null;
        try { msg = JSON.parse(ev.data); } catch { return; }
        if (msg.type === 'error') {
          showError(els.sessionBanner, msg.message || 'Session error.');
          return;
        }
        if (msg.type === 'ready') {
          if (msg.display) state.display = msg.display;
          els.sessionHostName.textContent = msg.hostName || msg.hostId;
          if (msg.privacyNotice) els.privacyBanner.textContent = msg.privacyNotice;
          state.clock.playoutDelayMs = msg.playoutDelayMs || 400;
          els.sessionSyncBadge.textContent = 'Sync: ' + state.clock.playoutDelayMs + ' ms';
          els.btnAudioToggle.disabled = !msg.supportsAudio;
          els.btnAudioToggle.textContent = state.audioEnabled && msg.supportsAudio ? 'Audio: On' : 'Audio: Off';
          return;
        }
        if (msg.type === 'video-format') {
          state.videoFormat = msg;
          state.codec = msg.codec;
          els.sessionCodecBadge.textContent = msg.codec === 'h264'
            ? 'H.264 ' + msg.width + 'x' + msg.height
            : 'JPEG ' + msg.width + 'x' + msg.height;
          if (msg.codec === 'h264') ensureVideoDecoder();
          return;
        }
        if (msg.type === 'audio-format') {
          ensureAudioDecoder(msg.sampleRate || 48000);
          return;
        }
        if (msg.type === 'clock-sync') {
          state.clock.observeServerSync(msg.hostUs);
          return;
        }
        if (msg.type === 'pong' && msg.ts) {
          const rtt = Math.max(0, Date.now() - Number(msg.ts));
          els.sessionLatencyBadge.textContent = 'RTT: ' + rtt + ' ms';
          return;
        }
        if (msg.type === 'control' && msg.data) {
          state.hasControl = !!msg.data.granted || !!msg.data.controlling;
          els.btnControl.textContent = state.hasControl ? 'Release Control' : 'Claim Control';
        }
        return;
      }

      if (ev.data instanceof ArrayBuffer && ev.data.byteLength > 13) {
        const view = new DataView(ev.data);
        const kind = view.getUint8(0);
        const timestampUs = Number(view.getBigInt64(1, false));
        const flags = view.getUint32(9, false);
        const payload = new Uint8Array(ev.data, 13);

        if (kind === 0x01) {
          ensureVideoDecoder();
          if (state.videoDecoder && state.videoDecoder.state === 'configured') {
            try {
              state.videoDecoder.decode(new EncodedVideoChunk({
                type: (flags & 1) !== 0 ? 'key' : 'delta',
                timestamp: timestampUs,
                data: payload
              }));
            } catch {
              state.codec = 'jpeg';
              sendCmd({ op: 'switch-codec', codec: 'jpeg', width });
            }
          }
        } else if (kind === 0x02) {
          if (!state.audioDecoder) ensureAudioDecoder(flags || 48000);
          if (state.audioDecoder && state.audioDecoder.state === 'configured' && typeof window.EncodedAudioChunk === 'function') {
            try {
              state.audioDecoder.decode(new EncodedAudioChunk({
                type: 'key',
                timestamp: timestampUs,
                data: payload
              }));
            } catch { }
          }
        } else if (kind === 0x03) {
          try {
            const blob = new Blob([payload], { type: 'image/jpeg' });
            const bmp = await createImageBitmap(blob);
            if (!state.disposed && ctx) {
              if (bmp.width && bmp.height && (els.canvas.width !== bmp.width || els.canvas.height !== bmp.height)) {
                els.canvas.width = bmp.width;
                els.canvas.height = bmp.height;
              }
              ctx.drawImage(bmp, 0, 0);
            }
            bmp.close();
          } catch { }
        }
      }
    };

    ws.onclose = () => {
      if (!state.disposed) {
        showError(els.sessionBanner, 'Web Viewer session closed.');
      }
    };
  }

  function disconnectSession() {
    if (!activeSession) return;
    const s = activeSession;
    activeSession = null;
    s.disposed = true;
    if (s.pingTimer) clearInterval(s.pingTimer);
    if (s.rafId) cancelAnimationFrame(s.rafId);
    s.cleanupEvents?.();
    while (s.videoQueue.length) {
      const item = s.videoQueue.shift();
      try { item.frame.close(); } catch { }
    }
    try { s.videoDecoder?.close(); } catch { }
    try { s.audioDecoder?.close(); } catch { }
    try { s.audioCtx?.close(); } catch { }
    try { s.ws.close(); } catch { }
  }

  els.loginForm.addEventListener('submit', handleLoginSubmit);
  els.btnSso.addEventListener('click', handleSsoClick);
  els.btnRefresh.addEventListener('click', () => refreshDashboard());
  els.btnLogout.addEventListener('click', async () => {
    disconnectSession();
    if (authState?.token) await relayPost({ op: 'logout' }, authState.token).catch(() => { });
    saveAuth(null);
    setScreen('login');
  });
  els.btnDisconnect.addEventListener('click', () => {
    disconnectSession();
    openDashboard();
  });
  els.btnControl.addEventListener('click', () => {
    if (!activeSession) return;
    activeSession.ws.send(JSON.stringify({ op: activeSession.hasControl ? 'control-release' : 'control-claim' }));
  });
  els.btnAudioToggle.addEventListener('click', () => {
    if (!activeSession) return;
    activeSession.audioEnabled = !activeSession.audioEnabled;
    els.btnAudioToggle.textContent = activeSession.audioEnabled ? 'Audio: On' : 'Audio: Off';
    activeSession.ws.send(JSON.stringify({ op: 'audio-toggle', enabled: activeSession.audioEnabled }));
  });
  els.btnCodecToggle.addEventListener('click', () => {
    if (!activeSession) return;
    const next = activeSession.codec === 'h264' ? 'jpeg' : 'h264';
    activeSession.codec = next;
    activeSession.ws.send(JSON.stringify({ op: 'switch-codec', codec: next, width: Number(els.selectWidth.value) || 1280 }));
  });
  els.btnCad.addEventListener('click', () => {
    if (!activeSession) return;
    activeSession.ws.send(JSON.stringify({ op: 'secure-attention' }));
  });
  els.btnFullscreen.addEventListener('click', () => {
    if (document.fullscreenElement) document.exitFullscreen().catch(() => { });
    else els.stageWrap.requestFullscreen?.().catch(() => { });
  });
  els.textSendForm.addEventListener('submit', ev => {
    ev.preventDefault();
    if (!activeSession) return;
    const text = els.inputRemoteText.value;
    if (!text) return;
    activeSession.ws.send(JSON.stringify({ op: 'text', text }));
    els.inputRemoteText.value = '';
  });

  (async function boot() {
    await loadDesignAndAuthMethods();
    if (authState?.token) await openDashboard();
    else setScreen('login');
  })();
})();

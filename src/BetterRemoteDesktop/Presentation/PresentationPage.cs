using System.Net;

namespace BetterRemoteDesktop.Presentation;

// Self-contained, zero-dependency HTML5 View-Only browser client using Media Source Extensions (MSE)
// over plain LAN HTTP + WebSocket (no self-signed certificate prompts required on LAN).
internal static class PresentationPage
{
    internal static string Render(string hostName, string token, bool requirePin, bool authenticated)
    {
        string safeHost = WebUtility.HtmlEncode(hostName);
        string safeToken = WebUtility.HtmlEncode(token);
        string needPinJs = (requirePin && !authenticated) ? "true" : "false";

        return $$"""
<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1,viewport-fit=cover">
<title>{{safeHost}} · BiRD Presentation</title>
<style>
  :root {
    --bg: #08111b;
    --panel: rgba(12, 24, 38, 0.88);
    --border: rgba(130, 178, 224, 0.22);
    --text: #edf4fc;
    --muted: #93afc9;
    --accent: #38bdf8;
    --live: #22c55e;
    --warn: #f59e0b;
    --err: #ef4444;
  }
  * { box-sizing: border-box; }
  html, body {
    margin: 0; padding: 0; width: 100%; height: 100%;
    background: var(--bg); color: var(--text);
    font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, sans-serif;
    overflow: hidden; user-select: none;
  }
  #stage {
    position: relative; width: 100%; height: 100%;
    display: flex; align-items: center; justify-content: center;
    background: radial-gradient(circle at 50% 45%, #0e1e30 0%, #060d15 100%);
  }
  video {
    width: 100%; height: 100%; object-fit: contain;
    background: #000; display: block;
  }
  video.fill { object-fit: cover; }
  .hud {
    position: fixed; left: 0; right: 0; z-index: 20;
    transition: opacity .28s ease, transform .28s ease;
  }
  .hud.hidden { opacity: 0; pointer-events: none; }
  #topbar {
    top: 0; padding: 14px 18px;
    display: flex; align-items: center; justify-content: space-between; gap: 12px;
    background: linear-gradient(180deg, rgba(6,13,21,.78) 0%, rgba(6,13,21,0) 100%);
  }
  #topbar.hidden { transform: translateY(-8px); }
  .brand {
    display: flex; align-items: center; gap: 10px;
    background: var(--panel); border: 1px solid var(--border);
    padding: 7px 13px; border-radius: 999px; backdrop-filter: blur(10px);
    font-size: 13px; font-weight: 600;
  }
  .dot {
    width: 8px; height: 8px; border-radius: 50%;
    background: var(--warn); box-shadow: 0 0 8px var(--warn);
  }
  .dot.live { background: var(--live); box-shadow: 0 0 8px var(--live); }
  .dot.ended { background: var(--err); box-shadow: 0 0 8px var(--err); }
  .pill {
    display: inline-flex; align-items: center; gap: 6px;
    padding: 5px 11px; border-radius: 999px; font-size: 12px; font-weight: 600;
    background: var(--panel); border: 1px solid var(--border); color: var(--muted);
    backdrop-filter: blur(10px);
  }
  .pill.viewonly { color: #bae6fd; border-color: rgba(56,189,248,.35); }
  #controls {
    bottom: 18px; display: flex; justify-content: center; padding: 0 16px;
  }
  #controls.hidden { transform: translateY(10px); }
  .bar {
    display: flex; align-items: center; gap: 10px; flex-wrap: wrap;
    background: var(--panel); border: 1px solid var(--border);
    border-radius: 14px; padding: 8px 12px; backdrop-filter: blur(12px);
    box-shadow: 0 12px 32px rgba(0,0,0,.45);
  }
  button {
    appearance: none; border: 1px solid var(--border);
    background: rgba(255,255,255,.06); color: var(--text);
    padding: 7px 13px; border-radius: 9px; font-size: 13px; font-weight: 600;
    cursor: pointer; transition: background .15s, border-color .15s;
  }
  button:hover { background: rgba(56,189,248,.18); border-color: rgba(56,189,248,.5); }
  button.primary { background: #0284c7; border-color: #38bdf8; color: #fff; }
  button.primary:hover { background: #0369a1; }
  input[type=range] { width: 88px; accent-color: var(--accent); cursor: pointer; }
  .overlay {
    position: fixed; inset: 0; z-index: 30;
    display: flex; align-items: center; justify-content: center; padding: 20px;
    background: rgba(6, 13, 21, 0.86); backdrop-filter: blur(10px);
  }
  .overlay.hidden { display: none; }
  .card {
    width: 100%; max-width: 380px; text-align: center;
    background: #0d1b2a; border: 1px solid var(--border); border-radius: 16px;
    padding: 28px 24px; box-shadow: 0 20px 60px rgba(0,0,0,.55);
  }
  .card h1 { margin: 0 0 6px; font-size: 20px; }
  .card p { margin: 0 0 18px; color: var(--muted); font-size: 14px; line-height: 1.45; }
  .pin-input {
    width: 180px; text-align: center; letter-spacing: 10px; font-size: 28px; font-weight: 700;
    padding: 10px 12px 10px 22px; border-radius: 10px;
    border: 1px solid var(--border); background: #07101a; color: var(--text);
    outline: none; margin-bottom: 14px;
  }
  .pin-input:focus { border-color: var(--accent); }
  .err { color: #fca5a5; font-size: 13px; min-height: 18px; margin-bottom: 10px; }
  #meta { font-size: 12px; color: var(--muted); padding: 0 4px; }
</style>
</head>
<body>
<div id="stage">
  <video id="video" autoplay muted playsinline></video>
  <audio id="audioEl" autoplay playsinline style="display:none"></audio>
</div>

<div id="topbar" class="hud">
  <div class="brand">
    <span id="dot" class="dot"></span>
    <span>{{safeHost}}</span>
    <span id="statusText" style="color:var(--muted);font-weight:500;">Connecting…</span>
  </div>
  <div class="pill viewonly">&#128274; View Only</div>
</div>

<div id="controls" class="hud">
  <div class="bar">
    <button id="audioBtn" type="button">Unmute Audio</button>
    <input id="vol" type="range" min="0" max="1" step="0.05" value="1" title="Volume">
    <button id="fitBtn" type="button">Fit</button>
    <button id="fsBtn" type="button">Fullscreen</button>
    <span id="meta">Waiting for video…</span>
  </div>
</div>

<div id="pinOverlay" class="overlay hidden">
  <form id="pinForm" class="card" autocomplete="off">
    <h1>Presentation PIN</h1>
    <p>Enter the 4-digit PIN shown on <strong>{{safeHost}}</strong> to view this presentation.</p>
    <input id="pinInput" class="pin-input" type="password" inputmode="numeric" pattern="[0-9]{4}" maxlength="4" placeholder="••••" required autofocus>
    <div id="pinErr" class="err"></div>
    <button class="primary" type="submit" style="width:100%;padding:10px;">Join Presentation</button>
  </form>
</div>

<div id="stateOverlay" class="overlay hidden">
  <div class="card">
    <h1 id="stateTitle">Connecting…</h1>
    <p id="stateBody">Waiting for the presentation stream from {{safeHost}}.</p>
    <button id="retryBtn" class="primary hidden" type="button" style="width:100%;padding:10px;">Reconnect</button>
  </div>
</div>

<script>
(() => {
  const TOKEN = "{{safeToken}}";
  let needPin = {{needPinJs}};

  const video = document.getElementById('video');
  const audioEl = document.getElementById('audioEl');
  const dot = document.getElementById('dot');
  const statusText = document.getElementById('statusText');
  const meta = document.getElementById('meta');
  const audioBtn = document.getElementById('audioBtn');
  const vol = document.getElementById('vol');
  const fitBtn = document.getElementById('fitBtn');
  const fsBtn = document.getElementById('fsBtn');
  const topbar = document.getElementById('topbar');
  const controls = document.getElementById('controls');
  const pinOverlay = document.getElementById('pinOverlay');
  const pinForm = document.getElementById('pinForm');
  const pinInput = document.getElementById('pinInput');
  const pinErr = document.getElementById('pinErr');
  const stateOverlay = document.getElementById('stateOverlay');
  const stateTitle = document.getElementById('stateTitle');
  const stateBody = document.getElementById('stateBody');
  const retryBtn = document.getElementById('retryBtn');

  let ws = null;
  let mediaSource = null;
  let audioMediaSource = null;
  let videoSb = null;
  let audioSb = null;
  let videoMime = '';
  let audioMime = 'audio/mp4; codecs="mp4a.40.2"';
  let videoQueue = [];
  let audioQueue = [];
  let pendingVideoInit = null;
  let pendingAudioInit = null;
  let audioInitReceived = false;
  let audioWanted = false;
  let audioAvailable = true;
  let endedByHost = false;
  let reconnectTimer = null;
  let hudTimer = null;
  let lastTrimAt = 0;

  function showHud() {
    topbar.classList.remove('hidden');
    controls.classList.remove('hidden');
    clearTimeout(hudTimer);
    hudTimer = setTimeout(() => {
      if (!endedByHost && stateOverlay.classList.contains('hidden') && pinOverlay.classList.contains('hidden')) {
        topbar.classList.add('hidden');
        controls.classList.add('hidden');
      }
    }, 3200);
  }
  ['mousemove','mousedown','touchstart','keydown'].forEach(ev => window.addEventListener(ev, showHud, { passive: true }));
  showHud();

  function setStatus(state, text) {
    statusText.textContent = text;
    dot.className = 'dot' + (state === 'live' ? ' live' : state === 'ended' ? ' ended' : '');
  }

  function showOverlay(title, body, showRetry) {
    stateTitle.textContent = title;
    stateBody.textContent = body;
    retryBtn.classList.toggle('hidden', !showRetry);
    stateOverlay.classList.remove('hidden');
    showHud();
  }

  function hideOverlay() {
    stateOverlay.classList.add('hidden');
  }

  function resetMedia() {
    videoQueue = [];
    videoSb = null;
    videoMime = '';
    if (mediaSource) {
      try { if (mediaSource.readyState === 'open') mediaSource.endOfStream(); } catch {}
    }
    mediaSource = new MediaSource();
    const ms = mediaSource;
    ms.addEventListener('sourceopen', () => {
      if (ms !== mediaSource) return;
      if (pendingVideoInit) {
        const p = pendingVideoInit;
        if (ensureVideoBuffer(p.codec)) {
          videoQueue.unshift(p.init);
          flushQueue(videoSb, videoQueue, mediaSource);
        }
      }
    });
    video.src = URL.createObjectURL(ms);
  }

  function stopAudioMedia() {
    audioQueue = [];
    pendingAudioInit = null;
    audioInitReceived = false;
    audioSb = null;
    if (audioMediaSource) {
      try { if (audioMediaSource.readyState === 'open') audioMediaSource.endOfStream(); } catch {}
      audioMediaSource = null;
    }
    try { audioEl.pause(); audioEl.removeAttribute('src'); audioEl.load(); } catch {}
  }

  function startAudioMedia() {
    stopAudioMedia();
    if (!window.MediaSource || !MediaSource.isTypeSupported(audioMime)) return;
    audioMediaSource = new MediaSource();
    const ams = audioMediaSource;
    ams.addEventListener('sourceopen', () => {
      if (ams !== audioMediaSource) return;
      if (ensureAudioBuffer() && pendingAudioInit) {
        audioQueue.unshift(pendingAudioInit);
        flushQueue(audioSb, audioQueue, audioMediaSource);
      }
    });
    audioEl.muted = false;
    audioEl.volume = parseFloat(vol.value);
    audioEl.src = URL.createObjectURL(ams);
    audioEl.play().catch(() => {});
  }

  function flushQueue(sb, queue, ms) {
    if (!sb || sb.updating || queue.length === 0) return;
    if (!ms || ms.readyState !== 'open') return;
    let chunk;
    if (queue.length === 1) {
      chunk = queue.shift();
    } else {
      const batch = queue.splice(0, Math.min(queue.length, 16));
      let total = 0;
      for (let i = 0; i < batch.length; i++) total += batch[i].byteLength;
      chunk = new Uint8Array(total);
      let off = 0;
      for (let i = 0; i < batch.length; i++) { chunk.set(batch[i], off); off += batch[i].byteLength; }
    }
    try {
      sb.appendBuffer(chunk);
    } catch (e) {
      if (e && e.name === 'QuotaExceededError') {
        try {
          if (sb.buffered.length > 0) {
            const end = sb.buffered.end(sb.buffered.length - 1);
            sb.remove(0, Math.max(0, end - 5.0));
          }
        } catch {}
        queue.unshift(chunk);
      } else {
        queue.length = 0;
      }
    }
  }

  function trimAndChaseLive() {
    const now = performance.now();
    const doTrim = (now - lastTrimAt > 4000);
    if (doTrim) lastTrimAt = now;

    if (video.buffered.length > 0) {
      const idx = video.buffered.length - 1;
      const start = video.buffered.start(idx);
      const end = video.buffered.end(idx);
      const lag = end - video.currentTime;
      if (video.currentTime < start || lag > 1.8) {
        try {
          video.playbackRate = 1.0;
          video.currentTime = Math.max(start, end - 0.15);
        } catch {}
      } else if (lag > 0.38) {
        const rate = lag > 0.85 ? 1.15 : 1.06;
        if (video.playbackRate !== rate) video.playbackRate = rate;
      } else if (lag < 0.20 && video.playbackRate !== 1.0) {
        video.playbackRate = 1.0;
      }
      if (video.paused && !endedByHost) {
        video.play().catch(() => {});
      }
      if (doTrim) {
        const cut = video.currentTime - 5.0;
        if (cut > 0 && videoSb && !videoSb.updating && videoSb.buffered.length > 0 && videoSb.buffered.start(0) < cut) {
          try { videoSb.remove(0, cut); } catch {}
        }
      }
    }

    if (audioWanted && !endedByHost && audioEl.buffered.length > 0) {
      const aIdx = audioEl.buffered.length - 1;
      const aStart = audioEl.buffered.start(aIdx);
      const aEnd = audioEl.buffered.end(aIdx);
      const aLag = aEnd - audioEl.currentTime;
      const vTime = video.currentTime;
      if (audioEl.playbackRate !== video.playbackRate) {
        audioEl.playbackRate = video.playbackRate;
      }
      if (audioEl.currentTime < aStart || aLag > 1.0) {
        const target = (vTime >= aStart && vTime <= aEnd) ? vTime : Math.max(aStart, aEnd - 0.12);
        try { audioEl.currentTime = target; } catch {}
      } else if (vTime >= aStart && vTime <= aEnd && Math.abs(audioEl.currentTime - vTime) > 0.30) {
        try { audioEl.currentTime = vTime; } catch {}
      }
      if (audioEl.paused) {
        audioEl.play().catch(() => {});
      }
      if (doTrim) {
        const aCut = audioEl.currentTime - 5.0;
        if (aCut > 0 && audioSb && !audioSb.updating && audioSb.buffered.length > 0 && audioSb.buffered.start(0) < aCut) {
          try { audioSb.remove(0, aCut); } catch {}
        }
      }
    }
  }
  setInterval(trimAndChaseLive, 250);

  function ensureVideoBuffer(codec) {
    if (!mediaSource || mediaSource.readyState !== 'open') return false;
    const mime = `video/mp4; codecs="${codec}"`;
    if (!MediaSource.isTypeSupported(mime)) {
      showOverlay('Unsupported Browser', `This browser cannot decode ${mime} via Media Source Extensions.`, false);
      return false;
    }
    if (!videoSb) {
      videoSb = mediaSource.addSourceBuffer(mime);
      videoSb.mode = 'segments';
      videoMime = mime;
      videoSb.addEventListener('updateend', () => flushQueue(videoSb, videoQueue, mediaSource));
    } else if (videoMime !== mime) {
      if (typeof videoSb.changeType === 'function') {
        try { videoSb.changeType(mime); videoMime = mime; } catch { resetMedia(); return false; }
      } else {
        resetMedia();
        return false;
      }
    }
    return true;
  }

  function ensureAudioBuffer() {
    if (!audioMediaSource || audioMediaSource.readyState !== 'open') return false;
    if (audioSb) return true;
    if (!MediaSource.isTypeSupported(audioMime)) return false;
    try {
      audioSb = audioMediaSource.addSourceBuffer(audioMime);
      audioSb.mode = 'segments';
      audioSb.addEventListener('updateend', () => {
        flushQueue(audioSb, audioQueue, audioMediaSource);
        if (audioWanted && !endedByHost && audioEl.buffered.length > 0) {
          const aIdx = audioEl.buffered.length - 1;
          const aStart = audioEl.buffered.start(aIdx);
          const aEnd = audioEl.buffered.end(aIdx);
          if (audioEl.currentTime < aStart) {
            const vTime = video.currentTime;
            try { audioEl.currentTime = (vTime >= aStart && vTime <= aEnd) ? vTime : Math.max(aStart, aEnd - 0.08); } catch {}
          }
          if (audioEl.paused) audioEl.play().catch(() => {});
        }
      });
      return true;
    } catch { return false; }
  }

  function sendAudioPref() {
    if (ws && ws.readyState === WebSocket.OPEN) {
      ws.send(JSON.stringify({ audio: audioWanted }));
    }
  }

  audioBtn.addEventListener('click', () => {
    audioWanted = !audioWanted;
    audioBtn.textContent = audioWanted ? 'Mute Audio' : 'Unmute Audio';
    if (audioWanted) startAudioMedia();
    else stopAudioMedia();
    sendAudioPref();
  });

  vol.addEventListener('input', () => {
    audioEl.volume = parseFloat(vol.value);
    if (audioEl.volume > 0 && !audioWanted) {
      audioWanted = true;
      audioBtn.textContent = 'Mute Audio';
      startAudioMedia();
      sendAudioPref();
    }
  });

  fitBtn.addEventListener('click', () => {
    const fill = video.classList.toggle('fill');
    fitBtn.textContent = fill ? 'Fill' : 'Fit';
  });

  fsBtn.addEventListener('click', () => {
    if (!document.fullscreenElement) document.documentElement.requestFullscreen().catch(() => {});
    else document.exitFullscreen().catch(() => {});
  });

  retryBtn.addEventListener('click', () => {
    endedByHost = false;
    connect();
  });

  pinForm.addEventListener('submit', async (e) => {
    e.preventDefault();
    pinErr.textContent = '';
    const pin = pinInput.value.trim();
    if (!/^\d{4}$/.test(pin)) { pinErr.textContent = 'Enter a 4-digit PIN.'; return; }
    try {
      const r = await fetch(`/p/${TOKEN}/auth`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ pin })
      });
      if (r.ok) {
        needPin = false;
        pinOverlay.classList.add('hidden');
        connect();
      } else if (r.status === 429) {
        pinErr.textContent = 'Too many attempts. Wait a minute and try again.';
      } else {
        pinErr.textContent = 'Incorrect PIN. Try again.';
        pinInput.select();
      }
    } catch {
      pinErr.textContent = 'Could not reach host.';
    }
  });

  function connect() {
    clearTimeout(reconnectTimer);
    if (ws) { try { ws.close(); } catch {} ws = null; }
    if (!window.MediaSource) {
      showOverlay('Unsupported Browser', 'Your browser does not support Media Source Extensions.', false);
      return;
    }
    endedByHost = false;
    setStatus('connecting', 'Connecting…');
    resetMedia();
    if (audioWanted) startAudioMedia();
    const proto = location.protocol === 'https:' ? 'wss:' : 'ws:';
    ws = new WebSocket(`${proto}//${location.host}/p/${TOKEN}/ws`);
    ws.binaryType = 'arraybuffer';

    ws.onopen = () => {
      setStatus('live', 'Live');
      hideOverlay();
      sendAudioPref();
    };

    ws.onmessage = (ev) => {
      if (typeof ev.data === 'string') {
        try {
          const msg = JSON.parse(ev.data);
          if (msg.type === 'status') {
            if (msg.state === 'ended') {
              endedByHost = true;
              stopAudioMedia();
              setStatus('ended', 'Ended');
              showOverlay('Presentation Ended', 'The host stopped presenting.', false);
              return;
            }
            if (msg.state === 'paused') {
              setStatus('paused', 'Paused (secure desktop)');
              showOverlay('Presentation Paused', 'The host is on a lock or security screen. Viewing will resume automatically.', false);
              return;
            }
            hideOverlay();
            setStatus('live', 'Live');
            if (msg.width && msg.height) {
              meta.textContent = `${msg.width}×${msg.height}` + (msg.fps ? ` · ${msg.fps} FPS` : '');
            }
            if (msg.audioAvailable === false) {
              audioAvailable = false;
              audioBtn.disabled = true;
              audioBtn.textContent = 'No Host Audio';
            } else if (msg.audioAvailable === true && !audioAvailable) {
              audioAvailable = true;
              audioBtn.disabled = false;
              audioBtn.textContent = audioWanted ? 'Mute Audio' : 'Unmute Audio';
            }
          }
        } catch {}
        return;
      }

      const buf = new Uint8Array(ev.data);
      if (buf.length < 2) return;
      const kind = buf[0];
      if (kind === 1) {
        const codecLen = buf[1];
        if (buf.length < 2 + codecLen) return;
        const codec = new TextDecoder().decode(buf.subarray(2, 2 + codecLen));
        const init = buf.slice(2 + codecLen);
        pendingVideoInit = { codec, init };
        if (ensureVideoBuffer(codec)) {
          if (videoQueue.length > 24) videoQueue.length = 0;
          videoQueue.push(init);
          flushQueue(videoSb, videoQueue, mediaSource);
        }
      } else if (kind === 2) {
        const seg = buf.slice(1);
        if (!videoSb) {
          if (videoQueue.length < 30) videoQueue.push(seg);
          return;
        }
        if (videoQueue.length > 240) {
          // Tab was throttled/backgrounded long enough to back up >4 s; cleanly reset MSE so we resync on the next IDR.
          resetMedia();
          return;
        }
        videoQueue.push(seg);
        flushQueue(videoSb, videoQueue, mediaSource);
      } else if (kind === 3) {
        if (!audioWanted) return;
        const init = buf.slice(1);
        if (!audioMediaSource) startAudioMedia();
        pendingAudioInit = init;
        audioInitReceived = true;
        if (ensureAudioBuffer()) {
          audioQueue.length = 0;
          audioQueue.push(init);
          flushQueue(audioSb, audioQueue, audioMediaSource);
        }
      } else if (kind === 4) {
        if (!audioWanted || !audioInitReceived) return;
        const seg = buf.slice(1);
        if (!audioSb) {
          if (audioQueue.length < 15) audioQueue.push(seg);
          return;
        }
        if (audioQueue.length > 40) audioQueue.splice(0, audioQueue.length - 12);
        audioQueue.push(seg);
        flushQueue(audioSb, audioQueue, audioMediaSource);
      }
    };

    ws.onclose = (ev) => {
      if (ev.code === 4401) {
        needPin = true;
        pinOverlay.classList.remove('hidden');
        pinInput.focus();
        return;
      }
      if (endedByHost) return;
      setStatus('connecting', 'Reconnecting…');
      showOverlay('Connection Lost', 'Trying to reconnect to the presentation…', true);
      reconnectTimer = setTimeout(connect, 2000);
    };
  }

  if (needPin) {
    pinOverlay.classList.remove('hidden');
    pinInput.focus();
  } else {
    connect();
  }
})();
</script>
</body>
</html>
""";
    }
}

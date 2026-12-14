namespace DimensionalRadio.Plugins.RemoteControl;

internal static class RemoteWebUi
{
    public const string ManifestJson = """
        {
          "name": "次元电台遥控器",
          "short_name": "次元电台",
          "start_url": "/",
          "display": "standalone",
          "background_color": "#0e1017",
          "theme_color": "#0e1017"
        }
        """;

    public const string Html = """
        <!doctype html>
        <html lang="zh-CN">
        <head>
          <meta charset="utf-8" />
          <meta name="viewport" content="width=device-width,initial-scale=1,maximum-scale=1,user-scalable=no,viewport-fit=cover" />
          <meta name="apple-mobile-web-app-capable" content="yes" />
          <meta name="apple-mobile-web-app-status-bar-style" content="black-translucent" />
          <meta name="theme-color" content="#0e1017" />
          <link rel="manifest" href="/manifest.json" />
          <title>次元电台 · 远程遥控</title>
          <style>
            :root {
              --bg: #0e1017;
              --card: rgba(255,255,255,0.06);
              --border: rgba(255,255,255,0.10);
              --text: #f3f4f6;
              --muted: rgba(255,255,255,0.56);
              --accent: #7dd3fc;
            }
            * { box-sizing: border-box; -webkit-tap-highlight-color: transparent; }
            html, body { margin: 0; padding: 0; height: 100%; background: var(--bg); color: var(--text); font-family: -apple-system, "Segoe UI", "PingFang SC", "Microsoft YaHei", sans-serif; overflow: hidden; }
            body { display: flex; flex-direction: column; position: relative; }
            .ambient { position: fixed; inset: -25%; background: radial-gradient(circle at 30% 20%, color-mix(in srgb, var(--accent) 26%, transparent), transparent 55%), radial-gradient(circle at 75% 80%, color-mix(in srgb, var(--accent) 16%, transparent), transparent 55%); filter: blur(48px); pointer-events: none; transition: background 0.6s ease; z-index: 0; }
            header { position: relative; z-index: 2; display: flex; align-items: center; justify-content: space-between; padding: calc(env(safe-area-inset-top) + 12px) 18px 10px; }
            .brand { font-size: 15px; font-weight: 600; letter-spacing: 0.4px; display: flex; align-items: center; gap: 8px; }
            .dot { width: 8px; height: 8px; border-radius: 50%; background: #6b7280; transition: background 0.3s; }
            .dot.on { background: #34d399; box-shadow: 0 0 8px #34d399; }
            .tabs { display: flex; gap: 6px; background: var(--card); padding: 3px; border-radius: 999px; border: 1px solid var(--border); }
            .tab { border: 0; background: transparent; color: var(--muted); padding: 6px 14px; border-radius: 999px; font-size: 13px; font-weight: 500; cursor: pointer; }
            .tab.active { background: var(--accent); color: #0b0d13; font-weight: 600; }
            main { position: relative; z-index: 1; flex: 1; display: grid; grid-template-columns: 1fr; overflow: hidden; padding: 4px 18px calc(env(safe-area-inset-bottom) + 16px); gap: 16px; }
            .pane { display: none; flex-direction: column; height: 100%; overflow-y: auto; scrollbar-width: none; }
            .pane::-webkit-scrollbar { display: none; }
            .pane.active { display: flex; }
            @media (min-width: 820px) {
              .tabs { display: none; }
              main { grid-template-columns: 400px 1fr; gap: 28px; padding: 12px 32px 24px; }
              .pane { display: flex !important; }
            }
            .cover-wrap { display: flex; justify-content: center; margin: 8px 0 14px; }
            .cover-box { position: relative; width: min(64vw, 250px); aspect-ratio: 1; border-radius: 18px; overflow: hidden; background: var(--card); border: 1px solid var(--border); box-shadow: 0 18px 40px rgba(0,0,0,0.45); display: grid; place-items: center; }
            .cover-ph { width: 54px; height: 54px; color: rgba(255,255,255,0.22); }
            .cover { position: absolute; inset: 0; width: 100%; height: 100%; object-fit: cover; opacity: 0; transition: opacity 0.28s ease; }
            .cover.ready { opacity: 1; }
            .btn svg, .vol-btn svg { width: 20px; height: 20px; display: block; }
            .btn.play svg { width: 24px; height: 24px; }
            .meta { text-align: center; margin-bottom: 14px; }
            .title { font-size: 19px; font-weight: 700; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
            .artist { font-size: 13px; color: var(--muted); margin-top: 4px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
            .progress-box { margin-bottom: 14px; }
            input[type=range] { -webkit-appearance: none; appearance: none; width: 100%; height: 5px; border-radius: 999px; background: rgba(255,255,255,0.16); outline: none; }
            input[type=range]::-webkit-slider-thumb { -webkit-appearance: none; width: 15px; height: 15px; border-radius: 50%; background: var(--accent); border: 2px solid #fff; cursor: pointer; }
            input[type=range]:disabled::-webkit-slider-thumb { width: 0; height: 0; border: 0; }
            .times { display: flex; justify-content: space-between; font-size: 11px; color: var(--muted); margin-top: 5px; font-variant-numeric: tabular-nums; }
            .controls { display: flex; align-items: center; justify-content: center; gap: 26px; margin-bottom: 16px; }
            .btn { border: 0; background: var(--card); color: var(--text); width: 48px; height: 48px; border-radius: 50%; display: grid; place-items: center; cursor: pointer; border: 1px solid var(--border); font-size: 18px; transition: transform 0.12s; }
            .btn:active { transform: scale(0.92); }
            .btn.play { width: 62px; height: 62px; background: var(--accent); color: #0b0d13; border: 0; font-size: 22px; font-weight: 700; }
            .card { background: var(--card); border: 1px solid var(--border); border-radius: 14px; padding: 12px 14px; margin-bottom: 10px; }
            .row { display: flex; align-items: center; gap: 10px; }
            .vol-btn { border: 0; background: transparent; color: var(--text); font-size: 17px; cursor: pointer; padding: 2px 4px; }
            .vol-pct { font-size: 12px; color: var(--muted); width: 38px; text-align: right; font-variant-numeric: tabular-nums; }
            .card-title { font-size: 12px; color: var(--muted); margin-bottom: 8px; display: flex; justify-content: space-between; }
            .chips { display: flex; flex-wrap: wrap; gap: 8px; }
            .chip { border: 1px solid var(--border); background: rgba(255,255,255,0.04); color: var(--text); padding: 7px 12px; border-radius: 10px; font-size: 12px; cursor: pointer; }
            .chip.on { background: color-mix(in srgb, var(--accent) 24%, transparent); border-color: var(--accent); color: #fff; }
            .chip:disabled { opacity: 0.38; cursor: not-allowed; }
            .lyrics-pane { padding: 14px 4px 40vh; scroll-behavior: smooth; }
            .lyric-line { padding: 10px 12px; border-radius: 12px; transition: opacity 0.25s, transform 0.25s; opacity: 0.42; cursor: pointer; }
            .lyric-line.active { opacity: 1; background: rgba(255,255,255,0.06); }
            .lyric-main { font-size: 18px; font-weight: 600; line-height: 1.45; }
            .lyric-line.active .lyric-main { color: var(--accent); font-size: 20px; }
            .lyric-sub { font-size: 13px; color: var(--muted); margin-top: 3px; line-height: 1.35; }
            .lyric-rom { font-size: 11px; color: rgba(255,255,255,0.38); margin-top: 2px; }
            .empty { margin: auto; color: var(--muted); font-size: 14px; text-align: center; }
            .auth { position: fixed; inset: 0; z-index: 10; background: rgba(10,12,18,0.92); backdrop-filter: blur(18px); display: none; place-items: center; padding: 24px; }
            .auth.show { display: grid; }
            .auth-box { width: 100%; max-width: 320px; background: #161923; border: 1px solid var(--border); border-radius: 18px; padding: 22px; text-align: center; }
            .auth-box input { width: 100%; margin: 14px 0; padding: 12px; border-radius: 10px; border: 1px solid var(--border); background: #0e1017; color: #fff; font-size: 20px; text-align: center; letter-spacing: 6px; outline: none; }
            .auth-box button { width: 100%; padding: 11px; border-radius: 10px; border: 0; background: var(--accent); color: #0b0d13; font-size: 14px; font-weight: 700; cursor: pointer; }
            .auth-err { color: #fb7185; font-size: 12px; margin-top: 8px; min-height: 16px; }
          </style>
        </head>
        <body>
          <div class="ambient"></div>
          <header>
            <div class="brand"><span class="dot" id="wsDot"></span>次元电台</div>
            <div class="tabs">
              <button class="tab active" data-tab="ctrl">遥控</button>
              <button class="tab" data-tab="lyr">歌词</button>
            </div>
          </header>

          <main>
            <section class="pane active" id="pane-ctrl">
              <div class="cover-wrap">
                <div class="cover-box">
                  <svg class="cover-ph" viewBox="0 0 24 24" fill="currentColor"><path d="M12 3v10.55A4 4 0 1 0 14 17V7h4V3h-6z"/></svg>
                  <img class="cover" id="cover" alt="" />
                </div>
              </div>
              <div class="meta">
                <div class="title" id="title">未在播放</div>
                <div class="artist" id="artist">—</div>
              </div>
              <div class="progress-box">
                <input type="range" id="seek" min="0" max="100" value="0" />
                <div class="times"><span id="pos">0:00</span><span id="dur">0:00</span></div>
              </div>
              <div class="controls">
                <button class="btn" id="prev" title="上一首" aria-label="上一首">
                  <svg viewBox="0 0 24 24" fill="currentColor"><path d="M6 6h2v12H6zm3.5 6 8.5 6V6z"/></svg>
                </button>
                <button class="btn play" id="play" title="播放/暂停" aria-label="播放/暂停">
                  <svg id="playIcon" viewBox="0 0 24 24" fill="currentColor"><path d="M8 5v14l11-7z"/></svg>
                </button>
                <button class="btn" id="next" title="下一首" aria-label="下一首">
                  <svg viewBox="0 0 24 24" fill="currentColor"><path d="M6 18l8.5-6L6 6v12zM16 6v12h2V6h-2z"/></svg>
                </button>
              </div>
              <div class="card">
                <div class="row">
                  <button class="vol-btn" id="muteBtn" aria-label="静音">
                    <svg id="volIcon" viewBox="0 0 24 24" fill="currentColor"><path d="M3 9v6h4l5 5V4L7 9H3zm13.5 3c0-1.77-1.02-3.29-2.5-4.03v8.05c1.48-.73 2.5-2.25 2.5-4.02zM14 3.23v2.06c2.89.86 5 3.54 5 6.71s-2.11 5.85-5 6.71v2.06c4.01-.91 7-4.49 7-8.77s-2.99-7.86-7-8.77z"/></svg>
                  </button>
                  <input type="range" id="vol" min="0" max="100" value="50" />
                  <span class="vol-pct" id="volPct">50%</span>
                </div>
              </div>
              <div class="card">
                <div class="card-title"><span>壁纸与演出</span><span id="wpName"></span></div>
                <div class="chips">
                  <button class="chip" id="wpPause">暂停壁纸</button>
                  <button class="chip" id="wpAudio">壁纸声音</button>
                  <button class="chip" id="wpExit">关闭壁纸</button>
                  <button class="chip" id="showToggle">桌面演出</button>
                  <button class="chip" id="showPause">暂停演出</button>
                </div>
              </div>
            </section>

            <section class="pane lyrics-pane" id="pane-lyr">
              <div class="empty" id="lyrEmpty">暂无歌词</div>
            </section>
          </main>

          <div class="auth" id="authBox">
            <div class="auth-box">
              <div style="font-size:17px;font-weight:700;">输入配对码</div>
              <div style="font-size:12px;color:var(--muted);margin-top:6px;">请在电脑端「远程遥控」配对弹窗查看 6 位配对码</div>
              <input id="tokenInput" type="text" inputmode="numeric" pattern="[0-9]*" maxlength="6" autocomplete="one-time-code" placeholder="••••••" />
              <button id="tokenBtn">连接电脑</button>
              <div class="auth-err" id="authErr"></div>
            </div>
          </div>

          <script>
            const qs = new URLSearchParams(location.search);
            let token = qs.get('token') || localStorage.getItem('dr_token') || '';
            if (qs.get('token')) {
              localStorage.setItem('dr_token', token);
              history.replaceState({}, '', location.pathname);
            }

            const $ = id => document.getElementById(id);
            let state = null, lastCoverVer = -1, lastLyricsVer = -1, lastLine = -2, draggingSeek = false, draggingVol = false, ws = null;

            document.querySelectorAll('.tab').forEach(btn => {
              btn.onclick = () => {
                document.querySelectorAll('.tab').forEach(b => b.classList.remove('active'));
                btn.classList.add('active');
                const target = btn.dataset.tab;
                $('pane-ctrl').classList.toggle('active', target === 'ctrl');
                $('pane-lyr').classList.toggle('active', target === 'lyr');
              };
            });

            function fmt(s) {
              if (!isFinite(s) || s < 0) s = 0;
              const m = Math.floor(s / 60), sec = Math.floor(s % 60);
              return m + ':' + String(sec).padStart(2, '0');
            }

            async function api(path, opt = {}) {
              const headers = Object.assign({ 'X-Token': token }, opt.headers || {});
              const res = await fetch(path, Object.assign({}, opt, { headers }));
              if (res.status === 429) {
                let sec = 60;
                try { const d = await res.json(); if (d && d.retryAfter) sec = d.retryAfter; } catch {}
                showAuth(`尝试次数过多，请 ${sec} 秒后再试`);
                throw new Error('429');
              }
              if (res.status === 401) {
                let msg = '配对码无效或已重置';
                try {
                  const d = await res.json();
                  if (d && typeof d.remaining === 'number') msg = `配对码错误（还可尝试 ${d.remaining} 次）`;
                } catch {}
                showAuth(msg);
                throw new Error('401');
              }
              return res;
            }

            async function cmd(action, value = null) {
              try {
                await api('/api/command', {
                  method: 'POST',
                  headers: { 'Content-Type': 'application/json' },
                  body: JSON.stringify({ action, value })
                });
              } catch {}
            }

            function showAuth(msg = '') {
              $('authErr').textContent = msg;
              $('authBox').classList.add('show');
            }

            const tokenInputEl = $('tokenInput');
            tokenInputEl.oninput = () => {
              const digits = tokenInputEl.value.replace(/\D/g, '').slice(0, 6);
              if (tokenInputEl.value !== digits) tokenInputEl.value = digits;
              if ($('authErr').textContent) $('authErr').textContent = '';
            };
            tokenInputEl.onkeydown = (e) => {
              if (e.key === 'Enter') $('tokenBtn').click();
            };

            $('tokenBtn').onclick = async () => {
              const input = tokenInputEl.value.replace(/\D/g, '').slice(0, 6);
              tokenInputEl.value = input;
              if (!/^\d{6}$/.test(input)) {
                showAuth('请输入 6 位数字配对码');
                return;
              }
              token = input;
              try {
                const res = await api('/api/state');
                localStorage.setItem('dr_token', token);
                $('authBox').classList.remove('show');
                applyState(await res.json());
                connectWs();
              } catch {}
            };

            $('prev').onclick = () => cmd('previous');
            $('play').onclick = () => cmd('playPause');
            $('next').onclick = () => cmd('next');
            $('muteBtn').onclick = () => cmd('mute', state && !state.muted ? 1 : 0);
            $('wpPause').onclick = () => cmd('toggleWallpaperPause');
            $('wpAudio').onclick = () => cmd('toggleWallpaperAudio');
            $('wpExit').onclick = () => cmd('exitWallpaper');
            $('showToggle').onclick = () => cmd('toggleShow');
            $('showPause').onclick = () => cmd('toggleShowPause');

            const seekEl = $('seek'), volEl = $('vol');
            function setBarFill(el, pct) {
              const p = Math.max(0, Math.min(100, pct));
              el.style.background = `linear-gradient(to right, var(--accent) 0%, var(--accent) ${p}%, rgba(255,255,255,0.16) ${p}%, rgba(255,255,255,0.16) 100%)`;
            }
            seekEl.oninput = () => {
              draggingSeek = true;
              const v = Number(seekEl.value), m = Number(seekEl.max) || 100;
              $('pos').textContent = fmt(v);
              setBarFill(seekEl, m > 0 ? (v / m) * 100 : 0);
            };
            seekEl.onchange = () => { draggingSeek = false; if (state && state.canSeek) cmd('seek', Number(seekEl.value)); };
            volEl.oninput = () => { draggingVol = true; $('volPct').textContent = volEl.value + '%'; setBarFill(volEl, Number(volEl.value)); };
            volEl.onchange = () => { draggingVol = false; cmd('volume', Number(volEl.value) / 100); };

            async function loadLyrics() {
              try {
                const res = await api('/api/lyrics');
                const data = await res.json();
                const pane = $('pane-lyr');
                pane.innerHTML = '';
                if (!data.lines || !data.lines.length) {
                  pane.innerHTML = '<div class="empty">暂无歌词</div>';
                  return;
                }
                data.lines.forEach((line, idx) => {
                  const div = document.createElement('div');
                  div.className = 'lyric-line';
                  div.dataset.idx = idx;
                  const main = document.createElement('div');
                  main.className = 'lyric-main';
                  main.textContent = line.text || '';
                  div.appendChild(main);
                  if (line.translation) {
                    const sub = document.createElement('div');
                    sub.className = 'lyric-sub';
                    sub.textContent = line.translation;
                    div.appendChild(sub);
                  }
                  if (line.romanization) {
                    const rom = document.createElement('div');
                    rom.className = 'lyric-rom';
                    rom.textContent = line.romanization;
                    div.appendChild(rom);
                  }
                  div.onclick = () => { if (state && state.canSeek) cmd('seek', line.start); };
                  pane.appendChild(div);
                });
                lastLine = -2;
                highlightLine(state ? state.lineIndex : -1);
              } catch {}
            }

            function highlightLine(idx) {
              if (idx === lastLine) return;
              lastLine = idx;
              const lines = document.querySelectorAll('#pane-lyr .lyric-line');
              lines.forEach((el, i) => {
                const on = i === idx;
                el.classList.toggle('active', on);
                if (on) el.scrollIntoView({ behavior: 'smooth', block: 'center' });
              });
            }

            const SVG_PLAY = '<path d="M8 5v14l11-7z"/>';
            const SVG_PAUSE = '<path d="M6 19h4V5H6v14zm8-14v14h4V5h-4z"/>';
            const SVG_VOL = '<path d="M3 9v6h4l5 5V4L7 9H3zm13.5 3c0-1.77-1.02-3.29-2.5-4.03v8.05c1.48-.73 2.5-2.25 2.5-4.02zM14 3.23v2.06c2.89.86 5 3.54 5 6.71s-2.11 5.85-5 6.71v2.06c4.01-.91 7-4.49 7-8.77s-2.99-7.86-7-8.77z"/>';
            const SVG_MUTE = '<path d="M16.5 12c0-1.77-1.02-3.29-2.5-4.03v2.21l2.45 2.45c.03-.2.05-.41.05-.63zm2.5 0c0 .94-.2 1.82-.54 2.64l1.51 1.51C20.63 14.91 21 13.5 21 12c0-4.28-2.99-7.86-7-8.77v2.06c2.89.86 5 3.54 5 6.71zM4.27 3 3 4.27 7.73 9H3v6h4l5 5v-6.73l4.25 4.25c-.67.52-1.42.93-2.25 1.18v2.06c1.38-.31 2.63-.95 3.69-1.81L19.73 21 21 19.73l-9-9L4.27 3zM12 4 9.91 6.09 12 8.18V4z"/>';

            const coverEl = $('cover');
            coverEl.onload = () => coverEl.classList.add('ready');
            coverEl.onerror = () => coverEl.classList.remove('ready');

            function applyState(s) {
              state = s;
              if (s.accent) document.documentElement.style.setProperty('--accent', s.accent);
              $('title').textContent = s.hasSession ? (s.title || '未知曲目') : '未在播放';
              $('artist').textContent = s.hasSession ? [s.artist, s.album].filter(Boolean).join(' · ') : '—';
              $('playIcon').innerHTML = s.isPlaying ? SVG_PAUSE : SVG_PLAY;

              const dur = Math.max(0, s.duration || 0);
              const pos = Math.min(dur || s.position || 0, Math.max(0, s.position || 0));
              seekEl.disabled = !s.canSeek || dur <= 0;
              seekEl.max = dur > 0 ? dur : 100;
              if (!draggingSeek) {
                seekEl.value = dur > 0 ? pos : 0;
                $('pos').textContent = fmt(pos);
                setBarFill(seekEl, dur > 0 ? (pos / dur) * 100 : 0);
              }
              $('dur').textContent = fmt(dur);

              if (!draggingVol) {
                const pct = Math.round((s.volume || 0) * 100);
                volEl.value = pct;
                $('volPct').textContent = pct + '%';
                setBarFill(volEl, pct);
              }
              $('volIcon').innerHTML = s.muted ? SVG_MUTE : SVG_VOL;

              $('wpName').textContent = s.wallpaperTitle || (s.wallpaperActive ? '运行中' : '未开启');
              $('wpPause').disabled = !s.wallpaperActive;
              $('wpPause').textContent = s.wallpaperPaused ? '恢复壁纸' : '暂停壁纸';
              $('wpPause').classList.toggle('on', s.wallpaperActive && !s.wallpaperPaused);
              $('wpAudio').classList.toggle('on', !!s.wallpaperAudioEnabled);
              $('wpExit').disabled = !s.wallpaperActive;
              $('showToggle').classList.toggle('on', !!s.showEnabled);
              $('showPause').disabled = !s.showEnabled;
              $('showPause').textContent = s.showPaused ? '恢复演出' : '暂停演出';
              $('showPause').classList.toggle('on', s.showEnabled && !s.showPaused);

              if (!s.hasCover) {
                lastCoverVer = s.coverVersion;
                coverEl.classList.remove('ready');
                coverEl.removeAttribute('src');
              } else if (s.coverVersion !== lastCoverVer) {
                lastCoverVer = s.coverVersion;
                coverEl.src = '/api/cover?v=' + s.coverVersion + '&token=' + encodeURIComponent(token);
              }
              if (s.lyricsVersion !== lastLyricsVer) {
                lastLyricsVer = s.lyricsVersion;
                loadLyrics();
              } else {
                highlightLine(s.lineIndex);
              }
            }

            function connectWs() {
              if (!token) { showAuth(); return; }
              if (ws) { try { ws.close(); } catch {} }
              const proto = location.protocol === 'https:' ? 'wss:' : 'ws:';
              ws = new WebSocket(`${proto}//${location.host}/ws?token=${encodeURIComponent(token)}`);
              ws.onopen = () => $('wsDot').classList.add('on');
              ws.onclose = () => {
                $('wsDot').classList.remove('on');
                setTimeout(connectWs, 2000);
              };
              ws.onmessage = ev => {
                try { applyState(JSON.parse(ev.data)); } catch {}
              };
            }

            (async () => {
              if (!token) { showAuth(); return; }
              try {
                const res = await api('/api/state');
                applyState(await res.json());
                connectWs();
              } catch {}
            })();
          </script>
        </body>
        </html>
        """;
}

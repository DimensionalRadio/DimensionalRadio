(() => {
  "use strict";

  const DEFAULTS = {
    bgStyle: "silk",
    colorSource: "album",
    schemecolor: "0.35 0.65 1.0",
    particleDensity: 45,
    vignette: 40,
    bgFile: "",
    playerStyle: "full",
    showVinyl: true,
    glassOpacity: 42,
    showSettingsBtn: true,
    showLyrics: true,
    showRomanization: true,
    spectrumStyle: "bars",
    spectrumHeight: 65,
    clockEnabled: true,
    clockPosition: "top-right",
    clockShowDate: true,
    mouseParallax: true,
    lightingSync: true
  };

  const PRESETS = {
    cyan: { primary: [56, 189, 248], secondary: [129, 140, 248] },
    sunset: { primary: [251, 146, 60], secondary: [244, 63, 94] },
    violet: { primary: [167, 139, 250], secondary: [236, 72, 153] },
    emerald: { primary: [52, 211, 153], secondary: [56, 189, 248] }
  };

  const TAB_SCHEMA = {
    bg: [
      {
        key: "bgStyle", label: "背景风格", type: "select",
        options: [
          ["silk", "丝绸"],
          ["aurora", "极光"],
          ["nebula", "星云"],
          ["waves", "潮汐"],
          ["gradient", "渐变"]
        ]
      },
      {
        key: "colorSource", label: "配色来源", type: "select",
        options: [
          ["album", "专辑封面"],
          ["cyan", "青岚"],
          ["sunset", "落日"],
          ["violet", "星紫"],
          ["emerald", "森屿"],
          ["custom", "自定义"]
        ]
      },
      { key: "schemecolor", label: "自定义主色", type: "color" },
      { key: "particleDensity", label: "粒子密度", type: "slider", min: 0, max: 100, step: 5 },
      { key: "vignette", label: "暗角强度", type: "slider", min: 0, max: 100, step: 5 },
      { key: "bgFile", label: "自定义背景（图片/视频）", type: "file" }
    ],
    player: [
      {
        key: "playerStyle", label: "播放器样式", type: "select",
        options: [
          ["full", "完整"],
          ["compact", "紧凑"],
          ["hidden", "隐藏"]
        ]
      },
      { key: "showVinyl", label: "显示黑胶唱片", type: "bool" },
      { key: "showLyrics", label: "显示实时歌词", type: "bool" },
      { key: "showRomanization", label: "显示罗马音", type: "bool" },
      { key: "glassOpacity", label: "卡片透明度", type: "slider", min: 10, max: 90, step: 2 },
      { key: "showSettingsBtn", label: "显示桌面设置按钮", type: "bool" }
    ],
    spectrum: [
      {
        key: "spectrumStyle", label: "频谱样式", type: "select",
        options: [
          ["bars", "柱状"],
          ["mirrored", "镜像"],
          ["wave", "曲线"],
          ["dots", "星点"],
          ["off", "关闭"]
        ]
      },
      { key: "spectrumHeight", label: "频谱高度", type: "slider", min: 30, max: 100, step: 5 }
    ],
    extra: [
      { key: "clockEnabled", label: "显示时钟", type: "bool" },
      {
        key: "clockPosition", label: "时钟位置", type: "select",
        options: [
          ["top-right", "右上"],
          ["top-left", "左上"],
          ["top-center", "顶部居中"]
        ]
      },
      { key: "clockShowDate", label: "显示日期", type: "bool" },
      { key: "mouseParallax", label: "鼠标视差", type: "bool" },
      { key: "lightingSync", label: "外设灯效联动", type: "bool" }
    ]
  };

  const state = { ...DEFAULTS };
  const media = {
    enabled: false,
    title: "",
    artist: "",
    album: "",
    artwork: "",
    primaryHex: "",
    secondaryHex: "",
    workName: "",
    playing: false,
    canSeek: false,
    canSeekBackward: false,
    position: 0,
    duration: 0,
    lastSyncMs: performance.now()
  };
  let activeLyricText = "";
  let activeLyricRoma = "";
  let activeLyricWords = [];
  let lyricWordSpans = [];
  let lyricAnchorPos = 0;
  let lyricAnchorPerf = 0;
  let lyricPlaying = false;

  let paused = false;
  let rafId = 0;
  let activeTab = "bg";
  let bass = 0;
  let lastLedMs = 0;
  let lastTime = performance.now();
  let phase = 0;
  let targetMouseX = 0;
  let targetMouseY = 0;
  let mouseX = 0;
  let mouseY = 0;

  let currentPrimary = [...PRESETS.cyan.primary];
  let currentSecondary = [...PRESETS.cyan.secondary];
  let targetPrimary = [...PRESETS.cyan.primary];
  let targetSecondary = [...PRESETS.cyan.secondary];

  const BAR_COUNT = 48;
  const rawBars = new Array(BAR_COUNT).fill(0);
  const smoothBars = new Array(BAR_COUNT).fill(0);
  const particles = [];

  // DOM 引用
  const bgCanvas = document.getElementById("bgCanvas");
  const bgCtx = bgCanvas.getContext("2d");
  const bgImage = document.getElementById("bgImage");
  const bgVideo = document.getElementById("bgVideo");
  const specCanvas = document.getElementById("spectrumCanvas");
  const specCtx = specCanvas.getContext("2d");
  const vignetteLayer = document.getElementById("vignetteLayer");

  const clockWidget = document.getElementById("clockWidget");
  const clockTime = document.getElementById("clockTime");
  const clockDate = document.getElementById("clockDate");

  const playerCard = document.getElementById("playerCard");
  const coverWrap = document.getElementById("coverWrap");
  const vinylDisc = document.getElementById("vinylDisc");
  const vinylLabel = document.querySelector(".vinyl-label");
  const vinylLabelImg = document.getElementById("vinylLabelImg");
  const coverBox = document.getElementById("coverBox");
  const coverImg = document.getElementById("coverImg");

  const statusDot = document.getElementById("statusDot");
  const statusLabel = document.getElementById("statusLabel");
  const workBadge = document.getElementById("workBadge");
  const trackTitle = document.getElementById("trackTitle");
  const trackArtist = document.getElementById("trackArtist");
  const trackAlbum = document.getElementById("trackAlbum");
  const progressTrack = document.getElementById("progressTrack");
  const progressFill = document.getElementById("progressFill");
  const timeCurrent = document.getElementById("timeCurrent");
  const timeDuration = document.getElementById("timeDuration");
  const prevBtn = document.getElementById("prevBtn");
  const playPauseBtn = document.getElementById("playPauseBtn");
  const playPauseIcon = document.getElementById("playPauseIcon");
  const nextBtn = document.getElementById("nextBtn");
  const lyricsBox = document.getElementById("lyricsBox");
  const lyricRoma = document.getElementById("lyricRoma");
  const lyricLine = document.getElementById("lyricLine");
  const lyricTrans = document.getElementById("lyricTrans");
  const panelVersion = document.getElementById("panelVersion");

  const settingsBtn = document.getElementById("settingsBtn");
  const floatingSettingsBtn = document.getElementById("floatingSettingsBtn");
  const settingsPanel = document.getElementById("settingsPanel");
  const closeSettingsBtn = document.getElementById("closeSettingsBtn");
  const resetAllBtn = document.getElementById("resetAllBtn");
  const resetTabBtn = document.getElementById("resetTabBtn");
  const panelBody = document.getElementById("panelBody");
  const tabBtns = Array.from(document.querySelectorAll(".tab-btn"));

  const clamp = (v, min, max) => Math.max(min, Math.min(max, v));

  let cardHeightAnim = null;
  // 切歌、歌词行增减或切换模式时，卡片高度平滑过渡，不再瞬间抽动。
  function withCardResize(mutate) {
    const before = cardHeightAnim ? playerCard.getBoundingClientRect().height : playerCard.offsetHeight;
    if (cardHeightAnim) {
      cardHeightAnim.cancel();
      cardHeightAnim = null;
    }
    mutate();
    const after = playerCard.offsetHeight;
    if (!playerCard.animate || Math.abs(after - before) < 0.5) return;
    cardHeightAnim = playerCard.animate(
      [{ height: `${before}px` }, { height: `${after}px` }],
      { duration: 300, easing: "cubic-bezier(0.22, 1, 0.36, 1)" }
    );
    cardHeightAnim.addEventListener("finish", () => {
      if (cardHeightAnim) cardHeightAnim = null;
    });
  }

  function parseColorString(str) {
    if (typeof str !== "string") return null;
    const s = str.trim();
    const hex = /^#?([0-9a-f]{6})$/i.exec(s);
    if (hex) {
      const n = parseInt(hex[1], 16);
      return [(n >> 16) & 255, (n >> 8) & 255, n & 255];
    }
    const parts = s.split(/\s+/).map(Number);
    if (parts.length >= 3 && parts.every(Number.isFinite)) {
      return [
        clamp(Math.round(parts[0] * 255), 0, 255),
        clamp(Math.round(parts[1] * 255), 0, 255),
        clamp(Math.round(parts[2] * 255), 0, 255)
      ];
    }
    return null;
  }

  function rgbToHex(rgb) {
    const h = (n) => clamp(Math.round(n), 0, 255).toString(16).padStart(2, "0");
    return `#${h(rgb[0])}${h(rgb[1])}${h(rgb[2])}`;
  }

  function deriveSecondary(rgb) {
    return [
      clamp(Math.round(rgb[0] * 0.65 + 90), 0, 255),
      clamp(Math.round(rgb[1] * 0.55 + 45), 0, 255),
      clamp(Math.round(rgb[2] * 0.85 + 38), 0, 255)
    ];
  }

  function rgba(rgb, alpha) {
    return `rgba(${Math.round(rgb[0])}, ${Math.round(rgb[1])}, ${Math.round(rgb[2])}, ${alpha})`;
  }

  function updatePaletteTarget() {
    if (state.colorSource === "album") {
      const p = parseColorString(media.primaryHex);
      if (p && (p[0] + p[1] + p[2]) >= 24) {
        const s = parseColorString(media.secondaryHex);
        targetPrimary = p;
        targetSecondary = (s && (s[0] + s[1] + s[2]) >= 24) ? s : deriveSecondary(p);
        return;
      }
      targetPrimary = [...PRESETS.cyan.primary];
      targetSecondary = [...PRESETS.cyan.secondary];
      return;
    }
    if (state.colorSource === "custom") {
      const p = parseColorString(state.schemecolor) || [...PRESETS.cyan.primary];
      targetPrimary = p;
      targetSecondary = deriveSecondary(p);
      return;
    }
    const preset = PRESETS[state.colorSource] || PRESETS.cyan;
    targetPrimary = [...preset.primary];
    targetSecondary = [...preset.secondary];
  }

  function applyCssPalette() {
    const root = document.documentElement.style;
    const lum = 0.299 * currentPrimary[0] + 0.587 * currentPrimary[1] + 0.114 * currentPrimary[2];
    const accentTextRgb = lum < 160
      ? (() => {
          const t = clamp((175 - lum) / Math.max(1, 255 - lum), 0, 1);
          return [
            currentPrimary[0] + (255 - currentPrimary[0]) * t,
            currentPrimary[1] + (255 - currentPrimary[1]) * t,
            currentPrimary[2] + (255 - currentPrimary[2]) * t
          ];
        })()
      : currentPrimary;
    root.setProperty("--accent", rgbToHex(currentPrimary));
    root.setProperty("--accent-2", rgbToHex(currentSecondary));
    root.setProperty("--accent-soft", rgba(currentPrimary, 0.28 + bass * 0.18));
    root.setProperty("--accent-text", rgbToHex(accentTextRgb));
    root.setProperty("--on-accent", lum > 145 ? "#08101c" : "#ffffff");
  }

  function formatTime(sec) {
    const s = Math.max(0, Math.floor(Number(sec) || 0));
    const m = Math.floor(s / 60);
    return `${String(m).padStart(2, "0")}:${String(s % 60).padStart(2, "0")}`;
  }

  let lastBgFile = null;
  function applyBgMedia() {
    const url = typeof state.bgFile === "string" ? state.bgFile.trim() : "";
    if (url === lastBgFile) return;
    lastBgFile = url;
    if (!url) {
      bgImage.classList.remove("active");
      bgImage.removeAttribute("src");
      bgVideo.classList.remove("active");
      bgVideo.pause();
      bgVideo.removeAttribute("src");
      bgVideo.load();
      return;
    }
    const clean = url.split(/[?#]/)[0].toLowerCase();
    const isVideo = /\.(mp4|webm|mkv|mov)$/.test(clean);
    if (isVideo) {
      bgImage.classList.remove("active");
      bgImage.removeAttribute("src");
      bgVideo.src = url;
      if (typeof window.__dradioAudioVolume === "number") {
        bgVideo.volume = clamp(window.__dradioAudioVolume, 0, 1);
      }
      bgVideo.classList.add("active");
      if (!paused) bgVideo.play().catch(() => {});
    } else {
      bgVideo.classList.remove("active");
      bgVideo.pause();
      bgVideo.removeAttribute("src");
      bgVideo.load();
      bgImage.src = url;
      bgImage.classList.add("active");
    }
  }

  function applyUiState() {
    withCardResize(() => {
      vignetteLayer.style.opacity = String(clamp(state.vignette, 0, 100) / 100);
      document.documentElement.style.setProperty("--glass-alpha", String(clamp(state.glassOpacity, 10, 90) / 100));
      applyBgMedia();

      playerCard.classList.remove("mode-full", "mode-compact", "mode-hidden");
      playerCard.classList.add(`mode-${state.playerStyle}`);
      coverWrap.classList.toggle("no-vinyl", !state.showVinyl);
      lyricsBox.classList.toggle("hidden", !state.showLyrics);
      applyLyricRoma();

      settingsBtn.style.display = state.showSettingsBtn ? "inline-flex" : "none";
      floatingSettingsBtn.classList.toggle("visible", state.showSettingsBtn && state.playerStyle === "hidden");

      clockWidget.classList.toggle("hidden", !state.clockEnabled);
      clockWidget.classList.remove("pos-top-right", "pos-top-left", "pos-top-center");
      clockWidget.classList.add(`pos-${state.clockPosition}`);
      clockDate.style.display = state.clockShowDate ? "block" : "none";

      updatePaletteTarget();
      syncParticles();
    });
  }

  function applyMediaUi() {
    withCardResize(() => {
      const hasArt = Boolean(media.artwork);
      if (hasArt) {
        if (coverImg.src !== media.artwork) coverImg.src = media.artwork;
        if (vinylLabelImg.src !== media.artwork) vinylLabelImg.src = media.artwork;
      }
      coverBox.classList.toggle("has-art", hasArt);
      vinylLabel.classList.toggle("has-art", hasArt);

      trackTitle.textContent = media.title || "等待播放曲目";
      trackArtist.textContent = media.artist || "次元电台 · 专辑律动台";
      trackAlbum.textContent = media.album || (media.enabled ? "" : "官方网页壁纸示例");

      statusDot.classList.toggle("playing", media.playing);
      statusLabel.textContent = media.playing ? "正在播放" : (media.title ? "已暂停" : "次元电台");
      if (media.workName) {
        workBadge.hidden = false;
        workBadge.textContent = `出自《${media.workName}》`;
      } else {
        workBadge.hidden = true;
        workBadge.textContent = "";
      }
      playPauseIcon.innerHTML = media.playing
        ? '<path d="M6 5h4v14H6zm8 0h4v14h-4z"></path>'
        : '<path d="M8 5v14l11-7z"></path>';
      vinylDisc.classList.toggle("spinning", media.playing && !paused);

      updateProgressUi();
      updatePaletteTarget();
    });
  }

  function updateProgressUi() {
    const dur = Math.max(0, Number(media.duration) || 0);
    let pos = Math.max(0, Number(media.position) || 0);
    if (window.dradio && typeof window.dradio.getPosition === "function") {
      pos = Math.max(0, Number(window.dradio.getPosition()) || 0);
    } else if (media.playing && !paused && dur > 0) {
      pos = Math.min(dur, pos + (performance.now() - media.lastSyncMs) / 1000);
    }
    progressFill.style.width = dur > 0 ? `${clamp((pos / dur) * 100, 0, 100)}%` : "0%";
    const canSeek = Boolean(media.canSeek) && dur > 0;
    progressTrack.classList.toggle("seek-disabled", !canSeek);
    progressTrack.title = canSeek
      ? (media.canSeekBackward ? "点击跳转播放进度" : "点击向前跳转播放进度（当前播放器不支持回跳）")
      : "当前播放器不支持拖动进度";
    timeCurrent.textContent = formatTime(pos);
    timeDuration.textContent = formatTime(dur);

    if (lyricWordSpans.length > 0 && activeLyricWords.length === lyricWordSpans.length) {
      const lyricPos = lyricPlaying && !paused && lyricAnchorPerf > 0
        ? lyricAnchorPos + Math.max(0, (performance.now() - lyricAnchorPerf) / 1000)
        : lyricAnchorPos;
      for (let i = 0; i < lyricWordSpans.length; i++) {
        const w = activeLyricWords[i];
        const end = w.start + (Number(w.duration) || 0);
        const span = lyricWordSpans[i];
        span.classList.toggle("done", lyricPos >= end);
        span.classList.toggle("active", lyricPos >= w.start && lyricPos < end);
      }
    }
  }

  function applyLyricRoma() {
    if (state.showRomanization && activeLyricRoma) {
      lyricRoma.hidden = false;
      lyricRoma.textContent = activeLyricRoma;
    } else {
      lyricRoma.hidden = true;
      lyricRoma.textContent = "";
    }
  }

  function renderLyricLine(text, words) {
    if (text === activeLyricText && (Array.isArray(words) ? words.length : 0) === activeLyricWords.length) {
      return;
    }
    activeLyricText = text;
    activeLyricWords = Array.isArray(words) ? words : [];
    lyricWordSpans = [];
    lyricLine.innerHTML = "";
    if (!text) return;

    if (activeLyricWords.length > 0) {
      for (const w of activeLyricWords) {
        const span = document.createElement("span");
        span.className = "lyric-word";
        span.textContent = w.text || "";
        lyricLine.appendChild(span);
        lyricWordSpans.push(span);
      }
    } else {
      lyricLine.textContent = text;
    }
  }

  function updateClock() {
    const now = new Date();
    clockTime.textContent = `${String(now.getHours()).padStart(2, "0")}:${String(now.getMinutes()).padStart(2, "0")}`;
    const weeks = ["星期日", "星期一", "星期二", "星期三", "星期四", "星期五", "星期六"];
    clockDate.textContent = `${now.getMonth() + 1}月${now.getDate()}日 ${weeks[now.getDay()]}`;
  }

  // 粒子系统
  function syncParticles() {
    const target = Math.round(clamp(state.particleDensity, 0, 100) * 0.9);
    while (particles.length < target) {
      particles.push({
        x: Math.random(),
        y: Math.random(),
        r: 1 + Math.random() * 2.2,
        vx: (Math.random() - 0.5) * 0.012,
        vy: -0.008 - Math.random() * 0.02,
        alpha: 0.25 + Math.random() * 0.55,
        depth: 0.4 + Math.random() * 0.8
      });
    }
    if (particles.length > target) particles.length = target;
  }

  function resizeCanvases() {
    const dpr = Math.min(window.devicePixelRatio || 1, 2);
    bgCanvas.width = Math.max(1, Math.floor(window.innerWidth * dpr));
    bgCanvas.height = Math.max(1, Math.floor(window.innerHeight * dpr));
    bgCtx.setTransform(dpr, 0, 0, dpr, 0, 0);

    const rect = specCanvas.getBoundingClientRect();
    specCanvas.width = Math.max(1, Math.floor(rect.width * dpr));
    specCanvas.height = Math.max(1, Math.floor(rect.height * dpr));
    specCtx.setTransform(dpr, 0, 0, dpr, 0, 0);
  }

  // 背景绘制
  function drawBackground(dt) {
    const dpr = Math.min(window.devicePixelRatio || 1, 2);
    const w = Math.max(1, window.innerWidth);
    const h = Math.max(1, window.innerHeight);
    if (bgCanvas.width !== Math.floor(w * dpr) || bgCanvas.height !== Math.floor(h * dpr)) {
      resizeCanvases();
    }
    bgCtx.clearRect(0, 0, w, h);

    // 带当前主题色倾向的深邃底色（避免纯黑死板）
    const pDark = [
      Math.round(currentPrimary[0] * 0.22 + 8),
      Math.round(currentPrimary[1] * 0.22 + 11),
      Math.round(currentPrimary[2] * 0.24 + 20)
    ];
    const sDark = [
      Math.round(currentSecondary[0] * 0.20 + 7),
      Math.round(currentSecondary[1] * 0.18 + 9),
      Math.round(currentSecondary[2] * 0.24 + 18)
    ];
    const base = bgCtx.createLinearGradient(0, 0, w, h);
    base.addColorStop(0, rgba(pDark, 1));
    base.addColorStop(0.55, "#0b1122");
    base.addColorStop(1, rgba(sDark, 1));
    bgCtx.fillStyle = base;
    bgCtx.fillRect(0, 0, w, h);

    const px = mouseX * 36;
    const py = mouseY * 26;
    const glowBoost = 1 + bass * 0.32;

    bgCtx.save();
    bgCtx.globalCompositeOperation = "screen";

    if (state.bgStyle === "silk" || state.bgStyle === "aurora") {
      const layers = state.bgStyle === "aurora" ? 4 : 3;
      for (let i = 0; i < layers; i++) {
        const t = phase * (0.28 + i * 0.08) + i * 2.1;
        const cx = w * (0.24 + 0.52 * (0.5 + 0.5 * Math.sin(t))) + px * (0.4 + i * 0.25);
        const cy = h * (0.22 + 0.56 * (0.5 + 0.5 * Math.cos(t * 0.78 + i))) + py * (0.4 + i * 0.2);
        const radius = Math.max(w, h) * (0.42 + 0.08 * i) * (1 + bass * 0.14);
        const grad = bgCtx.createRadialGradient(cx, cy, 0, cx, cy, radius);
        const col = i % 2 === 0 ? currentPrimary : currentSecondary;
        grad.addColorStop(0, rgba(col, Math.min(0.85, (state.bgStyle === "aurora" ? 0.58 : 0.52) * glowBoost)));
        grad.addColorStop(0.45, rgba(col, Math.min(0.45, 0.22 * glowBoost)));
        grad.addColorStop(1, "rgba(0,0,0,0)");
        bgCtx.fillStyle = grad;
        bgCtx.fillRect(0, 0, w, h);
      }
      if (state.bgStyle === "aurora") {
        for (let b = 0; b < 3; b++) {
          bgCtx.beginPath();
          const yBase = h * (0.26 + b * 0.14);
          bgCtx.moveTo(0, yBase);
          for (let x = 0; x <= w; x += 48) {
            const wave = Math.sin(x * 0.0032 + phase * (0.45 + b * 0.1) + b) * (46 + bass * 26);
            bgCtx.lineTo(x, yBase + wave);
          }
          bgCtx.lineTo(w, 0);
          bgCtx.lineTo(0, 0);
          bgCtx.closePath();
          const g = bgCtx.createLinearGradient(0, yBase - 110, 0, yBase + 150);
          g.addColorStop(0, "rgba(0,0,0,0)");
          g.addColorStop(0.5, rgba(b % 2 === 0 ? currentPrimary : currentSecondary, 0.28 + bass * 0.12));
          g.addColorStop(1, "rgba(0,0,0,0)");
          bgCtx.fillStyle = g;
          bgCtx.fill();
        }
      }
    } else if (state.bgStyle === "nebula") {
      for (let i = 0; i < 5; i++) {
        const a = phase * 0.16 + (i * Math.PI * 2) / 5;
        const cx = w * 0.5 + Math.cos(a) * w * 0.24 + px * 0.5;
        const cy = h * 0.46 + Math.sin(a * 1.3) * h * 0.2 + py * 0.5;
        const r = Math.min(w, h) * (0.48 + (i % 2) * 0.16) * (1 + bass * 0.12);
        const grad = bgCtx.createRadialGradient(cx, cy, 0, cx, cy, r);
        grad.addColorStop(0, rgba(i % 2 === 0 ? currentPrimary : currentSecondary, Math.min(0.85, 0.48 * glowBoost)));
        grad.addColorStop(0.5, rgba(i % 2 === 0 ? currentPrimary : currentSecondary, 0.16));
        grad.addColorStop(1, "rgba(0,0,0,0)");
        bgCtx.fillStyle = grad;
        bgCtx.fillRect(0, 0, w, h);
      }
    } else if (state.bgStyle === "waves") {
      const gradBg = bgCtx.createRadialGradient(w * 0.5 + px, h * 0.34 + py, 0, w * 0.5, h * 0.5, Math.max(w, h) * 0.78);
      gradBg.addColorStop(0, rgba(currentPrimary, 0.54));
      gradBg.addColorStop(0.55, rgba(currentSecondary, 0.22));
      gradBg.addColorStop(1, "rgba(0,0,0,0)");
      bgCtx.fillStyle = gradBg;
      bgCtx.fillRect(0, 0, w, h);

      for (let i = 0; i < 4; i++) {
        bgCtx.beginPath();
        const yBase = h * (0.48 + i * 0.12);
        bgCtx.moveTo(0, h);
        for (let x = 0; x <= w; x += 40) {
          const y = yBase
            + Math.sin(x * 0.004 + phase * (0.6 + i * 0.14) + i * 1.4) * (28 + i * 8 + bass * 22);
          bgCtx.lineTo(x, y);
        }
        bgCtx.lineTo(w, h);
        bgCtx.closePath();
        bgCtx.fillStyle = rgba(i % 2 === 0 ? currentPrimary : currentSecondary, 0.22 + (3 - i) * 0.05);
        bgCtx.fill();
      }
    } else {
      const grad = bgCtx.createLinearGradient(0, 0, w, h);
      grad.addColorStop(0, rgba(currentPrimary, Math.min(0.85, 0.68 + bass * 0.12)));
      grad.addColorStop(0.5, rgba(pDark, 0.72));
      grad.addColorStop(1, rgba(currentSecondary, Math.min(0.85, 0.66 + bass * 0.12)));
      bgCtx.fillStyle = grad;
      bgCtx.fillRect(0, 0, w, h);
    }

    bgCtx.restore();

    // 浮动粒子
    if (particles.length > 0) {
      for (const p of particles) {
        p.x += p.vx * dt;
        p.y += p.vy * dt * (1 + bass * 0.9);
        if (p.y < -0.02) { p.y = 1.02; p.x = Math.random(); }
        if (p.x < -0.02) p.x = 1.02;
        if (p.x > 1.02) p.x = -0.02;
        const sx = p.x * w + mouseX * 28 * p.depth;
        const sy = p.y * h + mouseY * 22 * p.depth;
        bgCtx.beginPath();
        bgCtx.arc(sx, sy, p.r * (1 + bass * 0.35), 0, Math.PI * 2);
        bgCtx.fillStyle = rgba(currentPrimary, p.alpha * (0.75 + bass * 0.25));
        bgCtx.fill();
      }
    }
  }

  // 频谱绘制
  function drawSpectrum() {
    const rect = specCanvas.getBoundingClientRect();
    const w = rect.width;
    const h = rect.height;
    specCtx.clearRect(0, 0, w, h);
    if (state.spectrumStyle === "off" || w <= 0 || h <= 0) return;

    const scaleH = clamp(state.spectrumHeight, 30, 100) / 100;
    const maxH = h * scaleH;
    const gap = w / BAR_COUNT;
    const barW = Math.max(3, gap * 0.56);

    const grad = specCtx.createLinearGradient(0, h, 0, h - maxH);
    grad.addColorStop(0, rgba(currentPrimary, 0.85));
    grad.addColorStop(1, rgba(currentSecondary, 0.92));
    specCtx.fillStyle = grad;
    specCtx.strokeStyle = grad;

    if (state.spectrumStyle === "bars") {
      for (let i = 0; i < BAR_COUNT; i++) {
        const val = smoothBars[i];
        const bh = Math.max(3, val * maxH);
        const x = i * gap + (gap - barW) * 0.5;
        specCtx.beginPath();
        specCtx.roundRect(x, h - bh, barW, bh, 3);
        specCtx.fill();
      }
    } else if (state.spectrumStyle === "mirrored") {
      const cy = h * 0.5;
      for (let i = 0; i < BAR_COUNT; i++) {
        const val = smoothBars[i];
        const bh = Math.max(3, val * maxH);
        const x = i * gap + (gap - barW) * 0.5;
        specCtx.beginPath();
        specCtx.roundRect(x, cy - bh * 0.5, barW, bh, 3);
        specCtx.fill();
      }
    } else if (state.spectrumStyle === "wave") {
      specCtx.lineWidth = 2.6;
      specCtx.beginPath();
      for (let i = 0; i < BAR_COUNT; i++) {
        const x = (i / (BAR_COUNT - 1)) * w;
        const y = h - 4 - smoothBars[i] * maxH;
        if (i === 0) specCtx.moveTo(x, y);
        else specCtx.lineTo(x, y);
      }
      specCtx.stroke();
    } else if (state.spectrumStyle === "dots") {
      for (let i = 0; i < BAR_COUNT; i++) {
        const x = i * gap + gap * 0.5;
        const y = h - 6 - smoothBars[i] * maxH;
        specCtx.beginPath();
        specCtx.arc(x, y, Math.max(2.6, barW * 0.34), 0, Math.PI * 2);
        specCtx.fill();
      }
    }
  }

  function pushLighting(now) {
    if (!state.lightingSync) return;
    if (!window.dradio || !window.dradio.lighting || !window.dradio.lighting.isAvailable()) return;
    if (now - lastLedMs < 85) return;
    lastLedMs = now;
    const boost = 0.72 + bass * 0.45;
    const r = clamp(Math.round(currentPrimary[0] * boost), 0, 255);
    const g = clamp(Math.round(currentPrimary[1] * boost), 0, 255);
    const b = clamp(Math.round(currentPrimary[2] * boost), 0, 255);
    window.dradio.lighting.setColor([r, g, b]);
  }

  function frame(now) {
    rafId = 0;
    if (paused) return;

    const dt = Math.min(0.05, Math.max(0.001, (now - lastTime) / 1000));
    lastTime = now;
    phase += dt;

    // 颜色与鼠标视差平滑插值
    const lerp = Math.min(1, dt * 3.5);
    for (let i = 0; i < 3; i++) {
      currentPrimary[i] += (targetPrimary[i] - currentPrimary[i]) * lerp;
      currentSecondary[i] += (targetSecondary[i] - currentSecondary[i]) * lerp;
    }
    const mx = state.mouseParallax ? targetMouseX : 0;
    const my = state.mouseParallax ? targetMouseY : 0;
    mouseX += (mx - mouseX) * Math.min(1, dt * 6);
    mouseY += (my - mouseY) * Math.min(1, dt * 6);

    if (state.playerStyle !== "hidden") {
      playerCard.style.transform = `translate3d(${(mouseX * 14).toFixed(2)}px, ${(mouseY * 10).toFixed(2)}px, 0)`;
    }

    // 频谱平滑 + 无音频时的轻呼吸律动
    let energy = 0;
    let lowSum = 0;
    for (let i = 0; i < BAR_COUNT; i++) energy += rawBars[i];
    for (let i = 0; i < BAR_COUNT; i++) {
      const target = energy > 0.02
        ? rawBars[i]
        : 0.06 + 0.05 * Math.sin(phase * 1.9 + i * 0.28);
      const speed = target > smoothBars[i] ? 16 : 7;
      smoothBars[i] += (target - smoothBars[i]) * Math.min(1, dt * speed);
      if (i < 8) lowSum += smoothBars[i];
    }
    bass = clamp((lowSum / 8) * 1.35, 0, 1);

    applyCssPalette();
    drawBackground(dt);
    drawSpectrum();
    updateProgressUi();
    pushLighting(now);

    rafId = requestAnimationFrame(frame);
  }

  function startLoop() {
    if (paused || rafId) return;
    lastTime = performance.now();
    rafId = requestAnimationFrame(frame);
  }

  function stopLoop() {
    if (rafId) {
      cancelAnimationFrame(rafId);
      rafId = 0;
    }
  }

  function renderOnce() {
    applyCssPalette();
    drawBackground(0);
    drawSpectrum();
    updateProgressUi();
  }

  // 属性更新与双向同步
  function setPatch(patch, pushToHost = true) {
    Object.assign(state, patch);
    applyUiState();
    if (paused || "colorSource" in patch || "schemecolor" in patch) {
      currentPrimary = [...targetPrimary];
      currentSecondary = [...targetSecondary];
    }
    renderOnce();
    renderSettingsPanel();
    if (pushToHost && window.dradio && typeof window.dradio.setProperties === "function") {
      window.dradio.setProperties(patch);
    }
  }

  function renderSettingsPanel() {
    if (settingsPanel.hidden) return;
    panelBody.innerHTML = "";
    const fields = TAB_SCHEMA[activeTab] || [];

    for (const field of fields) {
      const row = document.createElement("div");
      if (field.type === "bool") {
        row.className = "control-row inline";
        const label = document.createElement("span");
        label.className = "control-label-line";
        label.textContent = field.label;

        const toggle = document.createElement("button");
        toggle.type = "button";
        toggle.className = `toggle-switch${state[field.key] ? " on" : ""}`;
        toggle.addEventListener("click", () => setPatch({ [field.key]: !state[field.key] }));

        row.append(label, toggle);
      } else if (field.type === "select") {
        row.className = "control-row";
        const label = document.createElement("span");
        label.className = "control-label-line";
        label.textContent = field.label;

        const select = document.createElement("select");
        select.className = "control-select";
        for (const [val, text] of field.options) {
          const opt = document.createElement("option");
          opt.value = val;
          opt.textContent = text;
          opt.selected = state[field.key] === val;
          select.appendChild(opt);
        }
        select.addEventListener("change", () => setPatch({ [field.key]: select.value }));

        row.append(label, select);
      } else if (field.type === "slider") {
        row.className = "control-row";
        const top = document.createElement("div");
        top.className = "control-label-line";
        const label = document.createElement("span");
        label.textContent = field.label;
        const valText = document.createElement("span");
        valText.className = "control-value";
        valText.textContent = String(state[field.key]);
        top.append(label, valText);

        const line = document.createElement("div");
        line.className = "slider-line";
        const minus = document.createElement("button");
        minus.type = "button";
        minus.className = "step-btn";
        minus.textContent = "−";
        const range = document.createElement("input");
        range.type = "range";
        range.className = "control-range";
        range.min = String(field.min);
        range.max = String(field.max);
        range.step = String(field.step || 1);
        range.value = String(state[field.key]);
        const plus = document.createElement("button");
        plus.type = "button";
        plus.className = "step-btn";
        plus.textContent = "+";

        const applyNum = (next) => {
          const clamped = clamp(Number(next), field.min, field.max);
          setPatch({ [field.key]: clamped });
        };
        minus.addEventListener("click", () => applyNum(Number(state[field.key]) - (field.step || 1)));
        plus.addEventListener("click", () => applyNum(Number(state[field.key]) + (field.step || 1)));
        range.addEventListener("input", () => {
          state[field.key] = Number(range.value);
          valText.textContent = range.value;
          applyUiState();
        });
        range.addEventListener("change", () => setPatch({ [field.key]: Number(range.value) }));

        line.append(minus, range, plus);
        row.append(top, line);
      } else if (field.type === "file") {
        row.className = "control-row inline";
        const label = document.createElement("span");
        label.className = "control-label-line";
        label.textContent = field.label;

        const actions = document.createElement("div");
        actions.style.display = "flex";
        actions.style.gap = "6px";

        const pickBtn = document.createElement("button");
        pickBtn.type = "button";
        pickBtn.className = "text-btn";
        pickBtn.style.border = "1px solid rgba(255,255,255,0.18)";
        pickBtn.textContent = state[field.key] ? "更换" : "选择";
        pickBtn.addEventListener("click", async () => {
          if (!window.dradio || typeof window.dradio.pickFile !== "function") return;
          const file = await window.dradio.pickFile({ accept: "media" });
          if (file && file.url) setPatch({ [field.key]: file.url });
        });

        actions.appendChild(pickBtn);
        if (state[field.key]) {
          const clearBtn = document.createElement("button");
          clearBtn.type = "button";
          clearBtn.className = "text-btn";
          clearBtn.textContent = "清除";
          clearBtn.addEventListener("click", () => setPatch({ [field.key]: "" }));
          actions.appendChild(clearBtn);
        }

        row.append(label, actions);
      } else if (field.type === "color") {
        row.className = "control-row inline";
        const label = document.createElement("span");
        label.className = "control-label-line";
        label.textContent = field.label;

        const input = document.createElement("input");
        input.type = "color";
        input.className = "control-color";
        input.value = rgbToHex(parseColorString(state[field.key]) || PRESETS.cyan.primary);
        input.addEventListener("input", () => {
          const rgb = parseColorString(input.value);
          if (!rgb) return;
          const packed = `${(rgb[0] / 255).toFixed(3)} ${(rgb[1] / 255).toFixed(3)} ${(rgb[2] / 255).toFixed(3)}`;
          setPatch({ schemecolor: packed, colorSource: "custom" });
        });

        row.append(label, input);
      }
      panelBody.appendChild(row);
    }
  }

  function openSettings() {
    settingsPanel.hidden = false;
    renderSettingsPanel();
  }

  function closeSettings() {
    settingsPanel.hidden = true;
  }

  // 事件绑定
  settingsBtn.addEventListener("click", () => settingsPanel.hidden ? openSettings() : closeSettings());
  floatingSettingsBtn.addEventListener("click", () => settingsPanel.hidden ? openSettings() : closeSettings());
  closeSettingsBtn.addEventListener("click", closeSettings);

  for (const btn of tabBtns) {
    btn.addEventListener("click", () => {
      activeTab = btn.dataset.tab || "bg";
      for (const b of tabBtns) b.classList.toggle("active", b === btn);
      renderSettingsPanel();
    });
  }

  resetTabBtn.addEventListener("click", () => {
    const patch = {};
    for (const f of TAB_SCHEMA[activeTab] || []) patch[f.key] = DEFAULTS[f.key];
    setPatch(patch);
  });

  resetAllBtn.addEventListener("click", () => setPatch({ ...DEFAULTS }));

  window.addEventListener("resize", resizeCanvases);
  window.addEventListener("mousemove", (e) => {
    targetMouseX = (e.clientX / Math.max(1, window.innerWidth) - 0.5) * 2;
    targetMouseY = (e.clientY / Math.max(1, window.innerHeight) - 0.5) * 2;
  });

  // 桌面双向播控（dradio.playback）
  prevBtn.addEventListener("click", () => {
    if (window.dradio && window.dradio.playback) window.dradio.playback.previous();
  });
  playPauseBtn.addEventListener("click", () => {
    if (window.dradio && window.dradio.playback) window.dradio.playback.playPause();
  });
  nextBtn.addEventListener("click", () => {
    if (window.dradio && window.dradio.playback) window.dradio.playback.next();
  });
  progressTrack.addEventListener("click", (e) => {
    const dur = Math.max(0, Number(media.duration) || 0);
    if (dur <= 0 || !media.canSeek || !window.dradio || !window.dradio.playback) return;
    const rect = progressTrack.getBoundingClientRect();
    const ratio = clamp((e.clientX - rect.left) / Math.max(1, rect.width), 0, 1);
    const target = ratio * dur;
    const currentPos = typeof window.dradio.getPosition === "function"
      ? Math.max(0, Number(window.dradio.getPosition()) || 0)
      : Math.max(0, Number(media.position) || 0);
    if (target < currentPos && !media.canSeekBackward) return;
    window.dradio.playback.seek(target);
  });

  // 接入次元电台 window.dradio 桥（普通浏览器打开也能正常运行）
  if (window.dradio) {
    if (panelVersion && typeof window.dradio.getProject === "function") {
      const info = window.dradio.getProject();
      if (info && typeof info === "object") {
        const parts = [
          info.author || "",
          info.version ? `v${info.version}` : "",
          info.date || ""
        ].filter(Boolean);
        if (parts.length > 0) panelVersion.textContent = parts.join(" · ");
      }
    }

    window.dradio.onProperties((props) => {
      if (!props || typeof props !== "object") return;
      const patch = {};
      for (const key of Object.keys(DEFAULTS)) {
        if (Object.prototype.hasOwnProperty.call(props, key) && props[key] !== undefined) {
          patch[key] = props[key];
        }
      }
      if (Object.keys(patch).length > 0) setPatch(patch, false);
    });

    window.dradio.onMedia((m) => {
      if (!m || typeof m !== "object") return;
      media.enabled = Boolean(m.enabled);
      media.title = m.title || "";
      media.artist = m.artist || "";
      media.album = m.album || "";
      media.artwork = m.artwork || "";
      media.primaryHex = (m.colors && m.colors.primary) || "";
      media.secondaryHex = (m.colors && m.colors.secondary) || "";
      media.workName = (m.work && m.work.name) || "";
      media.playing = Boolean(m.playing);
      media.canSeek = Boolean(m.canSeek);
      media.canSeekBackward = Boolean(m.canSeekBackward);
      media.position = Number(m.position) || 0;
      media.duration = Number(m.duration) || 0;
      media.lastSyncMs = performance.now();
      applyMediaUi();
    });

    if (typeof window.dradio.onLyrics === "function") {
      window.dradio.onLyrics((l) => {
        if (!l || !l.hasLyrics || !l.text) {
          lyricPlaying = false;
          withCardResize(() => {
            activeLyricRoma = "";
            applyLyricRoma();
            renderLyricLine("", []);
            lyricTrans.textContent = "";
          });
          return;
        }
        lyricPlaying = Boolean(l.playing);
        lyricAnchorPos = Number(l.position) || 0;
        lyricAnchorPerf = performance.now();
        withCardResize(() => {
          activeLyricRoma = l.romanization || "";
          applyLyricRoma();
          renderLyricLine(l.text, l.words);
          lyricTrans.textContent = l.translation || "";
        });
      });
    }

    window.dradio.onAudio((samples) => {
      if (!Array.isArray(samples) || samples.length === 0) return;
      const half = Math.floor(samples.length / 2);
      const count = half > 0 ? half : samples.length;
      for (let i = 0; i < BAR_COUNT; i++) {
        const idx = Math.floor((i / BAR_COUNT) * count);
        const l = Number(samples[idx]) || 0;
        const r = half > 0 ? (Number(samples[half + idx]) || 0) : l;
        rawBars[i] = clamp(Math.sqrt((l + r) * 0.5) * 1.15, 0, 1);
      }
    });

    window.dradio.onPaused((isPaused) => {
      paused = Boolean(isPaused);
      vinylDisc.classList.toggle("spinning", media.playing && !paused);
      if (bgVideo.classList.contains("active")) {
        if (paused) bgVideo.pause();
        else bgVideo.play().catch(() => {});
      }
      if (paused) stopLoop();
      else startLoop();
    });
  }

  resizeCanvases();
  updateClock();
  setInterval(updateClock, 1000 * 15);
  applyUiState();
  currentPrimary = [...targetPrimary];
  currentSecondary = [...targetSecondary];
  applyMediaUi();
  renderOnce();
  startLoop();
})();

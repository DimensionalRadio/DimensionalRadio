using System.Text.Json.Nodes;

namespace DimensionalRadio.Core.Wallpaper;

/// <summary>
/// 次元电台自己的网页壁纸脚本桥：所有网页在页面脚本运行前注入 window.dradio。
/// 普通 HTML 和 Wallpaper Engine 项目都能直接拿媒体、封面、频谱、属性和暂停状态；
/// WE 那套接口由 WeShimScript 另行注入，两边互不影响。
/// </summary>
internal static class DradioBridgeScript
{
    public static string Build(JsonObject? properties, bool lightingEnabled, WeWebProject? project = null)
    {
        var propertiesJson = (properties ?? new JsonObject()).ToJsonString();
        var projectJson = new JsonObject
        {
            ["title"] = project?.Title ?? string.Empty,
            ["author"] = project?.Author ?? string.Empty,
            ["version"] = project?.Version ?? string.Empty,
            ["date"] = project?.Date ?? string.Empty,
            ["description"] = project?.Description ?? string.Empty
        }.ToJsonString();
        var lighting = lightingEnabled ? "true" : "false";
        return $$"""
            (() => {
                if (window.__dradioBridge) return;
                window.__dradioBridge = true;

                const host = window.chrome && window.chrome.webview;
                const send = (payload) => {
                    try {
                        if (host && typeof host.postMessage === 'function') host.postMessage(payload);
                    } catch (_) {}
                };
                const clone = (value) => {
                    try { return JSON.parse(JSON.stringify(value)); } catch (_) { return value; }
                };
                const call = (fn, arg) => {
                    if (typeof fn !== 'function') return;
                    try { fn(arg); } catch (error) { setTimeout(() => { throw error; }, 0); }
                };

                const userDefinitions = {{propertiesJson}};
                const userValues = {};
                const unwrapDefinitions = (source) => {
                    const result = {};
                    if (!source || typeof source !== 'object') return result;
                    for (const key of Object.keys(source)) {
                        const item = source[key];
                        result[key] = item && typeof item === 'object' && Object.prototype.hasOwnProperty.call(item, 'value')
                            ? item.value
                            : item;
                    }
                    return result;
                };
                Object.assign(userValues, unwrapDefinitions(userDefinitions));
                const general = { fps: 30, language: 'zh-cn', isWallpaper: true };
                const projectInfo = {{projectJson}};
                let paused = false;
                let lightingEnabled = {{lighting}};
                const media = {
                    enabled: false,
                    title: '',
                    artist: '',
                    album: '',
                    albumArtist: '',
                    artwork: '',
                    colors: { primary: '', secondary: '', tertiary: '', text: '', highContrast: '' },
                    playbackState: 0,
                    playing: false,
                    canSeek: false,
                    canSeekBackward: false,
                    position: 0,
                    duration: 0,
                    positionMs: 0,
                    durationMs: 0,
                    updatedAt: 0,
                    work: null
                };
                let lastTimelinePerf = 0;
                const lyrics = {
                    hasLyrics: false,
                    playing: false,
                    text: '',
                    translation: '',
                    romanization: '',
                    lineElapsed: 0,
                    lineDuration: 0,
                    position: 0,
                    activeIndex: -1,
                    lines: [],
                    words: []
                };

                const propertyListeners = [];
                const mediaListeners = [];
                const lyricsListeners = [];
                const audioListeners = [];
                const pausedListeners = [];
                const lightingListeners = [];
                const pendingFilePicks = new Map();
                let lastPageErrorAt = 0;
                const reportPageError = (kind, rawMessage) => {
                    const now = Date.now();
                    if (now - lastPageErrorAt < 5000) return;
                    lastPageErrorAt = now;
                    const message = String(rawMessage || '').slice(0, 200);
                    send({ type: 'dradio.bridge.pageError', kind, message });
                };
                window.addEventListener('error', (event) => {
                    const msg = (event && event.message) || (event && event.error && event.error.message) || 'Script error';
                    reportPageError('error', msg);
                });
                window.addEventListener('unhandledrejection', (event) => {
                    const reason = event && event.reason;
                    const msg = (reason && reason.message) || String(reason || 'Unhandled rejection');
                    reportPageError('unhandledrejection', msg);
                });
                let nextFilePickId = 1;
                let mediaRequested = false;
                let lyricsRequested = false;
                let audioRequested = false;

                const requestLyrics = () => {
                    if (lyricsRequested) return;
                    lyricsRequested = true;
                    send({ type: 'dradio.bridge.media', kind: 'lyrics', active: true });
                };
                const lyricsSnapshot = () => ({
                    hasLyrics: lyrics.hasLyrics,
                    playing: lyrics.playing,
                    text: lyrics.text,
                    translation: lyrics.translation,
                    romanization: lyrics.romanization,
                    lineElapsed: lyrics.lineElapsed,
                    lineDuration: lyrics.lineDuration,
                    position: lyrics.position,
                    activeIndex: lyrics.activeIndex,
                    lines: clone(lyrics.lines),
                    words: clone(lyrics.words)
                });
                const emitLyrics = () => {
                    const snapshot = lyricsSnapshot();
                    for (const fn of lyricsListeners.slice()) call(fn, clone(snapshot));
                };

                const requestMedia = () => {
                    if (mediaRequested) return;
                    mediaRequested = true;
                    for (const kind of ['status', 'properties', 'thumbnail', 'playback', 'timeline']) {
                        send({ type: 'dradio.bridge.media', kind, active: true });
                    }
                };
                const requestAudio = () => {
                    if (audioRequested) return;
                    audioRequested = true;
                    send({ type: 'dradio.bridge.audio', active: true });
                };
                const mediaSnapshot = () => ({
                    enabled: media.enabled,
                    title: media.title,
                    artist: media.artist,
                    album: media.album,
                    albumArtist: media.albumArtist,
                    artwork: media.artwork,
                    colors: {
                        primary: media.colors.primary,
                        secondary: media.colors.secondary,
                        tertiary: media.colors.tertiary,
                        text: media.colors.text,
                        highContrast: media.colors.highContrast
                    },
                    playbackState: media.playbackState,
                    playing: media.playing,
                    position: media.position,
                    duration: media.duration,
                    positionMs: media.positionMs,
                    durationMs: media.durationMs,
                    updatedAt: media.updatedAt,
                    work: media.work ? { name: media.work.name, kind: media.work.kind } : null
                });
                const emitProperties = () => {
                    const snapshot = clone(userValues);
                    for (const fn of propertyListeners.slice()) call(fn, clone(snapshot));
                };
                const setProperties = (patch) => {
                    if (!patch || typeof patch !== 'object' || Array.isArray(patch)) return false;
                    const changed = {};
                    let count = 0;
                    for (const key of Object.keys(patch)) {
                        if (!Object.prototype.hasOwnProperty.call(userDefinitions, key)) continue;
                        const value = patch[key];
                        if (value === undefined || typeof value === 'function') continue;
                        if (JSON.stringify(userValues[key]) === JSON.stringify(value)) continue;
                        userValues[key] = value;
                        changed[key] = clone(value);
                        count++;
                    }
                    if (count === 0) return false;
                    emitProperties();
                    send({ type: 'dradio.bridge.setProperties', values: changed });
                    return true;
                };
                const emitMedia = () => {
                    for (const fn of mediaListeners.slice()) call(fn, mediaSnapshot());
                };
                const subscribe = (list, callback) => {
                    list.push(callback);
                    return () => {
                        const index = list.indexOf(callback);
                        if (index >= 0) list.splice(index, 1);
                    };
                };

                const clampByte = (value) => {
                    const number = Number(value);
                    if (!Number.isFinite(number)) return 0;
                    return Math.max(0, Math.min(255, Math.round(number)));
                };
                const normalizeColor = (color) => {
                    if (Array.isArray(color) && color.length >= 3)
                        return { r: clampByte(color[0]), g: clampByte(color[1]), b: clampByte(color[2]) };
                    if (color && typeof color === 'object')
                        return { r: clampByte(color.r), g: clampByte(color.g), b: clampByte(color.b) };
                    if (typeof color === 'number' && Number.isFinite(color)) {
                        const value = color >>> 0;
                        return { r: (value >> 16) & 255, g: (value >> 8) & 255, b: value & 255 };
                    }
                    if (typeof color === 'string') {
                        const match = /^#?([0-9a-f]{6})$/i.exec(color.trim());
                        if (match) {
                            const value = parseInt(match[1], 16);
                            return { r: (value >> 16) & 255, g: (value >> 8) & 255, b: value & 255 };
                        }
                    }
                    return { r: 0, g: 0, b: 0 };
                };
                const encodeRgbData = (imageData, width, height) => {
                    if (typeof imageData !== 'string' || imageData.length === 0) return null;
                    width = Math.floor(Number(width));
                    height = Math.floor(Number(height));
                    if (!Number.isFinite(width) || !Number.isFinite(height) || width <= 0 || height <= 0) return null;
                    const total = width * height;
                    const maxPixels = 40000;
                    let outWidth = width, outHeight = height;
                    if (total > maxPixels) {
                        const scale = Math.sqrt(maxPixels / total);
                        outWidth = Math.max(1, Math.floor(width * scale));
                        outHeight = Math.max(1, Math.floor(height * scale));
                    }
                    if (imageData.length < width * height * 3) return null;
                    const bytes = new Uint8Array(outWidth * outHeight * 3);
                    let write = 0;
                    for (let y = 0; y < outHeight; y++) {
                        const sy = outHeight === height ? y : Math.min(height - 1, Math.floor(y * height / outHeight));
                        for (let x = 0; x < outWidth; x++) {
                            const sx = outWidth === width ? x : Math.min(width - 1, Math.floor(x * width / outWidth));
                            const source = (sy * width + sx) * 3;
                            bytes[write++] = imageData.charCodeAt(source) & 255;
                            bytes[write++] = imageData.charCodeAt(source + 1) & 255;
                            bytes[write++] = imageData.charCodeAt(source + 2) & 255;
                        }
                    }
                    let binary = '';
                    const chunk = 0x8000;
                    for (let i = 0; i < bytes.length; i += chunk)
                        binary += String.fromCharCode.apply(null, bytes.subarray(i, i + chunk));
                    try { return { data: btoa(binary), width: outWidth, height: outHeight }; } catch (_) { return null; }
                };
                let pendingLed = null;
                let ledTimer = 0;
                const flushLed = () => {
                    ledTimer = 0;
                    if (!lightingEnabled || !pendingLed) return;
                    const payload = pendingLed;
                    pendingLed = null;
                    send(payload);
                };
                const queueLed = (payload) => {
                    if (!lightingEnabled) return;
                    pendingLed = payload;
                    if (!ledTimer) ledTimer = setTimeout(flushLed, 33);
                };
                const emitLighting = () => {
                    for (const fn of lightingListeners.slice()) call(fn, lightingEnabled);
                };
                window.__dradioSetLighting = (enabled) => {
                    enabled = !!enabled;
                    if (lightingEnabled === enabled) return;
                    lightingEnabled = enabled;
                    emitLighting();
                };

                if (host && typeof host.addEventListener === 'function') {
                    host.addEventListener('message', (event) => {
                        const msg = event && event.data;
                        if (!msg || typeof msg !== 'object') return;

                        if (msg.kind === 'paused') {
                            paused = !!msg.paused;
                            for (const fn of pausedListeners.slice()) call(fn, paused);
                            return;
                        }

                        if (msg.kind === 'audio') {
                            if (!paused && Array.isArray(msg.data)) {
                                for (const fn of audioListeners.slice()) call(fn, msg.data);
                            }
                            return;
                        }

                        if (msg.kind === 'properties') {
                            if (!msg.data || typeof msg.data !== 'object') return;
                            let changed = false;
                            for (const key of Object.keys(msg.data)) {
                                const definition = msg.data[key];
                                if (definition && typeof definition === 'object') userDefinitions[key] = definition;
                                const next = definition && typeof definition === 'object' &&
                                    Object.prototype.hasOwnProperty.call(definition, 'value')
                                    ? definition.value
                                    : definition;
                                if (JSON.stringify(userValues[key]) !== JSON.stringify(next)) changed = true;
                                userValues[key] = next;
                            }
                            if (changed) emitProperties();
                            return;
                        }

                        if (msg.kind === 'pickFileResult' && typeof msg.requestId === 'number') {
                            const entry = pendingFilePicks.get(msg.requestId);
                            if (entry) {
                                pendingFilePicks.delete(msg.requestId);
                                clearTimeout(entry.timer);
                                entry.resolve(msg.file || null);
                            }
                            return;
                        }

                        if (msg.kind === 'lyricsLines') {
                            lyrics.lines = Array.isArray(msg.lines) ? msg.lines : [];
                            return;
                        }

                        if (msg.kind === 'lyrics' && msg.data && typeof msg.data === 'object') {
                            const l = msg.data;
                            lyrics.hasLyrics = !!l.hasLyrics;
                            lyrics.playing = !!l.playing;
                            lyrics.text = l.text || '';
                            lyrics.translation = l.translation || '';
                            lyrics.romanization = l.romanization || '';
                            lyrics.lineElapsed = Number(l.lineElapsed) || 0;
                            lyrics.lineDuration = Number(l.lineDuration) || 0;
                            lyrics.position = Number(l.position) || 0;
                            lyrics.activeIndex = typeof l.activeIndex === 'number' ? l.activeIndex : -1;
                            lyrics.words = Array.isArray(l.words) ? l.words : [];
                            emitLyrics();
                            return;
                        }

                        if (msg.kind !== 'media' || !msg.data || typeof msg.data !== 'object') return;
                        const data = msg.data;
                        switch (msg.media) {
                            case 'status':
                                media.enabled = !!data.enabled;
                                break;
                            case 'properties':
                                media.title = data.title || '';
                                media.artist = data.artist || '';
                                media.album = data.albumTitle || '';
                                media.albumArtist = data.albumArtist || '';
                                media.work = data.workName ? { name: data.workName, kind: data.workKind || '' } : null;
                                break;
                            case 'thumbnail':
                                media.artwork = data.thumbnail || '';
                                media.colors = {
                                    primary: data.primaryColor || '',
                                    secondary: data.secondaryColor || '',
                                    tertiary: data.tertiaryColor || '',
                                    text: data.textColor || '',
                                    highContrast: data.highContrastColor || ''
                                };
                                break;
                            case 'playback':
                                media.playbackState = typeof data.state === 'number' ? data.state : 0;
                                media.playing = media.playbackState === 1;
                                media.canSeek = !!data.canSeek;
                                media.canSeekBackward = !!data.canSeekBackward;
                                break;
                            case 'timeline':
                                media.position = Number(data.position) || 0;
                                media.duration = Number(data.duration) || 0;
                                media.positionMs = Number(data.positionMs) || Math.round(media.position * 1000);
                                media.durationMs = Number(data.durationMs) || Math.round(media.duration * 1000);
                                media.updatedAt = Date.now();
                                lastTimelinePerf = performance.now();
                                break;
                            default:
                                return;
                        }
                        emitMedia();
                    });
                }

                const getCurrentPosition = () => {
                    if (media.playing && !paused && media.duration > 0 && lastTimelinePerf > 0) {
                        return Math.min(media.duration, media.position + Math.max(0, (performance.now() - lastTimelinePerf) / 1000));
                    }
                    return media.position;
                };

                const api = {
                    version: '1.3.0',
                    isWallpaper: () => true,
                    ready: (callback) => {
                        const run = () => { if (typeof callback === 'function') setTimeout(() => call(callback), 0); };
                        if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', run, { once: true });
                        else run();
                    },
                    getGeneral: () => clone(general),
                    getProject: () => clone(projectInfo),
                    getProperties: () => clone(userValues),
                    getProperty: (key) => clone(userValues[key]),
                    setProperty: (key, value) => setProperties({ [key]: value }),
                    setProperties: (patch) => setProperties(patch),
                    onProperties: (callback) => {
                        if (typeof callback !== 'function') return () => {};
                        const off = subscribe(propertyListeners, callback);
                        setTimeout(() => call(callback, clone(userValues)), 0);
                        return off;
                    },
                    getMedia: () => mediaSnapshot(),
                    getPosition: () => getCurrentPosition(),
                    onMedia: (callback) => {
                        if (typeof callback !== 'function') return () => {};
                        const off = subscribe(mediaListeners, callback);
                        requestMedia();
                        setTimeout(() => call(callback, mediaSnapshot()), 0);
                        return off;
                    },
                    getLyrics: () => lyricsSnapshot(),
                    onLyrics: (callback) => {
                        if (typeof callback !== 'function') return () => {};
                        const off = subscribe(lyricsListeners, callback);
                        requestLyrics();
                        setTimeout(() => call(callback, lyricsSnapshot()), 0);
                        return off;
                    },
                    onAudio: (callback) => {
                        if (typeof callback !== 'function') return () => {};
                        requestAudio();
                        return subscribe(audioListeners, callback);
                    },
                    getPaused: () => paused,
                    onPaused: (callback) => {
                        if (typeof callback !== 'function') return () => {};
                        const off = subscribe(pausedListeners, callback);
                        setTimeout(() => call(callback, paused), 0);
                        return off;
                    },
                    playback: Object.freeze({
                        playPause: () => send({ type: 'dradio.bridge.playback', action: 'playPause' }),
                        next: () => send({ type: 'dradio.bridge.playback', action: 'next' }),
                        previous: () => send({ type: 'dradio.bridge.playback', action: 'previous' }),
                        seek: (seconds) => {
                            const value = Number(seconds);
                            if (!Number.isFinite(value) || value < 0) return;
                            if (!media.canSeek) return;
                            if (value < getCurrentPosition() && !media.canSeekBackward) return;
                            send({ type: 'dradio.bridge.playback', action: 'seek', seconds: value });
                        }
                    }),
                    pickFile: (options) => new Promise((resolve) => {
                        const rawAccept = options && typeof options === 'object' ? options.accept : 'media';
                        const accept = rawAccept === 'image' || rawAccept === 'video' ? rawAccept : 'media';
                        const requestId = nextFilePickId++;
                        const timer = setTimeout(() => {
                            if (pendingFilePicks.has(requestId)) {
                                pendingFilePicks.delete(requestId);
                                resolve(null);
                            }
                        }, 300000);
                        pendingFilePicks.set(requestId, { resolve, timer });
                        send({ type: 'dradio.bridge.pickFile', requestId, accept });
                    }),
                    lighting: Object.freeze({
                        isAvailable: () => lightingEnabled,
                        onAvailability: (callback) => {
                            if (typeof callback !== 'function') return () => {};
                            const off = subscribe(lightingListeners, callback);
                            setTimeout(() => call(callback, lightingEnabled), 0);
                            return off;
                        },
                        setColor: (color) => {
                            const value = normalizeColor(color);
                            queueLed({ type: 'dradio.bridge.setLighting', op: 'color', r: value.r, g: value.g, b: value.b });
                        },
                        setImageData: (encodedImageData, width, height) => {
                            const image = encodeRgbData(encodedImageData, width, height);
                            if (!image) return;
                            queueLed({ type: 'dradio.bridge.setLighting', op: 'image', data: image.data, width: image.width, height: image.height });
                        }
                    })
                };

                try {
                    Object.defineProperty(window, 'dradio', {
                        value: Object.freeze(api),
                        configurable: false,
                        writable: false
                    });
                } catch (_) {
                    window.dradio = api;
                }
            })();
            """;
    }
}
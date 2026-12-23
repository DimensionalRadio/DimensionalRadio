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
        var propertiesJson = WebPropertyVisibility.ForPage(properties).ToJsonString();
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

                // file 属性只认资产库生成的媒体地址，页面回传本地路径或其他文件一律不接。
                const assetOrigin = 'https://dradio-assets.local/';
                const assetFileNamePattern = /^[0-9a-f]{16,64}\.(?:png|jpe?g|webp|gif|bmp|avif|mp4|webm|mkv|mov|mp3|ogg|wav|m4a|flac)$/i;
                const isMediaAssetUrl = (candidate) => {
                    if (typeof candidate !== 'string' || !candidate.startsWith(assetOrigin)) return false;
                    if (candidate.indexOf('..') >= 0 || candidate.indexOf('\\') >= 0) return false;
                    let parsed;
                    try { parsed = new URL(candidate); } catch (_) { return false; }
                    if (parsed.protocol !== 'https:' || parsed.hostname.toLowerCase() !== 'dradio-assets.local' ||
                        parsed.username || parsed.password || parsed.port) return false;
                    return assetFileNamePattern.test(parsed.pathname.slice(1));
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
                const propertyType = (key) => {
                    const definition = userDefinitions && userDefinitions[key];
                    return definition && typeof definition === 'object'
                        ? String(definition.type || '').toLowerCase()
                        : '';
                };
                // directory 属性不把本机路径交给页面，选了哪个文件夹只通过变更通知表达，取文件走 randomFile。
                const publicValues = () => {
                    const result = {};
                    for (const key of Object.keys(userValues)) {
                        result[key] = propertyType(key) === 'directory' ? '' : clone(userValues[key]);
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
                    subTitle: '',
                    album: '',
                    albumArtist: '',
                    genres: '',
                    contentType: '',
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
                const errorListeners = [];
                const pendingFilePicks = new Map();
                const pendingRandomFiles = new Map();
                let nextFilePickId = 1;
                let nextRandomFileId = 1;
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
                    subTitle: media.subTitle,
                    album: media.album,
                    albumArtist: media.albumArtist,
                    genres: media.genres,
                    contentType: media.contentType,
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
                    canSeek: media.canSeek,
                    canSeekBackward: media.canSeekBackward,
                    position: media.position,
                    duration: media.duration,
                    positionMs: media.positionMs,
                    durationMs: media.durationMs,
                    updatedAt: media.updatedAt,
                    work: media.work ? { name: media.work.name, kind: media.work.kind } : null
                });
                const emitProperties = () => {
                    const snapshot = publicValues();
                    for (const fn of propertyListeners.slice()) call(fn, clone(snapshot));
                };
                const setProperties = (patch) => {
                    if (!patch || typeof patch !== 'object' || Array.isArray(patch)) return false;
                    const changed = {};
                    let count = 0;
                    for (const key of Object.keys(patch)) {
                        if (!Object.prototype.hasOwnProperty.call(userDefinitions, key)) continue;
                        const type = propertyType(key);
                        if (type === 'directory') continue;
                        let value = patch[key];
                        if (value === undefined || typeof value === 'function') continue;
                        if (type === 'file') {
                            if (typeof value !== 'string') continue;
                            value = value.trim();
                            if (value.length > 0 && !isMediaAssetUrl(value)) continue;
                        }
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
                const emitError = (info) => {
                    for (const fn of errorListeners.slice()) call(fn, clone(info));
                };

                // 桌面壁纸窗口是点击穿透的，系统鼠标消息到不了 WebView2；
                // 宿主用低级鼠标钩子看到桌面上的操作后，通过消息桥让页面自己派发指针事件。
                const desktopPointerId = 1;
                const pointerState = {
                    down: false,
                    buttons: 0,
                    captured: null,
                    lastTarget: null,
                    lastX: 0,
                    lastY: 0,
                    clickCount: 0,
                    lastDownAt: 0,
                    lastDownX: 0,
                    lastDownY: 0,
                    downTarget: null
                };
                try {
                    if (typeof Element !== 'undefined' && Element.prototype) {
                        const nativeSetPointerCapture = Element.prototype.setPointerCapture;
                        const nativeReleasePointerCapture = Element.prototype.releasePointerCapture;
                        if (typeof nativeSetPointerCapture === 'function') {
                            Element.prototype.setPointerCapture = function (id) {
                                if (Number(id) === desktopPointerId) pointerState.captured = this;
                                try { return nativeSetPointerCapture.apply(this, arguments); } catch (_) { return undefined; }
                            };
                        }
                        if (typeof nativeReleasePointerCapture === 'function') {
                            Element.prototype.releasePointerCapture = function (id) {
                                if (Number(id) === desktopPointerId && pointerState.captured === this) pointerState.captured = null;
                                try { return nativeReleasePointerCapture.apply(this, arguments); } catch (_) { return undefined; }
                            };
                        }
                    }
                } catch (_) {}

                const pointerPoint = (msg) => {
                    const bounds = msg.bounds && typeof msg.bounds === 'object' ? msg.bounds : null;
                    let clientX = Number(msg.clientX);
                    let clientY = Number(msg.clientY);
                    if (bounds) {
                        const width = Number(bounds.width);
                        const height = Number(bounds.height);
                        if (Number.isFinite(width) && width > 0 && Number.isFinite(height) && height > 0) {
                            clientX = (Number(msg.x) - Number(bounds.left)) * (window.innerWidth / width);
                            clientY = (Number(msg.y) - Number(bounds.top)) * (window.innerHeight / height);
                        }
                    }
                    if (!Number.isFinite(clientX)) clientX = pointerState.lastX;
                    if (!Number.isFinite(clientY)) clientY = pointerState.lastY;
                    return {
                        clientX,
                        clientY,
                        screenX: Number.isFinite(Number(msg.x)) ? Number(msg.x) : clientX,
                        screenY: Number.isFinite(Number(msg.y)) ? Number(msg.y) : clientY
                    };
                };

                const pointerTarget = (point) => {
                    if (pointerState.captured) return pointerState.captured;
                    let target = null;
                    try { target = document.elementFromPoint(point.clientX, point.clientY); } catch (_) {}
                    if (!target) target = pointerState.lastTarget;
                    if (!target) target = document.documentElement || document.body;
                    if (target) pointerState.lastTarget = target;
                    return target;
                };

                const firePointer = (target, type, point, extra, bubbles = true) => {
                    if (!target || typeof PointerEvent !== 'function') return;
                    try {
                        target.dispatchEvent(new PointerEvent(type, Object.assign({
                            bubbles,
                            cancelable: bubbles,
                            composed: bubbles,
                            view: window,
                            clientX: point.clientX,
                            clientY: point.clientY,
                            screenX: point.screenX,
                            screenY: point.screenY,
                            pointerId: desktopPointerId,
                            pointerType: 'mouse',
                            isPrimary: true,
                            button: -1,
                            buttons: pointerState.buttons
                        }, extra || {})));
                    } catch (error) {
                        setTimeout(() => { throw error; }, 0);
                    }
                };

                const fireMouse = (target, type, point, extra, bubbles = true) => {
                    if (!target || typeof MouseEvent !== 'function') return;
                    try {
                        target.dispatchEvent(new MouseEvent(type, Object.assign({
                            bubbles,
                            cancelable: bubbles,
                            composed: bubbles,
                            view: window,
                            clientX: point.clientX,
                            clientY: point.clientY,
                            screenX: point.screenX,
                            screenY: point.screenY,
                            button: 0,
                            buttons: pointerState.buttons
                        }, extra || {})));
                    } catch (error) {
                        setTimeout(() => { throw error; }, 0);
                    }
                };

                const pointerAncestors = (target) => {
                    const chain = [];
                    let current = target;
                    while (current && chain.length < 64) {
                        chain.push(current);
                        current = current.parentElement;
                    }
                    return chain;
                };

                const firePointerLeave = () => {
                    const target = pointerState.lastTarget;
                    if (target) {
                        const point = { clientX: pointerState.lastX, clientY: pointerState.lastY, screenX: pointerState.lastX, screenY: pointerState.lastY };
                        firePointer(target, 'pointerout', point, { relatedTarget: null }, true);
                        for (const element of pointerAncestors(target))
                            firePointer(element, 'pointerleave', point, { relatedTarget: null }, false);
                        fireMouse(target, 'mouseout', point, { relatedTarget: null }, true);
                        for (const element of pointerAncestors(target))
                            fireMouse(element, 'mouseleave', point, { relatedTarget: null }, false);
                    }
                    pointerState.lastTarget = null;
                };

                const commonPointerTarget = (first, second) => {
                    if (!first) return second;
                    if (!second) return first;
                    if (first === second) return first;
                    if (typeof first.contains === 'function' && first.contains(second)) return first;
                    if (typeof second.contains === 'function' && second.contains(first)) return second;
                    let current = first.parentElement;
                    while (current) {
                        if (typeof current.contains === 'function' && current.contains(second)) return current;
                        current = current.parentElement;
                    }
                    return document.documentElement || document.body;
                };

                const handleDesktopPointer = (msg) => {
                    const action = String(msg.action || '');
                    if (action === 'leave') {
                        firePointerLeave();
                        return;
                    }
                    const point = pointerPoint(msg);
                    const target = pointerTarget(point);
                    if (!target) return;

                    if (action === 'move') {
                        pointerState.lastX = point.clientX;
                        pointerState.lastY = point.clientY;
                        firePointer(target, 'pointermove', point, { button: -1, buttons: pointerState.buttons });
                        fireMouse(target, 'mousemove', point, { button: 0, buttons: pointerState.buttons });
                        return;
                    }

                    if (action === 'down') {
                        const now = performance.now();
                        const isDouble = now - pointerState.lastDownAt <= 500 &&
                            Math.hypot(point.clientX - pointerState.lastDownX, point.clientY - pointerState.lastDownY) <= 5;
                        pointerState.clickCount = isDouble ? Math.min(2, pointerState.clickCount + 1) : 1;
                        pointerState.lastDownAt = now;
                        pointerState.lastDownX = point.clientX;
                        pointerState.lastDownY = point.clientY;
                        pointerState.down = true;
                        pointerState.buttons = 1;
                        pointerState.downTarget = target;
                        pointerState.lastX = point.clientX;
                        pointerState.lastY = point.clientY;
                        firePointer(target, 'pointerdown', point, { button: 0, buttons: 1, detail: pointerState.clickCount });
                        fireMouse(target, 'mousedown', point, { button: 0, buttons: 1, detail: pointerState.clickCount });
                        return;
                    }

                    if (action === 'up') {
                        if (!pointerState.down) return;
                        const detail = pointerState.clickCount || 1;
                        pointerState.down = false;
                        pointerState.buttons = 0;
                        pointerState.lastX = point.clientX;
                        pointerState.lastY = point.clientY;
                        const downTarget = pointerState.downTarget;
                        pointerState.downTarget = null;
                        firePointer(target, 'pointerup', point, { button: 0, buttons: 0, detail });
                        fireMouse(target, 'mouseup', point, { button: 0, buttons: 0, detail });
                        const clickTarget = commonPointerTarget(downTarget, target);
                        if (clickTarget) {
                            fireMouse(clickTarget, 'click', point, { button: 0, buttons: 0, detail });
                            if (detail >= 2) {
                                fireMouse(clickTarget, 'dblclick', point, { button: 0, buttons: 0, detail: 2 });
                                pointerState.clickCount = 0;
                            }
                        }
                        const captured = pointerState.captured;
                        if (captured) {
                            pointerState.captured = null;
                            firePointer(captured, 'lostpointercapture', point, { button: -1, buttons: 0 }, false);
                        }
                        return;
                    }

                    if (action === 'wheel') {
                        const delta = Number(msg.delta) || 0;
                        if (delta === 0 || typeof WheelEvent !== 'function') return;
                        pointerState.lastX = point.clientX;
                        pointerState.lastY = point.clientY;
                        try {
                            target.dispatchEvent(new WheelEvent('wheel', {
                                bubbles: true,
                                cancelable: true,
                                composed: true,
                                view: window,
                                clientX: point.clientX,
                                clientY: point.clientY,
                                screenX: point.screenX,
                                screenY: point.screenY,
                                deltaX: 0,
                                deltaY: -delta,
                                deltaZ: 0,
                                deltaMode: 0
                            }));
                        } catch (error) {
                            setTimeout(() => { throw error; }, 0);
                        }
                    }
                };

                if (host && typeof host.addEventListener === 'function') {
                    host.addEventListener('message', (event) => {
                        const msg = event && event.data;
                        if (!msg || typeof msg !== 'object') return;

                        if (msg.kind === 'desktopPointer') {
                            handleDesktopPointer(msg);
                            return;
                        }

                        if (msg.kind === 'bridgeError') {
                            const info = { code: msg.code || '', message: String(msg.message || '') };
                            try { console.warn('[dradio] ' + info.message); } catch (_) {}
                            emitError(info);
                            return;
                        }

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

                        if (msg.kind === 'bridgeRandomFileResult' && typeof msg.requestId === 'number') {
                            const entry = pendingRandomFiles.get(msg.requestId);
                            if (entry) {
                                pendingRandomFiles.delete(msg.requestId);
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
                                media.subTitle = data.subTitle || '';
                                media.album = data.albumTitle || '';
                                media.albumArtist = data.albumArtist || '';
                                media.genres = data.genres || '';
                                media.contentType = data.contentType || '';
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
                    version: '1.4.0',
                    PLAYBACK_STATE: Object.freeze({ STOPPED: 0, PLAYING: 1, PAUSED: 2 }),
                    isWallpaper: () => true,
                    ready: (callback) => {
                        const run = () => { if (typeof callback === 'function') setTimeout(() => call(callback), 0); };
                        if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', run, { once: true });
                        else run();
                    },
                    getGeneral: () => clone(general),
                    getProject: () => clone(projectInfo),
                    getProperties: () => publicValues(),
                    getProperty: (key) => propertyType(key) === 'directory' ? '' : clone(userValues[key]),
                    setProperty: (key, value) => setProperties({ [key]: value }),
                    setProperties: (patch) => setProperties(patch),
                    onProperties: (callback) => {
                        if (typeof callback !== 'function') return () => {};
                        const off = subscribe(propertyListeners, callback);
                        setTimeout(() => call(callback, publicValues()), 0);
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
                    onError: (callback) => {
                        if (typeof callback !== 'function') return () => {};
                        return subscribe(errorListeners, callback);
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
                        const accept = rawAccept === 'image' || rawAccept === 'video' || rawAccept === 'audio' ? rawAccept : 'media';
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
                    randomFile: (propertyName) => new Promise((resolve) => {
                        const key = typeof propertyName === 'string' ? propertyName : '';
                        if (!key) {
                            resolve(null);
                            return;
                        }
                        const requestId = nextRandomFileId++;
                        const timer = setTimeout(() => {
                            if (pendingRandomFiles.has(requestId)) {
                                pendingRandomFiles.delete(requestId);
                                resolve(null);
                            }
                        }, 5000);
                        pendingRandomFiles.set(requestId, { resolve, timer });
                        send({ type: 'dradio.bridge.randomFile', requestId, property: key });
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
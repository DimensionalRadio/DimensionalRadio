using System.Text.Json;
using System.Text.Json.Nodes;

namespace DimensionalRadio.Core.Wallpaper;

/// <summary>
/// 给 Wallpaper Engine 网页壁纸注入的兼容垫片。页面脚本运行前执行，
/// 只提供 WE 的监听/查询接口，不向页面暴露宿主能力。
/// </summary>
internal static class WeShimScript
{
    public static string Build(WeWebProject project, JsonObject? effectiveProperties, bool initiallyPaused, bool lightingEnabled)
    {
        var generalJson = JsonSerializer.Serialize(new
        {
            fps = 30,
            language = "zh-cn"
        });
        var propertiesJson = WebPropertyVisibility.ForPage(effectiveProperties ?? project.DefaultProperties).ToJsonString();
        var paused = initiallyPaused ? "true" : "false";
        var lighting = lightingEnabled ? "true" : "false";

        return $$"""
            (() => {
                if (window.__dradioWeShim) return;
                window.__dradioWeShim = true;

                const host = window.chrome && window.chrome.webview;
                const send = (payload) => {
                    try { if (host && typeof host.postMessage === 'function') host.postMessage(payload); } catch (_) {}
                };
                const clone = (value) => {
                    try { return JSON.parse(JSON.stringify(value)); } catch (_) { return value; }
                };
                const call = (fn, ...args) => {
                    if (typeof fn !== 'function') return;
                    try { fn(...args); } catch (error) { setTimeout(() => { throw error; }, 0); }
                };

                // WE 页面把 file 属性当本地路径用，常自己拼成 file:/// + 值；我们给的是虚拟域名资产 URL。
                // 交付属性时补 file:/// 让路径校验通过，真正落到样式或资源地址时再剥回 https 虚拟域名。
                // 只允许资产库里那种「16 位指纹 + 图片/视频后缀」的 URL 过桥，不是媒体文件就不映射。
                const assetOrigin = 'https://dradio-assets.local/';
                const mediaAssetPattern = /^[0-9a-f]{16,64}\.(?:png|jpe?g|webp|gif|bmp|avif|mp4|webm|mkv|mov|mp3|ogg|wav|m4a|flac)$/i;
                const looksLikeAssetRef = (value) =>
                    typeof value === 'string' && value.length > 0 &&
                    (value.indexOf('file:') >= 0 || value.indexOf('dradio-assets.local') >= 0 || value.indexOf('dradio-assets') >= 0);
                const isMediaAssetUrl = (candidate) => {
                    if (typeof candidate !== 'string' || candidate.length === 0) return false;
                    const lower = candidate.toLowerCase();
                    if (candidate.indexOf('..') >= 0 || candidate.indexOf('\\') >= 0 ||
                        lower.indexOf('%2e') >= 0 || lower.indexOf('%2f') >= 0 ||
                        lower.indexOf('%5c') >= 0 || lower.indexOf('%00') >= 0) return false;
                    let parsed;
                    try { parsed = new URL(candidate); } catch (_) { return false; }
                    if (parsed.protocol !== 'https:' || parsed.hostname.toLowerCase() !== 'dradio-assets.local') return false;
                    if (parsed.username || parsed.password || parsed.port) return false;
                    const path = parsed.pathname;
                    if (!path || path[0] !== '/') return false;
                    const name = path.slice(1);
                    if (name.indexOf('/') >= 0 || name.indexOf('\\') >= 0 || name.indexOf('..') >= 0) return false;
                    return mediaAssetPattern.test(name);
                };
                const normalizeAssetRef = (value) => {
                    if (!looksLikeAssetRef(value)) return value;
                    let text = value;
                    // 夹了多重 file:/// 前缀或混合写法的，循环归一化到稳定为止。
                    for (let pass = 0; pass < 3; pass++) {
                        const before = text;
                        // 页面自己补 file:/// 后变成双重前缀，或者是 JSON 里直接拼出的 file://dradio-assets.local/...
                        text = text.replace(/(?:file:\/\/\/\s*)+(https:\/\/dradio-assets\.local\/[^\s"'()<>,;]+)/gi,
                            (match, url) => isMediaAssetUrl(url) ? url : match);
                        text = text.replace(/file:\/{2,3}(dradio-assets\.local[\/\\][^\s"'()<>,;]*)/gi,
                            (match, rest) => {
                                const url = 'https://' + rest.replace(/\\/g, '/');
                                return isMediaAssetUrl(url) ? url : match;
                            });
                        // 百分号编码形式同样先解码校验，非媒体文件不还原成虚拟域名。
                        text = text.replace(/(?:file:\/\/\/\s*)+(https%3A%2F%2Fdradio-assets\.local(?:%2F|%5C|\/)[^"')\s,;]*)/gi,
                            (match, encoded) => {
                                let url;
                                try { url = decodeURIComponent(encoded); } catch (_) { return match; }
                                return isMediaAssetUrl(url) ? url : match;
                            });
                        text = text.replace(/https%3A%2F%2Fdradio-assets\.local(?:%2F|%5C)[^"')\s,;]*/gi,
                            (match) => {
                                let url;
                                try { url = decodeURIComponent(match); } catch (_) { return match; }
                                return isMediaAssetUrl(url) ? url : match;
                            });
                        if (text === before) break;
                    }
                    return text;
                };
                const toPublicProperties = (source) => {
                    if (!source || typeof source !== 'object') return source;
                    let result = null;
                    for (const key of Object.keys(source)) {
                        const definition = source[key];
                        if (!definition || typeof definition !== 'object') continue;
                        const type = String(definition.type || '').toLowerCase();
                        if (type === 'directory') {
                            if (definition.value === '') continue;
                            if (!result) result = clone(source);
                            result[key].value = '';
                            continue;
                        }
                        if (type !== 'file') continue;
                        const value = definition.value;
                        if (typeof value !== 'string' || value.indexOf(assetOrigin) !== 0) continue;
                        if (!result) result = clone(source);
                        result[key].value = isMediaAssetUrl(value) ? 'file:///' + value : '';
                    }
                    return result || source;
                };

                try {
                    if (typeof CSSStyleDeclaration !== 'undefined' && CSSStyleDeclaration.prototype) {
                        const proto = CSSStyleDeclaration.prototype;
                        // Chromium 的 CSS 属性访问器是宿主对象自动生成的，原型上没有同名 descriptor，
                        // 直接改 descriptor 会找不到；改成在原型上自定义访问器，走 setProperty 落地。
                        const normalizeCssValue = (value) =>
                            value === null || value === undefined ? '' : normalizeAssetRef(String(value));
                        const nativeSetProperty = proto.setProperty;
                        if (typeof nativeSetProperty === 'function') {
                            proto.setProperty = function(name, value, priority) {
                                const normalized = normalizeCssValue(value);
                                if (priority === undefined) return nativeSetProperty.call(this, name, normalized);
                                return nativeSetProperty.call(this, name, normalized, priority);
                            };
                        }
                        const cssProperties = [
                            ['background', 'background'],
                            ['backgroundImage', 'background-image'],
                            ['borderImage', 'border-image'],
                            ['borderImageSource', 'border-image-source'],
                            ['listStyleImage', 'list-style-image'],
                            ['maskImage', 'mask-image'],
                            ['webkitMaskImage', '-webkit-mask-image']
                        ];
                        for (const [property, cssName] of cssProperties) {
                            try {
                                Object.defineProperty(proto, property, {
                                    configurable: true,
                                    enumerable: true,
                                    get() { return this.getPropertyValue(cssName); },
                                    set(value) { proto.setProperty.call(this, cssName, normalizeCssValue(value)); }
                                });
                            } catch (_) {}
                        }
                    }
                } catch (_) {}

                // cssText 等绕开属性访问器的写法最后会反映到 style 属性上，这里兜底改回虚拟域名。
                try {
                    if (typeof MutationObserver === 'function') {
                        const styleObserver = new MutationObserver((records) => {
                            for (const record of records) {
                                if (record.type !== 'attributes' || record.attributeName !== 'style') continue;
                                const element = record.target;
                                const value = element && typeof element.getAttribute === 'function'
                                    ? element.getAttribute('style') : null;
                                if (!value || value.indexOf('file:') < 0) continue;
                                const normalized = normalizeAssetRef(value);
                                if (normalized === value) continue;
                                try { element.setAttribute('style', normalized); } catch (_) {}
                            }
                        });
                        styleObserver.observe(document, { attributes: true, subtree: true, attributeFilter: ['style'] });
                    }
                } catch (_) {}

                try {
                    if (typeof Element !== 'undefined' && Element.prototype) {
                        const elemProto = Element.prototype;
                        const originalSetAttribute = elemProto.setAttribute;
                        if (typeof originalSetAttribute === 'function') {
                            elemProto.setAttribute = function(name, value) {
                                const lower = String(name).toLowerCase();
                                if (lower === 'style' || lower === 'src' || lower === 'poster' || lower === 'href' || lower === 'srcset')
                                    value = normalizeAssetRef(value);
                                return originalSetAttribute.call(this, name, value);
                            };
                        }
                        const setters = [
                            [typeof HTMLImageElement !== 'undefined' ? HTMLImageElement : null, 'src'],
                            [typeof HTMLImageElement !== 'undefined' ? HTMLImageElement : null, 'srcset'],
                            [typeof HTMLMediaElement !== 'undefined' ? HTMLMediaElement : null, 'src'],
                            [typeof HTMLSourceElement !== 'undefined' ? HTMLSourceElement : null, 'src'],
                            [typeof HTMLSourceElement !== 'undefined' ? HTMLSourceElement : null, 'srcset'],
                            [typeof HTMLVideoElement !== 'undefined' ? HTMLVideoElement : null, 'poster']
                        ];
                        for (const entry of setters) {
                            const ctor = entry[0];
                            const prop = entry[1];
                            if (!ctor) continue;
                            const desc = Object.getOwnPropertyDescriptor(ctor.prototype, prop);
                            if (!desc || typeof desc.set !== 'function' || desc.configurable === false) continue;
                            try {
                                Object.defineProperty(ctor.prototype, prop, {
                                    configurable: true,
                                    enumerable: desc.enumerable,
                                    get: desc.get,
                                    set(value) { desc.set.call(this, normalizeAssetRef(value)); }
                                });
                            } catch (_) {}
                        }
                    }
                } catch (_) {}

                try {
                    if (typeof window.fetch === 'function') {
                        const originalFetch = window.fetch;
                        window.fetch = function(input, init) {
                            if (typeof input === 'string') input = normalizeAssetRef(input);
                            else if (typeof URL !== 'undefined' && input instanceof URL) input = new URL(normalizeAssetRef(input.href), location.href);
                            else if (input && typeof input.url === 'string' && looksLikeAssetRef(input.url))
                                input = new Request(normalizeAssetRef(input.url), input);
                            return originalFetch.call(this, input, init);
                        };
                    }
                    if (typeof XMLHttpRequest !== 'undefined' && XMLHttpRequest.prototype && typeof XMLHttpRequest.prototype.open === 'function') {
                        const originalOpen = XMLHttpRequest.prototype.open;
                        XMLHttpRequest.prototype.open = function(method, url) {
                            if (typeof url === 'string' && looksLikeAssetRef(url)) arguments[1] = normalizeAssetRef(url);
                            return originalOpen.apply(this, arguments);
                        };
                    }
                } catch (_) {}

                let randomFileSeq = 1;
                const pendingRandomFiles = new Map();

                const general = {{generalJson}};
                const userProperties = {{propertiesJson}};
                let paused = {{paused}};
                let lightingEnabled = {{lighting}};
                let pageReady = document.readyState === 'complete';
                let propertyListener;
                let pluginListener = null;
                let audioListener = null;
                const seenListeners = typeof WeakSet === 'function' ? new WeakSet() : null;
                const notifiedListeners = typeof WeakMap === 'function' ? new WeakMap() : null;

                const deliveredMedia = { status: false, properties: false, thumbnail: false, playback: false, timeline: false };
                const mediaListeners = { status: null, properties: null, thumbnail: null, playback: null, timeline: null };
                const latestMedia = { status: null, properties: null, thumbnail: null, playback: null, timeline: null };

                window.wallpaperMediaIntegration = Object.freeze({
                    PLAYBACK_STOPPED: 0,
                    PLAYBACK_PLAYING: 1,
                    PLAYBACK_PAUSED: 2
                });

                const deliverMedia = (kind) => {
                    const fn = mediaListeners[kind];
                    const snapshot = latestMedia[kind];
                    if (!pageReady || typeof fn !== 'function' || snapshot === null) return;
                    if (kind === 'playback' && snapshot.state === 0 && !deliveredMedia[kind]) return;
                    deliveredMedia[kind] = true;
                    call(fn, clone(snapshot));
                };

                const registerMedia = (kind, callback) => {
                    const fn = typeof callback === 'function' ? callback : null;
                    mediaListeners[kind] = fn;
                    deliveredMedia[kind] = false;
                    send({ type: 'dradio.we.media', kind, active: !!fn });
                    if (pageReady && fn && latestMedia[kind] !== null) setTimeout(() => deliverMedia(kind), 0);
                };

                window.wallpaperRegisterMediaStatusListener = (cb) => registerMedia('status', cb);
                window.wallpaperRegisterMediaPropertiesListener = (cb) => registerMedia('properties', cb);
                window.wallpaperRegisterMediaThumbnailListener = (cb) => registerMedia('thumbnail', cb);
                window.wallpaperRegisterMediaPlaybackListener = (cb) => registerMedia('playback', cb);
                window.wallpaperRegisterMediaTimelineListener = (cb) => registerMedia('timeline', cb);

                const utilities = Object.freeze({
                    isScreensaver: () => false,
                    isWallpaper: () => true
                });
                window.wallpaperGetUtilities = () => utilities;

                window.wallpaperRegisterAudioListener = (callback) => {
                    audioListener = typeof callback === 'function' ? callback : null;
                    send({ type: 'dradio.we.audio', active: !!audioListener });
                };

                const callPluginLoaded = (name) => {
                    if (!pluginListener || typeof pluginListener !== 'object') return;
                    const fn = pluginListener.onPluginLoaded;
                    if (typeof fn !== 'function') return;
                    try { fn(name, '1.0.0'); } catch (error) { setTimeout(() => { throw error; }, 0); }
                };

                const notifyPlugins = () => {
                    if (!pageReady || !lightingEnabled || !pluginListener || typeof pluginListener !== 'object') return;
                    let state = notifiedListeners ? notifiedListeners.get(pluginListener) : null;
                    if (!state) {
                        state = { led: false, cue: false };
                        if (notifiedListeners) notifiedListeners.set(pluginListener, state);
                    }
                    if (!state.led) {
                        state.led = true;
                        callPluginLoaded('led');
                    }
                    if (!state.cue) {
                        state.cue = true;
                        if (window.cue) callPluginLoaded('cue');
                    }
                };

                window.__dradioWeSetPlugins = (enabled) => {
                    lightingEnabled = !!enabled;
                    if (lightingEnabled) notifyPlugins();
                };

                const flushProperties = () => {
                    if (!pageReady || !propertyListener || typeof propertyListener !== 'object') return;
                    if (seenListeners && seenListeners.has(propertyListener)) return;
                    if (seenListeners) seenListeners.add(propertyListener);
                    call(propertyListener.applyGeneralProperties, clone(general));
                    call(propertyListener.applyUserProperties, toPublicProperties(clone(userProperties)));
                    if (paused) call(propertyListener.setPaused, true);
                };

                const scheduleProperties = () => {
                    if (pageReady) setTimeout(flushProperties, 0);
                };

                Object.defineProperty(window, 'wallpaperPropertyListener', {
                    configurable: true,
                    enumerable: true,
                    get() { return propertyListener; },
                    set(value) {
                        propertyListener = value;
                        if (value && pageReady) setTimeout(flushProperties, 0);
                    }
                });

                Object.defineProperty(window, 'wallpaperPluginListener', {
                    configurable: true,
                    enumerable: true,
                    get() { return pluginListener; },
                    set(value) {
                        pluginListener = value;
                        if (value && pageReady) setTimeout(notifyPlugins, 0);
                    }
                });

                // 不少 WE 页面把页内设置存在 localStorage 的 JSON 里，字段名和 project.json 属性一致时顺手回传给宿主。
                // 只认顶层字段和常见别名（accent → schemecolor），复杂格式请在页面里直接调 dradio.setProperty。
                try {
                    if (typeof Storage !== 'undefined' && Storage.prototype && typeof Storage.prototype.setItem === 'function') {
                        const originalSetItem = Storage.prototype.setItem;
                        const pendingPatch = {};
                        const lastSent = {};
                        let flushTimer = 0;

                        const readSlider = (value, definition) => {
                            const number = typeof value === 'number' ? value : Number(value);
                            if (!Number.isFinite(number)) return null;
                            const min = Number(definition.min);
                            const max = Number(definition.max);
                            const low = Number.isFinite(min) ? min : 0;
                            const high = Number.isFinite(max) ? max : 100;
                            if (low === 0 && high >= 10 && number > 0 && number <= 1) return number * high;
                            return number;
                        };

                        const extractPatch = (data) => {
                            const patch = {};
                            for (const key of Object.keys(userProperties)) {
                                const definition = userProperties[key];
                                if (!definition || typeof definition !== 'object') continue;
                                const type = String(definition.type || '').toLowerCase();
                                let has = Object.prototype.hasOwnProperty.call(data, key);
                                let value = has ? data[key] : undefined;
                                if (!has && type === 'color' && key.toLowerCase() === 'schemecolor' &&
                                    Object.prototype.hasOwnProperty.call(data, 'accent')) {
                                    has = true;
                                    value = data.accent;
                                }
                                if (!has) continue;

                                if (type === 'slider') {
                                    value = readSlider(value, definition);
                                    if (value === null) continue;
                                } else if (type === 'color') {
                                    if (typeof value !== 'string') continue;
                                } else if (type === 'bool') {
                                    if (typeof value !== 'boolean' && value !== 'true' && value !== 'false' && value !== 0 && value !== 1) continue;
                                } else if (type === 'combo') {
                                    if (typeof value !== 'string' && typeof value !== 'number') continue;
                                } else if (type === 'textinput') {
                                    if (typeof value !== 'string' && typeof value !== 'number') continue;
                                    value = String(value);
                                } else {
                                    continue;
                                }
                                patch[key] = value;
                            }
                            return patch;
                        };

                        const flushPatch = () => {
                            flushTimer = 0;
                            const keys = Object.keys(pendingPatch);
                            if (keys.length === 0) return;
                            const patch = {};
                            for (const key of keys) {
                                const value = pendingPatch[key];
                                delete pendingPatch[key];
                                const signature = JSON.stringify(value);
                                if (lastSent[key] === signature) continue;
                                lastSent[key] = signature;
                                patch[key] = value;
                            }
                            if (Object.keys(patch).length === 0) return;
                            try {
                                if (window.dradio && typeof window.dradio.setProperties === 'function')
                                    window.dradio.setProperties(patch);
                            } catch (_) {}
                        };

                        Storage.prototype.setItem = function (key, value) {
                            const result = originalSetItem.apply(this, arguments);
                            try {
                                if (this === window.localStorage && typeof value === 'string' && value.length <= 200000) {
                                    const trimmed = value.trim();
                                    if (trimmed.length > 2 && trimmed.charCodeAt(0) === 123) {
                                        const data = JSON.parse(trimmed);
                                        if (data && typeof data === 'object' && !Array.isArray(data)) {
                                            const patch = extractPatch(data);
                                            let count = 0;
                                            for (const name of Object.keys(patch)) {
                                                const signature = JSON.stringify(patch[name]);
                                                if (lastSent[name] === signature && !(name in pendingPatch)) continue;
                                                pendingPatch[name] = patch[name];
                                                count++;
                                            }
                                            if (count > 0 && !flushTimer) flushTimer = setTimeout(flushPatch, 120);
                                        }
                                    }
                                }
                            } catch (_) {}
                            return result;
                        };
                    }
                } catch (_) {}

                if (!pageReady) {
                    window.addEventListener('load', () => {
                        pageReady = true;
                        setTimeout(() => {
                            flushProperties();
                            for (const kind of ['status', 'properties', 'thumbnail', 'playback', 'timeline']) {
                                if (typeof mediaListeners[kind] === 'function' && latestMedia[kind] !== null && !deliveredMedia[kind]) deliverMedia(kind);
                            }
                            notifyPlugins();
                        }, 0);
                    }, { once: true });
                }

                window.wallpaperRequestRandomFileForProperty = (propertyName, callback) => {
                    if (typeof callback !== 'function') return;
                    const name = String(propertyName || '');
                    if (!host || typeof host.postMessage !== 'function') {
                        setTimeout(() => call(callback, name, ''), 0);
                        return;
                    }
                    const requestId = randomFileSeq++;
                    if (randomFileSeq > 0x3fffffff) randomFileSeq = 1;
                    pendingRandomFiles.set(requestId, { callback, propertyName: name });
                    send({ type: 'dradio.we.randomFile', requestId, property: name });
                    setTimeout(() => {
                        const entry = pendingRandomFiles.get(requestId);
                        if (!entry) return;
                        pendingRandomFiles.delete(requestId);
                        call(entry.callback, entry.propertyName, '');
                    }, 5000);
                };

                if (!window.wpPlugins || typeof window.wpPlugins !== 'object') window.wpPlugins = {};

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

                const MAX_LED_PIXELS = 40000;
                const encodeRgbData = (imageData, width, height) => {
                    if (typeof imageData !== 'string' || imageData.length === 0) return null;
                    width = Math.floor(Number(width));
                    height = Math.floor(Number(height));
                    if (!Number.isFinite(width) || !Number.isFinite(height) || width <= 0 || height <= 0) return null;
                    const total = width * height;
                    let outWidth = width, outHeight = height;
                    if (total > MAX_LED_PIXELS) {
                        const scale = Math.sqrt(MAX_LED_PIXELS / total);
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

                window.wpPlugins.led = {
                    setAllDevicesByImageData: (encodedImageData, width, height) => {
                        if (!lightingEnabled) return;
                        const image = encodeRgbData(encodedImageData, width, height);
                        if (!image) return;
                        queueLed({ type: 'dradio.we.led', op: 'image', data: image.data, width: image.width, height: image.height });
                    },
                    setAllDevicesByColor: (color, g, b) => {
                        const value = typeof color === 'number' && typeof g === 'number' && typeof b === 'number'
                            ? { r: clampByte(color), g: clampByte(g), b: clampByte(b) }
                            : normalizeColor(color);
                        queueLed({ type: 'dradio.we.led', op: 'color', r: value.r, g: value.g, b: value.b });
                    },
                    setAllDevicesByStrokes: (strokes) => {
                        if (Array.isArray(strokes) && strokes.length > 0 && strokes[0] && strokes[0].color) {
                            const value = normalizeColor(strokes[0].color);
                            queueLed({ type: 'dradio.we.led', op: 'color', r: value.r, g: value.g, b: value.b });
                        }
                    }
                };

                let cueSeq = 1;
                const cuePending = {};
                const normalizeDeviceIndexes = (devices) => {
                    if (Array.isArray(devices)) return devices.map((value) => Math.max(0, Math.floor(Number(value) || 0)));
                    if (typeof devices === 'number' && Number.isFinite(devices)) return [Math.max(0, Math.floor(devices))];
                    return [];
                };
                const sendCue = (op, args, callback) => {
                    const requestId = cueSeq++;
                    if (cueSeq > 0x3fffffff) cueSeq = 1;
                    if (typeof callback === 'function') {
                        const keys = Object.keys(cuePending);
                        if (keys.length >= 64) {
                            for (let i = 0; i < keys.length - 48; i++) delete cuePending[keys[i]];
                        }
                        cuePending[requestId] = callback;
                        setTimeout(() => { delete cuePending[requestId]; }, 10000);
                    }
                    send({ type: 'dradio.we.cue', requestId, op, args: args || {} });
                };

                window.cue = {
                    getProtocolDetails: (callback) => sendCue('protocol', {}, callback),
                    getDeviceCount: (callback) => sendCue('count', {}, callback),
                    getDeviceInfo: (deviceIndex, callback) => sendCue('info', { index: Math.max(0, Math.floor(Number(deviceIndex) || 0)) }, callback),
                    getLedPositionsByDeviceIndex: (deviceIndex, callback) => sendCue('positions', { index: Math.max(0, Math.floor(Number(deviceIndex) || 0)) }, callback),
                    setLedsColorsAsync: (colors) => {
                        if (!Array.isArray(colors)) return;
                        const list = [];
                        for (let i = 0; i < colors.length && i < 2048; i++) {
                            const item = colors[i];
                            if (!item) continue;
                            const value = normalizeColor(item);
                            list.push({ ledId: Number(item.ledId) || 0, r: value.r, g: value.g, b: value.b });
                        }
                        sendCue('setColors', { colors: list }, null);
                    },
                    setAllLedsColorsAsync: (devices, color) => {
                        const value = normalizeColor(color);
                        sendCue('setAll', { devices: normalizeDeviceIndexes(devices), color: value }, null);
                    },
                    setLedColorsByImageData: (devices, encodedImageData, width, height) => {
                        const image = encodeRgbData(encodedImageData, width, height);
                        if (!image) return;
                        sendCue('setImage', {
                            devices: normalizeDeviceIndexes(devices),
                            data: image.data,
                            width: image.width,
                            height: image.height
                        }, null);
                    }
                };

                if (host && typeof host.addEventListener === 'function') {
                    host.addEventListener('message', (event) => {
                        const msg = event && event.data;
                        if (!msg || typeof msg !== 'object') return;

                        switch (msg.kind) {
                            case 'bridgeError':
                                try { console.warn('[dradio] ' + String(msg.message || '')); } catch (_) {}
                                break;
                            case 'audio':
                                if (!paused && pageReady && Array.isArray(msg.data)) call(audioListener, msg.data);
                                break;
                            case 'paused':
                                paused = !!msg.paused;
                                if (pageReady && propertyListener) call(propertyListener.setPaused, paused);
                                break;
                            case 'general':
                                if (msg.data && typeof msg.data === 'object') Object.assign(general, msg.data);
                                if (pageReady && propertyListener) call(propertyListener.applyGeneralProperties, clone(general));
                                break;
                            case 'properties':
                                if (msg.data && typeof msg.data === 'object') {
                                    Object.assign(userProperties, msg.data);
                                    if (pageReady && propertyListener) call(propertyListener.applyUserProperties, toPublicProperties(clone(msg.data)));
                                }
                                break;
                            case 'randomFileResult': {
                                const requestId = msg.requestId;
                                const entry = pendingRandomFiles.get(requestId);
                                if (entry) {
                                    pendingRandomFiles.delete(requestId);
                                    call(entry.callback, entry.propertyName, typeof msg.path === 'string' ? msg.path : '');
                                }
                                break;
                            }
                            case 'media': {
                                const kind = msg.media;
                                if (!kind || !(kind in latestMedia)) break;
                                latestMedia[kind] = msg.data ?? null;
                                if (mediaListeners[kind] && latestMedia[kind] !== null) deliverMedia(kind);
                                break;
                            }
                            case 'cueResult': {
                                const requestId = msg.requestId;
                                const callback = cuePending[requestId];
                                if (typeof callback === 'function') {
                                    delete cuePending[requestId];
                                    if (msg.ok === false) {
                                        try { console.warn('[dradio] ' + String(msg.message || ('cue ' + (msg.op || '') + ' 失败'))); } catch (_) {}
                                        call(callback, null);
                                    } else {
                                        call(callback, msg.data);
                                    }
                                }
                                break;
                            }
                        }
                    });
                }
            })();
            """;
    }
}
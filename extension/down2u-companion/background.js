if (typeof importScripts === "function") {
  try {
    importScripts("i18n.js", "stream-detector.js");
  } catch {
    // Running outside Service Worker or files already loaded via manifest scripts
  }
}

const rawExt = globalThis.browser ?? globalThis.chrome;
const runtimeOriginUrl = typeof rawExt?.runtime?.getURL === "function" ? String(rawExt.runtime.getURL("") || "") : "";
const isFirefox = runtimeOriginUrl.startsWith("moz-extension://") ||
  (typeof globalThis.browser !== "undefined" && typeof globalThis.chrome === "undefined");
const isPromiseApi = isFirefox;
const ext = isFirefox ? (globalThis.browser ?? globalThis.chrome) : (globalThis.chrome ?? globalThis.browser);
const Detector = globalThis.Down2uStreamDetector || null;
const I18n = globalThis.Down2uI18n || null;

const BRIDGE_BASE = "http://127.0.0.1:47291";
const BRIDGE_TOKEN_STORAGE_KEY = "bridgeSessionToken";
const STREAM_OPTIONS_KEY = "streamDetectorOptions";
const SESSION_STREAMS_KEY = "down2uSessionStreams";
const PREVIOUS_STREAMS_KEY = "down2uPreviousSessionsStreams";
const MIN_SUPPORTED_API_VERSION = 2;
const CLIENT_HEADERS = {
  "Content-Type": "application/json",
  "X-Down2u-Client": "extension"
};

const BADGE_ALARM_NAME = "down2u-badge-poll";
const CONTEXT_MENU_ITEMS = [
  {
    id: "down2u-quick-mp4",
    title: "Baixar com down2u (MP4 rápido)",
    contexts: ["video", "link", "page"]
  },
  {
    id: "down2u-audio-mp3",
    title: "Extrair áudio de mídia compatível (MP3 320 kbps)",
    contexts: ["video", "audio", "link", "page"]
  },
  {
    id: "down2u-thumb-jpg",
    title: "Baixar apenas miniatura (JPG)",
    contexts: ["video", "link", "page"]
  },
  {
    id: "down2u-sub-txt",
    title: "Baixar apenas legenda limpa (.TXT)",
    contexts: ["video", "link", "page"]
  },
  {
    id: "down2u-download-image",
    title: "Baixar imagem com down2u",
    contexts: ["image"]
  },
  {
    id: "down2u-convert-image-png",
    title: "Converter imagem para PNG com down2u",
    contexts: ["image"]
  },
  {
    id: "down2u-save-page-images",
    title: "Salvar imagens da página com down2u",
    contexts: ["page"]
  },
  {
    id: "down2u-save-bookmark",
    title: "Salvar link nos Favoritos do down2u",
    contexts: ["link", "page", "video", "audio"]
  }
];

let queuePollTimer = null;
let lastActiveCount = 0;
let cachedBridgeToken = null;
let contextMenuSetupChain = Promise.resolve();

// Stream Detector state (MV3-safe: session mirrored to storage.session RAM-only)
let streamOptions = Detector ? { ...Detector.DEFAULT_STREAM_OPTIONS } : { detectionPaused: false };
let sessionEntries = [];
let sessionHydrated = false;
const requestHeaderCache = Detector ? Detector.createRequestHeaderCache(15000, 600) : null;
const tabMetaCache = new Map(); // tabId -> { title, url, incognito, possibleDrm }
let notifPendingBatch = [];
let notifDebounceTimer = null;

function t(key, ...args) {
  if (I18n && typeof I18n.t === "function") return I18n.t(key, ...args);
  return key;
}

function isPlainObject(value) {
  return value !== null && typeof value === "object" && !Array.isArray(value);
}

async function readJsonPayloadStrict(res) {
  if (!res || res.status === 204) {
    return { parsed: false, data: null };
  }
  try {
    let data;
    if (typeof res.text === "function") {
      const raw = await res.text();
      if (typeof raw !== "string" || raw.trim().length === 0) {
        return { parsed: false, data: null };
      }
      data = JSON.parse(raw);
    } else if (typeof res.json === "function") {
      data = await res.json();
    } else {
      return { parsed: false, data: null };
    }

    if (!isPlainObject(data)) {
      return { parsed: false, data: null };
    }
    return { parsed: true, data };
  } catch {
    return { parsed: false, data: null };
  }
}

function validatePostPayload(endpoint, data) {
  if (!isPlainObject(data)) return false;
  if (endpoint === "/api/analyze") {
    return typeof data.url === "string" && data.url.length > 0 && typeof data.title === "string";
  }
  if (endpoint === "/api/download" || endpoint === "/api/convert-image") {
    return data.ok === true && typeof data.jobId === "string" && data.jobId.length > 0;
  }
  if (endpoint === "/api/download-batch") {
    return data.ok === true && typeof data.count === "number";
  }
  if (endpoint === "/api/bookmarks") {
    return data.ok === true && typeof data.id === "string";
  }
  if (endpoint === "/api/history/check") {
    return typeof data.downloaded === "boolean";
  }
  if (endpoint === "/api/open-analyze" || endpoint.startsWith("/api/job/")) {
    return data.ok === true;
  }
  return Object.keys(data).length > 0;
}

async function getStoredBridgeToken() {
  if (typeof cachedBridgeToken === "string" && cachedBridgeToken.length > 0) {
    return cachedBridgeToken;
  }
  try {
    const res = await ext.storage.local.get({ [BRIDGE_TOKEN_STORAGE_KEY]: "" });
    const token = typeof res?.[BRIDGE_TOKEN_STORAGE_KEY] === "string"
      ? res[BRIDGE_TOKEN_STORAGE_KEY].trim()
      : "";
    cachedBridgeToken = token || null;
    return cachedBridgeToken;
  } catch {
    return null;
  }
}

async function setStoredBridgeToken(token) {
  const clean = typeof token === "string" ? token.trim() : "";
  cachedBridgeToken = clean || null;
  try {
    if (clean) {
      await ext.storage.local.set({ [BRIDGE_TOKEN_STORAGE_KEY]: clean });
    } else {
      await ext.storage.local.remove(BRIDGE_TOKEN_STORAGE_KEY);
    }
  } catch {
    // Ignore storage write failures
  }
}

async function loadStreamOptions() {
  if (!Detector || !ext.storage?.local) return streamOptions;
  try {
    const res = await ext.storage.local.get({ [STREAM_OPTIONS_KEY]: null });
    if (res && res[STREAM_OPTIONS_KEY]) {
      const check = Detector.validateAndNormalizeOptions(res[STREAM_OPTIONS_KEY]);
      if (check.valid && check.options) {
        streamOptions = check.options;
      }
    }
    if (I18n) I18n.setLocale(streamOptions.language || "auto");
  } catch {
    // Keep defaults
  }
  return streamOptions;
}

async function saveStreamOptions(nextOpts) {
  if (!Detector) return { ok: false, error: "Detector unavailable" };
  const check = Detector.validateAndNormalizeOptions(nextOpts);
  if (!check.valid || !check.options) {
    return { ok: false, error: check.error || "Invalid options" };
  }
  streamOptions = check.options;
  if (I18n) I18n.setLocale(streamOptions.language || "auto");
  try {
    await ext.storage.local.set({ [STREAM_OPTIONS_KEY]: streamOptions });
    if (streamOptions.noRestorePref) {
      await ext.storage.local.remove(PREVIOUS_STREAMS_KEY);
    }
  } catch {
    // Ignore storage error
  }
  void refreshBadgeForActiveTab();
  return { ok: true, options: streamOptions };
}

async function ensureSessionHydrated() {
  if (sessionHydrated) return;
  sessionHydrated = true;
  await loadStreamOptions();
  try {
    if (ext.storage?.session) {
      const res = await ext.storage.session.get({ [SESSION_STREAMS_KEY]: [] });
      if (Array.isArray(res?.[SESSION_STREAMS_KEY])) {
        sessionEntries = res[SESSION_STREAMS_KEY];
      }
    }
  } catch {
    // Fallback to in-memory only
  }
}

async function persistSessionEntries() {
  const maxEntries = Math.max(20, Math.min(1000, Number(streamOptions.maxSessionEntries) || 250));
  if (sessionEntries.length > maxEntries) {
    sessionEntries = sessionEntries.slice(0, maxEntries);
  }
  try {
    // Current session stays strictly in RAM (storage.session) so cookies/tokens NEVER hit disk
    if (ext.storage?.session) {
      await ext.storage.session.set({ [SESSION_STREAMS_KEY]: sessionEntries });
    }
  } catch {
    // Ignore session quota/unavailability
  }

  // Optional "Previous Sessions" persistence (strictly stripping Cookie/Set-Cookie and ALL incognito entries)
  if (Detector && !streamOptions.noRestorePref && ext.storage?.local) {
    try {
      const safeForDisk = Detector.sanitizeEntriesForPreviousSessions(sessionEntries).slice(0, 150);
      await ext.storage.local.set({ [PREVIOUS_STREAMS_KEY]: safeForDisk });
    } catch {
      // Ignore storage error
    }
  }
}

async function getPreviousSessionsEntries() {
  if (streamOptions.noRestorePref || !ext.storage?.local) return [];
  try {
    const res = await ext.storage.local.get({ [PREVIOUS_STREAMS_KEY]: [] });
    return Array.isArray(res?.[PREVIOUS_STREAMS_KEY]) ? res[PREVIOUS_STREAMS_KEY] : [];
  } catch {
    return [];
  }
}

function buildContextForBridge(entryOrHeaders, pageTitleFallback = "") {
  if (streamOptions.sendHeadersToApp === false) return undefined;
  const hdrs = entryOrHeaders?.headers || entryOrHeaders || {};
  const ctx = {};
  if (typeof hdrs.referer === "string" && hdrs.referer.trim()) ctx.referer = hdrs.referer.trim();
  if (typeof hdrs.origin === "string" && hdrs.origin.trim()) ctx.origin = hdrs.origin.trim();
  if (typeof hdrs.userAgent === "string" && hdrs.userAgent.trim()) ctx.userAgent = hdrs.userAgent.trim();
  if (streamOptions.includeCookieInHeaders !== false && typeof hdrs.cookie === "string" && hdrs.cookie.trim()) {
    ctx.cookie = hdrs.cookie.trim();
  }
  const title = (typeof entryOrHeaders?.tabTitle === "string" && entryOrHeaders.tabTitle.trim())
    ? entryOrHeaders.tabTitle.trim()
    : (typeof pageTitleFallback === "string" ? pageTitleFallback.trim() : "");
  if (title) ctx.pageTitle = title;
  return Object.keys(ctx).length > 0 ? ctx : undefined;
}

async function buildAuthHeaders(includeJsonContentType = false) {
  const headers = includeJsonContentType
    ? { ...CLIENT_HEADERS }
    : { "X-Down2u-Client": "extension" };
  const token = await getStoredBridgeToken();
  if (token) {
    headers["X-Down2u-Token"] = token;
  }
  return headers;
}

async function bridgePing() {
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), 2500);
  try {
    const headers = await buildAuthHeaders(false);
    const tokenUsed = headers["X-Down2u-Token"] || null;
    // Use POST so Chromium/Firefox extensions with host_permissions always send the
    // browser-enforced Origin header (browsers omit Origin on privileged GET requests).
    let res = await fetch(`${BRIDGE_BASE}/api/ping`, {
      method: "POST",
      headers,
      signal: controller.signal
    });
    let postAuthorizedOnLegacyServer = false;
    if (res && (res.status === 404 || res.status === 405 || res.status === 401)) {
      // Graceful fallback for older v2.5.1–v3.0.2 desktop servers that only accept GET /api/ping:
      // a 404 on POST /api/ping proves origin-bound token validation succeeded before route dispatch.
      postAuthorizedOnLegacyServer = res.status === 404 && Boolean(tokenUsed);
      const getRes = await fetch(`${BRIDGE_BASE}/api/ping`, {
        method: "GET",
        headers,
        signal: controller.signal
      });
      if (getRes && getRes.ok) {
        res = getRes;
      }
    }
    if (!res || !res.ok) return { online: false, compatible: false };

    const { parsed, data } = await readJsonPayloadStrict(res);
    if (
      !parsed ||
      typeof data.apiVersion !== "number" ||
      !Number.isFinite(data.apiVersion) ||
      data.apiVersion < 1 ||
      (data.app !== undefined && data.app !== "down2u")
    ) {
      return {
        online: false,
        compatible: false,
        protocolError: true,
        error: "Resposta inválida da ponte down2u."
      };
    }

    const compatible = data.apiVersion >= MIN_SUPPORTED_API_VERSION && data.ready !== false;
    const effectivePaired = Boolean(data.paired || postAuthorizedOnLegacyServer);
    if (compatible && data.authRequired && !effectivePaired && tokenUsed) {
      const currentToken = await getStoredBridgeToken();
      if (currentToken === tokenUsed) {
        await setStoredBridgeToken("");
      }
    }
    return {
      online: true,
      compatible,
      unsupportedVersion: !compatible,
      minApiVersion: MIN_SUPPORTED_API_VERSION,
      ...data,
      paired: effectivePaired
    };
  } catch {
    return { online: false, compatible: false };
  } finally {
    clearTimeout(timer);
  }
}

async function bridgePair(pairingCode) {
  const cleanCode = typeof pairingCode === "string" ? pairingCode.trim() : "";
  if (!cleanCode) {
    return { ok: false, offline: false, error: "Informe o código de pareamento." };
  }
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), 8000);
  try {
    const res = await fetch(`${BRIDGE_BASE}/api/pair`, {
      method: "POST",
      headers: CLIENT_HEADERS,
      body: JSON.stringify({
        pairingCode: cleanCode,
        clientName: isFirefox ? "Firefox Companion v3" : "Chromium Companion v3"
      }),
      signal: controller.signal
    });
    const { parsed, data } = await readJsonPayloadStrict(res);
    if (!res.ok) {
      return {
        ok: false,
        offline: false,
        pairingRequired: true,
        error: (parsed && typeof data.error === "string" && data.error) || `HTTP ${res.status}`
      };
    }
    if (
      !parsed ||
      data.ok !== true ||
      typeof data.token !== "string" ||
      data.token.trim().length < 16
    ) {
      return {
        ok: false,
        offline: false,
        protocolError: true,
        error: "Resposta inválida ao parear com o down2u."
      };
    }
    await setStoredBridgeToken(data.token);
    return { ok: true, paired: true };
  } catch {
    return { ok: false, offline: true, error: "down2u offline" };
  } finally {
    clearTimeout(timer);
  }
}

async function bridgePost(endpoint, payload, timeoutMs = 45000) {
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), timeoutMs);
  try {
    const headers = await buildAuthHeaders(true);
    const tokenUsed = headers["X-Down2u-Token"] || null;
    const res = await fetch(`${BRIDGE_BASE}${endpoint}`, {
      method: "POST",
      headers,
      body: JSON.stringify(payload),
      signal: controller.signal
    });
    const { parsed, data } = await readJsonPayloadStrict(res);
    if (res.status === 401) {
      if (tokenUsed && (await getStoredBridgeToken()) === tokenUsed) {
        await setStoredBridgeToken("");
      }
      return {
        ok: false,
        offline: false,
        pairingRequired: true,
        error: (parsed && typeof data.error === "string" && data.error) || "Pareamento necessário."
      };
    }
    if (!res.ok) {
      return {
        ok: false,
        offline: false,
        error: (parsed && typeof data.error === "string" && data.error) || `HTTP ${res.status}`
      };
    }
    if (!parsed || !validatePostPayload(endpoint, data)) {
      return {
        ok: false,
        offline: false,
        protocolError: true,
        error: "Resposta inválida da ponte down2u."
      };
    }
    return { ok: true, data };
  } catch {
    return { ok: false, offline: true, error: "down2u offline" };
  } finally {
    clearTimeout(timer);
  }
}

async function bridgeQueue() {
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), 3000);
  try {
    const headers = await buildAuthHeaders(false);
    const tokenUsed = headers["X-Down2u-Token"] || null;
    const res = await fetch(`${BRIDGE_BASE}/api/queue`, {
      method: "POST",
      headers,
      signal: controller.signal
    });
    const { parsed, data } = await readJsonPayloadStrict(res);
    if (res.status === 401) {
      if (tokenUsed && (await getStoredBridgeToken()) === tokenUsed) {
        await setStoredBridgeToken("");
      }
      return { ok: false, offline: false, pairingRequired: true };
    }
    if (!res.ok) {
      return {
        ok: false,
        offline: false,
        error: (parsed && typeof data.error === "string" && data.error) || `HTTP ${res.status}`
      };
    }
    if (
      !parsed ||
      typeof data.activeCount !== "number" ||
      !Number.isFinite(data.activeCount) ||
      !Array.isArray(data.items)
    ) {
      return {
        ok: false,
        offline: false,
        protocolError: true,
        error: "Resposta inválida da fila do down2u."
      };
    }
    updateBadgeFromQueue(data.activeCount);
    return { ok: true, data };
  } catch {
    return { ok: false, offline: true };
  } finally {
    clearTimeout(timer);
  }
}

async function bridgeDownload(payload) {
  const result = await bridgePost("/api/download", payload, 45000);
  if (result.ok) {
    startBadgePolling();
  }
  return result;
}

async function bridgeDownloadBatch(payload) {
  const result = await bridgePost("/api/download-batch", payload, 45000);
  if (result.ok) {
    startBadgePolling();
  }
  return result;
}

async function bridgeConvertImage(payload) {
  const result = await bridgePost("/api/convert-image", payload, 45000);
  if (result.ok) {
    startBadgePolling();
  }
  return result;
}

async function bridgeSaveBookmark(payload) {
  return await bridgePost("/api/bookmarks", payload, 8000);
}

async function bridgeJobAction(action, jobId) {
  const allowed = new Set(["pause", "resume", "cancel", "open-folder"]);
  if (!allowed.has(action) || !jobId) {
    return { ok: false, error: "Invalid action" };
  }
  const result = await bridgePost(`/api/job/${action}`, { jobId }, 5000);
  if (result.ok && action !== "open-folder") {
    void bridgeQueue();
  }
  return result;
}

function setBadge(text, color) {
  try {
    if (color && ext.action?.setBadgeBackgroundColor) {
      ext.action.setBadgeBackgroundColor({ color });
    }
    if (ext.action?.setBadgeTextColor) {
      ext.action.setBadgeTextColor({ color: "#111218" });
    }
    if (ext.action?.setBadgeText) {
      ext.action.setBadgeText({ text });
    }
  } catch {
    // Ignore badge errors
  }
}

function flashBadge(text, color) {
  setBadge(text, color);
  setTimeout(() => {
    if (lastActiveCount === 0) {
      void refreshBadgeForActiveTab();
    }
  }, 2400);
}

async function refreshBadgeForActiveTab() {
  // Smart badge priority: active down2u downloads ALWAYS take priority
  if (lastActiveCount > 0) return;

  if (streamOptions.detectionPaused) {
    setBadge("||", "#64748B");
    return;
  }

  try {
    if (!ext.tabs?.query) {
      setBadge("", null);
      return;
    }
    const tabs = await ext.tabs.query({ active: true, currentWindow: true });
    const tab = Array.isArray(tabs) ? tabs[0] : null;
    if (!tab || typeof tab.id !== "number") {
      setBadge("", null);
      return;
    }
    await ensureSessionHydrated();
    const count = sessionEntries.filter(
      (e) => e.tabId === tab.id && Boolean(e.incognito) === Boolean(tab.incognito)
    ).length;
    if (count > 0) {
      setBadge(String(count > 99 ? "99+" : count), "#6EE7B7");
    } else {
      setBadge("", null);
    }
  } catch {
    // Ignore query failures in restricted contexts
  }
}

function updateBadgeFromQueue(activeCount) {
  const count = Math.max(0, Number(activeCount) || 0);
  if (count > 0) {
    setBadge(String(count > 99 ? "99+" : count), "#A7CCF7");
    if (!queuePollTimer) {
      scheduleNextPoll();
    }
  } else {
    stopBadgePolling();
    if (lastActiveCount > 0) {
      flashBadge("✓", "#6EE7B7");
    } else {
      void refreshBadgeForActiveTab();
    }
  }
  lastActiveCount = count;
}

function startBadgePolling() {
  if (lastActiveCount === 0) {
    setBadge("1", "#A7CCF7");
    lastActiveCount = 1;
  }
  void bridgeQueue();
  if (!queuePollTimer) {
    scheduleNextPoll();
  }
}

function scheduleNextPoll() {
  stopBadgePolling();
  queuePollTimer = setTimeout(async () => {
    queuePollTimer = null;
    const res = await bridgeQueue();
    if (!res.ok) {
      lastActiveCount = 0;
      void refreshBadgeForActiveTab();
      clearBadgeAlarm();
    }
  }, 2200);
  try {
    if (ext.alarms) {
      ext.alarms.create(BADGE_ALARM_NAME, { delayInMinutes: 0.5 });
    }
  } catch {
    // Ignore alarm unavailability
  }
}

function clearBadgeAlarm() {
  try {
    if (ext.alarms) {
      ext.alarms.clear(BADGE_ALARM_NAME);
    }
  } catch {
    // Ignore alarm unavailability
  }
}

function stopBadgePolling() {
  if (queuePollTimer) {
    clearTimeout(queuePollTimer);
    queuePollTimer = null;
  }
  clearBadgeAlarm();
}

if (ext.alarms && ext.alarms.onAlarm) {
  ext.alarms.onAlarm.addListener(async (alarm) => {
    if (alarm && alarm.name === BADGE_ALARM_NAME) {
      const res = await bridgeQueue();
      if (!res.ok) {
        lastActiveCount = 0;
        void refreshBadgeForActiveTab();
        clearBadgeAlarm();
      }
    }
  });
}

// ==================== NOTIFICATIONS & DIRECT BROWSER DOWNLOADS ====================

function showExtensionNotification(title, message, isDetection = false) {
  if (!ext.notifications?.create) return;
  if (streamOptions.disableAllNotifications) return;
  if (isDetection && streamOptions.disableDetectionNotifications) return;
  try {
    ext.notifications.create(`d2u_${Date.now()}_${Math.random().toString(36).slice(2, 6)}`, {
      type: "basic",
      iconUrl: ext.runtime?.getURL ? ext.runtime.getURL("icons/icon-128.png") : "icons/icon-128.png",
      title: String(title || "down2u Companion"),
      message: String(message || "")
    });
  } catch {
    // Ignore notification errors
  }
}

function queueDetectionNotification(entry) {
  if (streamOptions.disableAllNotifications || streamOptions.disableDetectionNotifications) return;
  if (entry.incognito) return; // Never leak incognito URLs/titles into OS notifications
  notifPendingBatch.push(entry);
  if (notifDebounceTimer) return;
  notifDebounceTimer = setTimeout(() => {
    notifDebounceTimer = null;
    const batch = notifPendingBatch.splice(0, notifPendingBatch.length);
    if (batch.length === 0) return;
    if (batch.length === 1) {
      const item = batch[0];
      showExtensionNotification(
        t("notifSingleTitle"),
        `${item.format} · ${item.filename || item.hostname}`,
        true
      );
    } else {
      showExtensionNotification(
        t("notifMultiTitle", batch.length),
        batch.slice(0, 3).map((b) => `${b.format}: ${b.filename}`).join(" | "),
        true
      );
    }
  }, 900);
}

async function triggerDirectBrowserDownload(entry) {
  if (!ext.downloads?.download || !entry?.url) {
    return { ok: false, error: "Browser downloads API unavailable." };
  }
  try {
    const safeName = Detector
      ? Detector.sanitizeFilenameBase(entry.filename || "media", "media")
      : (entry.filename || "media");
    const dlOpts = {
      url: entry.url,
      filename: entry.extension && !safeName.toLowerCase().endsWith("." + entry.extension.toLowerCase())
        ? `${safeName}.${entry.extension}`
        : safeName,
      saveAs: false
    };
    // Firefox supports Referer headers and incognito flag on downloads.download
    if (isPromiseApi) {
      if (entry.incognito) dlOpts.incognito = true;
      if (streamOptions.sendHeadersToApp !== false && entry.headers?.referer) {
        dlOpts.headers = [{ name: "Referer", value: entry.headers.referer }];
      }
      await ext.downloads.download(dlOpts);
    } else {
      await new Promise((resolve, reject) => {
        ext.downloads.download(dlOpts, (downloadId) => {
          const err = ext.runtime?.lastError;
          if (err || !downloadId) reject(new Error(err?.message || "Download failed"));
          else resolve(downloadId);
        });
      });
    }
    return { ok: true };
  } catch (err) {
    showExtensionNotification(t("notifErrorTitle"), err?.message || "Download failed", false);
    return { ok: false, error: err?.message || "Download failed" };
  }
}

// ==================== CLEAN-ROOM MV3 NETWORK STREAM DETECTOR LISTENERS ====================

async function recordDetectedEntry(entry) {
  await ensureSessionHydrated();
  if (streamOptions.detectionPaused) return;

  // Deduplicate same URL in same tab + incognito context, keeping freshest headers
  const existingIdx = sessionEntries.findIndex(
    (e) => e.url === entry.url && e.tabId === entry.tabId && Boolean(e.incognito) === Boolean(entry.incognito)
  );
  if (existingIdx >= 0) {
    const prev = sessionEntries[existingIdx];
    sessionEntries[existingIdx] = {
      ...prev,
      ...entry,
      headers: {
        referer: entry.headers?.referer || prev.headers?.referer || "",
        origin: entry.headers?.origin || prev.headers?.origin || "",
        userAgent: entry.headers?.userAgent || prev.headers?.userAgent || "",
        cookie: entry.headers?.cookie || prev.headers?.cookie || ""
      }
    };
    await persistSessionEntries();
    return;
  }

  sessionEntries.unshift(entry);
  await persistSessionEntries();
  void refreshBadgeForActiveTab();

  // Auto-download opt-in for non-manifest files (never spams notifications)
  if (streamOptions.autoDownloadEnabled && !entry.isManifest) {
    void triggerDirectBrowserDownload(entry);
  } else {
    queueDetectionNotification(entry);
  }
}

async function resolveTabMetadata(tabId) {
  if (typeof tabId !== "number" || tabId < 0) {
    return { title: "", url: "", incognito: false, possibleDrm: false };
  }
  const cached = tabMetaCache.get(tabId);
  if (cached && cached.title) return cached;
  try {
    if (ext.tabs?.get) {
      const tab = await ext.tabs.get(tabId);
      if (tab) {
        const meta = {
          title: tab.title || cached?.title || "",
          url: tab.url || cached?.url || "",
          incognito: Boolean(tab.incognito),
          possibleDrm: Boolean(cached?.possibleDrm)
        };
        tabMetaCache.set(tabId, meta);
        return meta;
      }
    }
  } catch {
    // Tab may have closed
  }
  return cached || { title: "", url: "", incognito: false, possibleDrm: false };
}

function registerWebRequestListeners() {
  if (!Detector || !ext.webRequest || !requestHeaderCache) return;

  const filter = { urls: ["<all_urls>"] };
  const reqExtraSpec = isPromiseApi ? ["requestHeaders"] : ["requestHeaders", "extraHeaders"];
  const respExtraSpec = isPromiseApi ? ["responseHeaders"] : ["responseHeaders", "extraHeaders"];

  function safeAddListener(eventObj, fn, spec) {
    if (!eventObj || typeof eventObj.addListener !== "function") return;
    try {
      eventObj.addListener(fn, filter, spec);
    } catch {
      // Fallback without extraHeaders if browser rejects it
      const fallbackSpec = spec.filter((s) => s !== "extraHeaders");
      try {
        eventObj.addListener(fn, filter, fallbackSpec);
      } catch {
        // Ignore unsupported listener spec
      }
    }
  }

  safeAddListener(ext.webRequest.onBeforeSendHeaders, (details) => {
    if (!details || !details.requestId || details.tabId < 0) return;
    const reqHeaders = Detector.parseHeaderList(details.requestHeaders);
    requestHeaderCache.set(details.requestId, {
      url: details.url,
      tabId: details.tabId,
      documentUrl: details.documentUrl || "",
      originUrl: details.originUrl || "",
      initiator: details.initiator || "",
      headers: reqHeaders
    });
  }, reqExtraSpec);

  safeAddListener(ext.webRequest.onHeadersReceived, (details) => {
    if (!details || !details.url || details.tabId < 0) return;
    if (streamOptions.detectionPaused) return;
    if (typeof details.statusCode === "number" && (details.statusCode < 200 || details.statusCode >= 400)) {
      return;
    }

    const cachedReq = requestHeaderCache.get(details.requestId);
    const respHeaders = Detector.parseHeaderList(details.responseHeaders);
    const contentType = respHeaders["content-type"] || "";
    const contentLengthRaw = respHeaders["content-length"];
    const contentLength = contentLengthRaw && /^\d+$/.test(contentLengthRaw.trim())
      ? Number(contentLengthRaw.trim())
      : null;

    const reqHeaders = cachedReq?.headers || {};
    const tabMetaSync = tabMetaCache.get(details.tabId) || { title: "", url: "", incognito: false, possibleDrm: false };

    const candidate = Detector.detectNetworkMedia({
      url: details.url,
      contentType,
      contentLength,
      tabId: details.tabId,
      tabTitle: tabMetaSync.title,
      incognito: tabMetaSync.incognito,
      possibleDrm: tabMetaSync.possibleDrm,
      documentUrl: details.documentUrl || cachedReq?.documentUrl || tabMetaSync.url,
      originUrl: details.originUrl || cachedReq?.originUrl || "",
      initiator: details.initiator || cachedReq?.initiator || "",
      requestHeaders: reqHeaders
    }, streamOptions);

    if (!candidate) return;

    void (async () => {
      const freshTab = await resolveTabMetadata(details.tabId);
      candidate.tabTitle = freshTab.title || candidate.tabTitle;
      candidate.incognito = Boolean(freshTab.incognito);
      candidate.possibleDrm = Boolean(freshTab.possibleDrm);
      if (!candidate.headers.referer && freshTab.url && /^https?:\/\//i.test(freshTab.url)) {
        candidate.headers.referer = freshTab.url;
      }
      await recordDetectedEntry(candidate);
    })();
  }, respExtraSpec);

  if (ext.webRequest.onCompleted?.addListener) {
    ext.webRequest.onCompleted.addListener((details) => {
      if (details?.requestId) requestHeaderCache.delete(details.requestId);
    }, filter);
  }
  if (ext.webRequest.onErrorOccurred?.addListener) {
    ext.webRequest.onErrorOccurred.addListener((details) => {
      if (details?.requestId) requestHeaderCache.delete(details.requestId);
    }, filter);
  }
}

registerWebRequestListeners();

// Tab lifecycle cleanup & metadata tracking (top-level MV3 listeners)
if (ext.tabs?.onRemoved?.addListener) {
  ext.tabs.onRemoved.addListener(async (tabId) => {
    tabMetaCache.delete(tabId);
    await ensureSessionHydrated();
    const before = sessionEntries.length;
    sessionEntries = sessionEntries.filter((e) => e.tabId !== tabId);
    if (sessionEntries.length !== before) {
      await persistSessionEntries();
      void refreshBadgeForActiveTab();
    }
  });
}

if (ext.tabs?.onUpdated?.addListener) {
  ext.tabs.onUpdated.addListener(async (tabId, changeInfo, tab) => {
    const prev = tabMetaCache.get(tabId) || { title: "", url: "", incognito: false, possibleDrm: false };
    const nextUrl = changeInfo?.url || tab?.url || prev.url;
    const nextTitle = changeInfo?.title || tab?.title || prev.title;
    const urlChanged = Boolean(changeInfo?.url && prev.url && changeInfo.url !== prev.url);

    tabMetaCache.set(tabId, {
      title: nextTitle,
      url: nextUrl,
      incognito: Boolean(tab?.incognito ?? prev.incognito),
      possibleDrm: urlChanged ? false : prev.possibleDrm
    });

    if (urlChanged) {
      await ensureSessionHydrated();
      const before = sessionEntries.length;
      sessionEntries = sessionEntries.filter((e) => e.tabId !== tabId);
      if (sessionEntries.length !== before) {
        await persistSessionEntries();
        void refreshBadgeForActiveTab();
      }
    }
  });
}

if (ext.tabs?.onActivated?.addListener) {
  ext.tabs.onActivated.addListener(() => {
    void refreshBadgeForActiveTab();
  });
}

// Global keyboard commands (popup & side panel)
if (ext.commands?.onCommand?.addListener) {
  ext.commands.onCommand.addListener(async (command) => {
    if (command === "open-side-panel") {
      try {
        if (ext.sidePanel?.open && ext.tabs?.query) {
          const [tab] = await ext.tabs.query({ active: true, currentWindow: true });
          if (tab?.windowId !== undefined) {
            await ext.sidePanel.open({ windowId: tab.windowId });
          }
        } else if (ext.sidebarAction?.open) {
          await ext.sidebarAction.open();
        }
      } catch {
        // Side panel API may require user gesture in some contexts
      }
    }
  });
}

// ==================== MESSAGE ROUTER ====================

ext.runtime.onMessage.addListener((msg, sender, sendResponse) => {
  if (!msg || typeof msg !== "object") return false;

  let task = null;
  if (msg.type === "DOWN2U_PING") {
    task = bridgePing();
  } else if (msg.type === "DOWN2U_PAIR") {
    task = bridgePair(msg.pairingCode);
  } else if (msg.type === "DOWN2U_UNPAIR") {
    task = setStoredBridgeToken("").then(() => ({ ok: true }));
  } else if (msg.type === "DOWN2U_ANALYZE") {
    const body = { url: msg.url };
    if (msg.context) body.context = msg.context;
    task = bridgePost("/api/analyze", body, 60000);
  } else if (msg.type === "DOWN2U_DOWNLOAD") {
    task = bridgeDownload(msg.payload);
  } else if (msg.type === "DOWN2U_DOWNLOAD_BATCH") {
    task = bridgeDownloadBatch(msg.payload);
  } else if (msg.type === "DOWN2U_CONVERT_IMAGE") {
    task = bridgeConvertImage(msg.payload);
  } else if (msg.type === "DOWN2U_SAVE_BOOKMARK") {
    task = bridgeSaveBookmark(msg.payload);
  } else if (msg.type === "DOWN2U_QUEUE") {
    task = bridgeQueue();
  } else if (msg.type === "DOWN2U_JOB_ACTION") {
    task = bridgeJobAction(msg.action, msg.jobId);
  } else if (msg.type === "DOWN2U_HISTORY_CHECK") {
    task = bridgePost("/api/history/check", { url: msg.url }, 4000);
  } else if (msg.type === "DOWN2U_OPEN_ANALYZE") {
    task = bridgePost("/api/open-analyze", { url: msg.url, context: msg.context }, 5000);
  } else if (msg.type === "DOWN2U_GET_STREAMS") {
    task = (async () => {
      await ensureSessionHydrated();
      const scope = msg.scope || "tab";
      const sourceList = scope === "previous" ? await getPreviousSessionsEntries() : sessionEntries;
      const items = Detector
        ? Detector.filterEntriesForScope(sourceList, {
            scope: scope === "previous" ? "session" : scope,
            activeTabId: typeof msg.tabId === "number" ? msg.tabId : -1,
            isIncognitoContext: Boolean(msg.incognito),
            query: msg.query || "",
            limit: msg.limit || streamOptions.maxVisiblePopup || 50
          })
        : [];
      return {
        ok: true,
        paused: Boolean(streamOptions.detectionPaused),
        options: streamOptions,
        items
      };
    })();
  } else if (msg.type === "DOWN2U_CLEAR_STREAMS") {
    task = (async () => {
      await ensureSessionHydrated();
      const scope = msg.scope || "tab";
      if (scope === "previous") {
        if (ext.storage?.local) await ext.storage.local.remove(PREVIOUS_STREAMS_KEY);
      } else if (scope === "tab" && typeof msg.tabId === "number") {
        sessionEntries = sessionEntries.filter((e) => e.tabId !== msg.tabId);
        await persistSessionEntries();
      } else {
        sessionEntries = sessionEntries.filter((e) => Boolean(e.incognito) !== Boolean(msg.incognito));
        await persistSessionEntries();
      }
      void refreshBadgeForActiveTab();
      return { ok: true };
    })();
  } else if (msg.type === "DOWN2U_DELETE_STREAM") {
    task = (async () => {
      await ensureSessionHydrated();
      const id = msg.id;
      if (msg.scope === "previous") {
        const prev = await getPreviousSessionsEntries();
        const next = prev.filter((e) => e.id !== id);
        if (ext.storage?.local) await ext.storage.local.set({ [PREVIOUS_STREAMS_KEY]: next });
      } else {
        sessionEntries = sessionEntries.filter((e) => e.id !== id);
        await persistSessionEntries();
      }
      void refreshBadgeForActiveTab();
      return { ok: true };
    })();
  } else if (msg.type === "DOWN2U_TOGGLE_PAUSE_DETECTION") {
    task = (async () => {
      await ensureSessionHydrated();
      const nextPaused = typeof msg.paused === "boolean" ? msg.paused : !streamOptions.detectionPaused;
      return await saveStreamOptions({ ...streamOptions, detectionPaused: nextPaused });
    })();
  } else if (msg.type === "DOWN2U_GET_OPTIONS") {
    task = loadStreamOptions().then((options) => ({ ok: true, options }));
  } else if (msg.type === "DOWN2U_SAVE_OPTIONS") {
    task = saveStreamOptions(msg.options);
  } else if (msg.type === "DOWN2U_DIRECT_DOWNLOAD") {
    task = triggerDirectBrowserDownload(msg.entry);
  } else if (msg.type === "DOWN2U_NOTIFY") {
    showExtensionNotification(msg.title || t("notifCopiedTitle"), msg.message || "", false);
    task = Promise.resolve({ ok: true });
  } else if (msg.type === "DOWN2U_DRM_SIGNAL") {
    task = (async () => {
      const tabId = sender?.tab?.id;
      if (typeof tabId === "number" && tabId >= 0) {
        const prev = tabMetaCache.get(tabId) || { title: sender.tab.title || "", url: sender.tab.url || "", incognito: Boolean(sender.tab.incognito), possibleDrm: false };
        prev.possibleDrm = true;
        tabMetaCache.set(tabId, prev);
        await ensureSessionHydrated();
        let changed = false;
        for (const e of sessionEntries) {
          if (e.tabId === tabId && !e.possibleDrm) {
            e.possibleDrm = true;
            changed = true;
          }
        }
        if (changed) await persistSessionEntries();
      }
      return { ok: true };
    })();
  } else if (msg.type === "DOWN2U_OPEN_SIDEPANEL") {
    task = (async () => {
      try {
        if (ext.sidePanel?.open && typeof msg.windowId === "number") {
          await ext.sidePanel.open({ windowId: msg.windowId });
          return { ok: true };
        }
        if (ext.sidebarAction?.open) {
          await ext.sidebarAction.open();
          return { ok: true };
        }
      } catch (err) {
        return { ok: false, error: err?.message || "Side panel unavailable" };
      }
      return { ok: false, error: "Side panel unavailable" };
    })();
  }

  if (!task) return false;

  if (isPromiseApi || typeof sendResponse !== "function") {
    return task;
  }

  task
    .then(sendResponse)
    .catch((err) => sendResponse({ ok: false, offline: false, error: err?.message || "Bridge error" }));
  return true;
});

// ==================== CONTEXT MENUS ====================

function removeAllContextMenusCompat() {
  if (!ext.contextMenus || typeof ext.contextMenus.removeAll !== "function") {
    return Promise.resolve();
  }
  if (isPromiseApi) {
    return Promise.resolve(ext.contextMenus.removeAll());
  }
  return new Promise((resolve, reject) => {
    try {
      const maybe = ext.contextMenus.removeAll(() => {
        const err = ext.runtime?.lastError;
        if (err) reject(new Error(err.message || "contextMenus.removeAll failed"));
        else resolve();
      });
      if (maybe && typeof maybe.then === "function") {
        maybe.then(resolve, reject);
      }
    } catch (err) {
      reject(err);
    }
  });
}

function createContextMenuCompat(item) {
  if (!ext.contextMenus || typeof ext.contextMenus.create !== "function") {
    return Promise.resolve();
  }
  if (isPromiseApi) {
    return Promise.resolve(ext.contextMenus.create(item));
  }
  return new Promise((resolve) => {
    try {
      ext.contextMenus.create(item, () => {
        void ext.runtime?.lastError;
        resolve();
      });
    } catch {
      resolve();
    }
  });
}

function setupContextMenus() {
  contextMenuSetupChain = contextMenuSetupChain
    .catch(() => {})
    .then(async () => {
      await removeAllContextMenusCompat();
      for (const item of CONTEXT_MENU_ITEMS) {
        await createContextMenuCompat(item);
      }
    })
    .catch((err) => {
      if (typeof console !== "undefined" && typeof console.warn === "function") {
        console.warn("[down2u] Context menu setup error:", err?.message || err);
      }
    });
  return contextMenuSetupChain;
}

ext.runtime.onInstalled.addListener(() => {
  void loadStreamOptions();
  void setupContextMenus();
});
if (ext.runtime.onStartup) {
  ext.runtime.onStartup.addListener(() => {
    void loadStreamOptions();
    void setupContextMenus();
  });
}

const PLATFORM_EXTRACTOR_DOMAINS = [
  "youtube.com", "youtu.be", "youtube-nocookie.com",
  "instagram.com", "instagr.am",
  "tiktok.com",
  "facebook.com", "fb.watch", "fb.com",
  "x.com", "twitter.com", "fxtwitter.com", "vxtwitter.com",
  "bsky.app", "bluesky.app",
  "pinterest.com", "pin.it",
  "reddit.com", "redd.it",
  "vimeo.com",
  "dailymotion.com", "dai.ly",
  "bilibili.com", "b23.tv", "bilibili.tv",
  "streamable.com",
  "tumblr.com",
  "vk.com", "vkvideo.ru", "vk.ru", "vkplay.live",
  "threads.net", "threads.com",
  "rumble.com",
  "odysee.com", "lbry.tv",
  "kwai.com", "kw.ai",
  "twitch.tv",
  "kick.com",
  "snapchat.com",
  "bitchute.com",
  "medal.tv",
  "nicovideo.jp", "nico.ms",
  "soundcloud.com", "bandcamp.com", "mixcloud.com"
];

const RESTRICTED_MEDIA_CDN_DOMAINS = [
  "googlevideo.com",
  "video.twimg.com",
  "v.redd.it",
  "fbcdn.net",
  "cdninstagram.com",
  "tiktokcdn.com",
  "ttvnw.net",
  "vimeocdn.com"
];

function isPrivateOrLoopbackHost(hostname) {
  const h = (hostname || "").toLowerCase().replace(/^\[|\]$/g, "");
  if (!h) return true;
  if (h === "localhost" || h.endsWith(".localhost") || h.endsWith(".local")) return true;
  if (
    h === "::1" ||
    h === "0.0.0.0" ||
    h.startsWith("127.") ||
    h.startsWith("10.") ||
    h.startsWith("192.168.") ||
    h.startsWith("169.254.")
  ) {
    return true;
  }
  const m = /^172\.(\d{1,3})\./.exec(h);
  if (m) {
    const oct = Number(m[1]);
    if (oct >= 16 && oct <= 31) return true;
  }
  if (/^(fc|fd|fe8|fe9|fea|feb)/i.test(h)) return true;
  return false;
}

function parseEligiblePublicHttpUrl(rawUrl) {
  if (typeof rawUrl !== "string") return null;
  const trimmed = rawUrl.trim();
  if (!trimmed) return null;
  try {
    const parsed = new URL(trimmed);
    if (parsed.protocol !== "http:" && parsed.protocol !== "https:") return null;
    if (parsed.username || parsed.password) return null;
    if (isPrivateOrLoopbackHost(parsed.hostname)) return null;
    return parsed;
  } catch {
    return null;
  }
}

function hostMatchesDomainList(hostname, domains) {
  const h = (hostname || "").toLowerCase().replace(/^www\./, "");
  return domains.some((d) => h === d || h.endsWith("." + d));
}

function isEligibleDirectMediaSrc(rawSrcUrl, menuItemId) {
  const parsed = parseEligiblePublicHttpUrl(rawSrcUrl);
  if (!parsed) return false;

  if (hostMatchesDomainList(parsed.hostname, RESTRICTED_MEDIA_CDN_DOMAINS)) {
    return false;
  }

  const lowerPath = parsed.pathname.toLowerCase();
  if (lowerPath.endsWith(".m3u8") || lowerPath.endsWith(".mpd")) {
    return false;
  }

  if (menuItemId === "down2u-thumb-jpg" || menuItemId === "down2u-sub-txt") {
    return false;
  }

  return true;
}

function resolveContextMenuTargetUrl(info, tab) {
  const menuItemId = info?.menuItemId || "";
  const linkParsed = parseEligiblePublicHttpUrl(info?.linkUrl);
  const pageParsed = parseEligiblePublicHttpUrl(info?.pageUrl) || parseEligiblePublicHttpUrl(tab?.url);

  if (menuItemId === "down2u-download-image" || menuItemId === "down2u-convert-image-png") {
    const imgParsed = parseEligiblePublicHttpUrl(info?.srcUrl);
    if (imgParsed) return imgParsed.href;
  }

  const isMediaContext =
    info?.mediaType !== "image" &&
    typeof info?.srcUrl === "string" &&
    info.srcUrl.trim().length > 0;
  if (isMediaContext && isEligibleDirectMediaSrc(info.srcUrl, menuItemId)) {
    if (linkParsed && hostMatchesDomainList(linkParsed.hostname, PLATFORM_EXTRACTOR_DOMAINS)) {
      return linkParsed.href;
    }
    if (!linkParsed && pageParsed && hostMatchesDomainList(pageParsed.hostname, PLATFORM_EXTRACTOR_DOMAINS)) {
      return pageParsed.href;
    }
    const directSrc = parseEligiblePublicHttpUrl(info.srcUrl);
    if (directSrc) return directSrc.href;
  }

  if (linkParsed) {
    return linkParsed.href;
  }

  if (pageParsed) {
    return pageParsed.href;
  }

  return null;
}

ext.contextMenus.onClicked.addListener(async (info, tab) => {
  const pageUrl = parseEligiblePublicHttpUrl(info?.pageUrl)?.href || parseEligiblePublicHttpUrl(tab?.url)?.href || "";
  const context = buildContextForBridge({ referer: pageUrl, tabTitle: tab?.title || "" });

  if (info.menuItemId === "down2u-save-page-images") {
    if (tab && typeof tab.id === "number" && ext.tabs?.sendMessage) {
      try {
        const scanned = await ext.tabs.sendMessage(tab.id, { type: "DOWN2U_SCAN_PAGE_MEDIA" });
        const imgs = Array.isArray(scanned?.images) ? scanned.images.slice(0, 60) : [];
        if (imgs.length > 0) {
          const res = await bridgeDownloadBatch({
            items: imgs.map((img) => ({
              url: img.url,
              title: img.alt || tab.title || "",
              mode: "ImageOrCarousel",
              mediaKind: "Image"
            })),
            context
          });
          if (res.ok) {
            showExtensionNotification(t("appName"), t("batchSentToast", res.data.count || imgs.length), false);
          }
          return;
        }
      } catch {
        // Fallback to sending page URL for gallery-dl / extractor analysis
      }
    }
    if (pageUrl) {
      await bridgeDownload({ url: pageUrl, mode: "ImageOrCarousel", context });
    }
    return;
  }

  const targetUrl = resolveContextMenuTargetUrl(info, tab);
  if (!targetUrl) return;

  if (info.menuItemId === "down2u-quick-mp4") {
    await bridgeDownload({
      url: targetUrl,
      mode: "QuickMp4",
      videoQuality: "Best",
      videoContainer: "Mp4",
      context
    });
  } else if (info.menuItemId === "down2u-audio-mp3") {
    await bridgeDownload({
      url: targetUrl,
      mode: "AudioOnly",
      audioFormat: "Mp3",
      audioBitrate: "Kbps320",
      context
    });
  } else if (info.menuItemId === "down2u-thumb-jpg") {
    await bridgeDownload({
      url: targetUrl,
      mode: "ThumbnailOnly",
      thumbnailFormat: "Jpg",
      context
    });
  } else if (info.menuItemId === "down2u-sub-txt") {
    await bridgeDownload({
      url: targetUrl,
      mode: "SubtitlesOnly",
      subtitleFormat: "Txt",
      context
    });
  } else if (info.menuItemId === "down2u-download-image") {
    await bridgeDownloadBatch({
      items: [{ url: targetUrl, title: tab?.title || "", mode: "ImageOrCarousel", mediaKind: "Image" }],
      context
    });
  } else if (info.menuItemId === "down2u-convert-image-png") {
    await bridgeConvertImage({
      url: targetUrl,
      targetFormat: "Png",
      title: tab?.title || "",
      context
    });
  } else if (info.menuItemId === "down2u-save-bookmark") {
    const res = await bridgeSaveBookmark({
      url: targetUrl,
      title: tab?.title || targetUrl
    });
    if (res.ok) {
      showExtensionNotification(t("appName"), t("bookmarkedToast"), false);
    }
  }
});

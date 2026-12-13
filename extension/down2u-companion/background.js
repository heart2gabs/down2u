const isPromiseApi = typeof globalThis.browser !== "undefined";
const ext = globalThis.browser ?? globalThis.chrome;
const BRIDGE_BASE = "http://127.0.0.1:47291";
const BRIDGE_TOKEN_STORAGE_KEY = "bridgeSessionToken";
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
    title: "Baixar áudio com down2u (MP3 320 kbps)",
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
  }
];

let queuePollTimer = null;
let lastActiveCount = 0;
let cachedBridgeToken = null;
let contextMenuSetupChain = Promise.resolve();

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
  if (endpoint === "/api/download") {
    return data.ok === true && typeof data.jobId === "string" && data.jobId.length > 0;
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
    const res = await fetch(`${BRIDGE_BASE}/api/ping`, {
      method: "GET",
      headers,
      signal: controller.signal
    });
    if (!res.ok) return { online: false, compatible: false };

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
    if (compatible && data.authRequired && !data.paired && cachedBridgeToken) {
      await setStoredBridgeToken("");
    }
    return {
      online: true,
      compatible,
      unsupportedVersion: !compatible,
      minApiVersion: MIN_SUPPORTED_API_VERSION,
      ...data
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
        clientName: isPromiseApi ? "Firefox Companion" : "Chromium Companion"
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
    const res = await fetch(`${BRIDGE_BASE}${endpoint}`, {
      method: "POST",
      headers,
      body: JSON.stringify(payload),
      signal: controller.signal
    });
    const { parsed, data } = await readJsonPayloadStrict(res);
    if (res.status === 401) {
      await setStoredBridgeToken("");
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
    const res = await fetch(`${BRIDGE_BASE}/api/queue`, {
      method: "GET",
      headers,
      signal: controller.signal
    });
    const { parsed, data } = await readJsonPayloadStrict(res);
    if (res.status === 401) {
      await setStoredBridgeToken("");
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
    if (color) {
      ext.action.setBadgeBackgroundColor({ color });
    }
    if (ext.action.setBadgeTextColor) {
      ext.action.setBadgeTextColor({ color: "#111218" });
    }
    ext.action.setBadgeText({ text });
  } catch {
    // Ignore badge errors
  }
}

function flashBadge(text, color) {
  setBadge(text, color);
  setTimeout(() => {
    if (lastActiveCount === 0) {
      setBadge("", null);
    }
  }, 2400);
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
      setBadge("", null);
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
      setBadge("", null);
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
        setBadge("", null);
        clearBadgeAlarm();
      }
    }
  });
}

ext.runtime.onMessage.addListener((msg, _sender, sendResponse) => {
  if (!msg || typeof msg !== "object") return false;

  let task = null;
  if (msg.type === "DOWN2U_PING") {
    task = bridgePing();
  } else if (msg.type === "DOWN2U_PAIR") {
    task = bridgePair(msg.pairingCode);
  } else if (msg.type === "DOWN2U_UNPAIR") {
    task = setStoredBridgeToken("").then(() => ({ ok: true }));
  } else if (msg.type === "DOWN2U_ANALYZE") {
    task = bridgePost("/api/analyze", { url: msg.url }, 60000);
  } else if (msg.type === "DOWN2U_DOWNLOAD") {
    task = bridgeDownload(msg.payload);
  } else if (msg.type === "DOWN2U_QUEUE") {
    task = bridgeQueue();
  } else if (msg.type === "DOWN2U_JOB_ACTION") {
    task = bridgeJobAction(msg.action, msg.jobId);
  } else if (msg.type === "DOWN2U_HISTORY_CHECK") {
    task = bridgePost("/api/history/check", { url: msg.url }, 4000);
  } else if (msg.type === "DOWN2U_OPEN_ANALYZE") {
    task = bridgePost("/api/open-analyze", { url: msg.url }, 5000);
  }

  if (!task) return false;

  // Firefox native browser.* API resolves returned Promises; Chromium chrome.* uses sendResponse + return true
  if (isPromiseApi) {
    return task;
  }

  task
    .then(sendResponse)
    .catch((err) => sendResponse({ ok: false, offline: false, error: err?.message || "Bridge error" }));
  return true;
});

function removeAllContextMenusCompat() {
  if (!ext.contextMenus || typeof ext.contextMenus.removeAll !== "function") {
    return Promise.resolve();
  }
  if (isPromiseApi) {
    // Firefox Promise API rejects unexpected callback arguments (BUG-030)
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
  void setupContextMenus();
});
if (ext.runtime.onStartup) {
  ext.runtime.onStartup.addListener(() => {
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

  // Ephemeral/segmented platform CDNs should go through the page/link platform extractor
  if (hostMatchesDomainList(parsed.hostname, RESTRICTED_MEDIA_CDN_DOMAINS)) {
    return false;
  }

  // Adaptive streaming manifests often depend on page origin/session context
  const lowerPath = parsed.pathname.toLowerCase();
  if (lowerPath.endsWith(".m3u8") || lowerPath.endsWith(".mpd")) {
    return false;
  }

  // Thumbnail-only and subtitle-only actions target page/link metadata rather than a bare media file
  if (menuItemId === "down2u-thumb-jpg" || menuItemId === "down2u-sub-txt") {
    return false;
  }

  return true;
}

function resolveContextMenuTargetUrl(info, tab) {
  const menuItemId = info?.menuItemId || "";
  const linkParsed = parseEligiblePublicHttpUrl(info?.linkUrl);
  const pageParsed = parseEligiblePublicHttpUrl(info?.pageUrl) || parseEligiblePublicHttpUrl(tab?.url);

  // 1. Selected media player (<video>/<audio>) with an eligible public HTTP(S) direct source (BUG-036)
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

  // 2. Link context (also serves as safe fallback for blob:/restricted video wrapped in a link)
  if (linkParsed) {
    return linkParsed.href;
  }

  // 3. Page fallback (safe alternative for blob:/MSE/restricted streams)
  if (pageParsed) {
    return pageParsed.href;
  }

  return null;
}

ext.contextMenus.onClicked.addListener(async (info, tab) => {
  const targetUrl = resolveContextMenuTargetUrl(info, tab);
  if (!targetUrl) return;

  if (info.menuItemId === "down2u-quick-mp4") {
    await bridgeDownload({
      url: targetUrl,
      mode: "QuickMp4",
      videoQuality: "Best",
      videoContainer: "Mp4"
    });
  } else if (info.menuItemId === "down2u-audio-mp3") {
    await bridgeDownload({
      url: targetUrl,
      mode: "AudioOnly",
      audioFormat: "Mp3",
      audioBitrate: "Kbps320"
    });
  } else if (info.menuItemId === "down2u-thumb-jpg") {
    await bridgeDownload({
      url: targetUrl,
      mode: "ThumbnailOnly",
      thumbnailFormat: "Jpg"
    });
  } else if (info.menuItemId === "down2u-sub-txt") {
    await bridgeDownload({
      url: targetUrl,
      mode: "SubtitlesOnly",
      subtitleFormat: "Txt"
    });
  }
});

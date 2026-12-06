const ext = globalThis.browser ?? globalThis.chrome;
const BRIDGE_BASE = "http://127.0.0.1:47291";
const CLIENT_HEADERS = {
  "Content-Type": "application/json",
  "X-Down2u-Client": "extension"
};

const BADGE_ALARM_NAME = "down2u-badge-poll";
let queuePollTimer = null;
let lastActiveCount = 0;

async function bridgePing() {
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), 2500);
  try {
    const res = await fetch(`${BRIDGE_BASE}/api/ping`, {
      method: "GET",
      headers: { "X-Down2u-Client": "extension" },
      signal: controller.signal
    });
    if (!res.ok) return { online: false };
    const data = await res.json();
    return { online: true, ...data };
  } catch {
    return { online: false };
  } finally {
    clearTimeout(timer);
  }
}

async function bridgePost(endpoint, payload, timeoutMs = 45000) {
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), timeoutMs);
  try {
    const res = await fetch(`${BRIDGE_BASE}${endpoint}`, {
      method: "POST",
      headers: CLIENT_HEADERS,
      body: JSON.stringify(payload),
      signal: controller.signal
    });
    const data = await res.json().catch(() => ({}));
    if (!res.ok) {
      return { ok: false, offline: false, error: data.error || `HTTP ${res.status}` };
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
    const res = await fetch(`${BRIDGE_BASE}/api/queue`, {
      method: "GET",
      headers: { "X-Down2u-Client": "extension" },
      signal: controller.signal
    });
    if (!res.ok) return { ok: false, offline: false };
    const data = await res.json();
    updateBadgeFromQueue(data.activeCount || 0);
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
  if (typeof globalThis.browser !== "undefined") {
    return task;
  }

  task
    .then(sendResponse)
    .catch((err) => sendResponse({ ok: false, offline: false, error: err?.message || "Bridge error" }));
  return true;
});

function setupContextMenus() {
  try {
    ext.contextMenus.removeAll(() => {
      ext.contextMenus.create({
        id: "down2u-quick-mp4",
        title: "Baixar com down2u (MP4 rápido)",
        contexts: ["video", "link", "page"]
      });
      ext.contextMenus.create({
        id: "down2u-audio-mp3",
        title: "Baixar áudio com down2u (MP3 320 kbps)",
        contexts: ["video", "audio", "link", "page"]
      });
      ext.contextMenus.create({
        id: "down2u-thumb-jpg",
        title: "Baixar apenas miniatura (JPG)",
        contexts: ["video", "link", "page"]
      });
      ext.contextMenus.create({
        id: "down2u-sub-txt",
        title: "Baixar apenas legenda limpa (.TXT)",
        contexts: ["video", "link", "page"]
      });
    });
  } catch {
    // Ignore duplicate menu race
  }
}

ext.runtime.onInstalled.addListener(setupContextMenus);
if (ext.runtime.onStartup) {
  ext.runtime.onStartup.addListener(setupContextMenus);
}

ext.contextMenus.onClicked.addListener(async (info, tab) => {
  const targetUrl = info.linkUrl || info.pageUrl || tab?.url;
  if (!targetUrl || !/^https?:\/\//i.test(targetUrl)) return;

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

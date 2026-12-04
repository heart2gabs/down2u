const BRIDGE_BASE = "http://127.0.0.1:47291";
const CLIENT_HEADERS = {
  "Content-Type": "application/json",
  "X-Down2u-Client": "extension"
};

async function bridgePing() {
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), 2500);
  try {
    const res = await fetch(`${BRIDGE_BASE}/api/ping`, {
      method: "GET",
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

async function bridgeAnalyze(url) {
  try {
    const res = await fetch(`${BRIDGE_BASE}/api/analyze`, {
      method: "POST",
      headers: CLIENT_HEADERS,
      body: JSON.stringify({ url })
    });
    const data = await res.json().catch(() => ({}));
    if (!res.ok) {
      return { ok: false, offline: false, error: data.error || `HTTP ${res.status}` };
    }
    return { ok: true, data };
  } catch {
    return { ok: false, offline: true, error: "down2u offline" };
  }
}

async function bridgeDownload(payload) {
  try {
    const res = await fetch(`${BRIDGE_BASE}/api/download`, {
      method: "POST",
      headers: CLIENT_HEADERS,
      body: JSON.stringify(payload)
    });
    const data = await res.json().catch(() => ({}));
    if (!res.ok) {
      return { ok: false, offline: false, error: data.error || `HTTP ${res.status}` };
    }
    flashBadge("✓", "#6EE7B7");
    return { ok: true, data };
  } catch {
    return { ok: false, offline: true, error: "down2u offline" };
  }
}

function flashBadge(text, color) {
  try {
    chrome.action.setBadgeBackgroundColor({ color });
    chrome.action.setBadgeText({ text });
    setTimeout(() => {
      chrome.action.setBadgeText({ text: "" });
    }, 2600);
  } catch {
    // Ignore badge errors
  }
}

chrome.runtime.onMessage.addListener((msg, _sender, sendResponse) => {
  if (!msg || typeof msg !== "object") return false;

  if (msg.type === "DOWN2U_PING") {
    bridgePing().then(sendResponse);
    return true;
  }

  if (msg.type === "DOWN2U_ANALYZE") {
    bridgeAnalyze(msg.url).then(sendResponse);
    return true;
  }

  if (msg.type === "DOWN2U_DOWNLOAD") {
    bridgeDownload(msg.payload).then(sendResponse);
    return true;
  }

  return false;
});

// Right-click context menus for instant one-click downloads
chrome.runtime.onInstalled.addListener(() => {
  chrome.contextMenus.removeAll(() => {
    chrome.contextMenus.create({
      id: "down2u-quick-mp4",
      title: "Baixar com down2u (MP4 rápido)",
      contexts: ["page", "video", "link"]
    });
    chrome.contextMenus.create({
      id: "down2u-audio-mp3",
      title: "Baixar áudio com down2u (MP3 320 kbps)",
      contexts: ["page", "video", "link"]
    });
  });
});

chrome.contextMenus.onClicked.addListener(async (info, tab) => {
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
  }
});

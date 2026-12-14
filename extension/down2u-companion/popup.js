const rawExt = globalThis.browser ?? globalThis.chrome;
const runtimeOriginUrl = typeof rawExt?.runtime?.getURL === "function" ? String(rawExt.runtime.getURL("") || "") : "";
const isFirefox = runtimeOriginUrl.startsWith("moz-extension://") ||
  (typeof globalThis.browser !== "undefined" && typeof globalThis.chrome === "undefined");
const isPromiseApi = isFirefox;
const ext = isFirefox ? (globalThis.browser ?? globalThis.chrome) : (globalThis.chrome ?? globalThis.browser);
const Detector = globalThis.Down2uStreamDetector || null;
const I18n = globalThis.Down2uI18n || null;

const statusPill = document.getElementById("status-pill");
const contentEl = document.getElementById("content");
const toastEl = document.getElementById("toast");
const toggleFloating = document.getElementById("toggle-floating");
const siteToggleRow = document.getElementById("site-toggle-row");
const toggleDisableSite = document.getElementById("toggle-disable-site");
const toggleDisableSiteLabel = document.getElementById("toggle-disable-site-label");
const queueSection = document.getElementById("queue-section");
const queueCountEl = document.getElementById("queue-count");
const queueListEl = document.getElementById("queue-list");
const toggleShortcuts = document.getElementById("toggle-shortcuts");
const scInBtn = document.getElementById("sc-in");
const scOutBtn = document.getElementById("sc-out");
const scDlBtn = document.getElementById("sc-dl");
const scResetBtn = document.getElementById("sc-reset");

// Optional v3.0 DOM nodes (strictly null-guarded so lightweight test harnesses keep passing)
const btnOptions = document.getElementById("btn-options");
const btnSidePanel = document.getElementById("btn-sidepanel");
const navPageBtn = document.getElementById("nav-page");
const navStreamsBtn = document.getElementById("nav-streams");
const streamsCountPill = document.getElementById("streams-count-pill");
const pageMediaSection = document.getElementById("page-media-section");
const pageMediaSummaryEl = document.getElementById("page-media-summary");
const pageMediaListEl = document.getElementById("page-media-list");
const pmSelectAllBtn = document.getElementById("pm-select-all");
const pmDownloadSelectedBtn = document.getElementById("pm-download-selected");
const streamsSection = document.getElementById("streams-section");
const streamSearchInput = document.getElementById("stream-search");
const streamCopyFormatSelect = document.getElementById("stream-copy-format");
const btnPauseDetect = document.getElementById("btn-pause-detect");
const btnCopyAll = document.getElementById("btn-copy-all");
const btnClearStreams = document.getElementById("btn-clear-streams");
const streamPausedBanner = document.getElementById("stream-paused-banner");
const streamsListEl = document.getElementById("streams-list");

const isSidePanelMode = typeof document !== "undefined" && document.body?.dataset?.mode === "sidepanel";

const DEFAULT_SHORTCUTS = {
  enabled: true,
  markIn: "Alt+I",
  markOut: "Alt+O",
  downloadClip: "Alt+D"
};

const COMPATIBLE_DOMAINS = [
  "youtube.com", "youtu.be", "youtube-nocookie.com",
  "instagram.com", "instagr.am",
  "tiktok.com",
  "facebook.com", "fb.watch", "fb.com",
  "x.com", "twitter.com", "fxtwitter.com", "vxtwitter.com",
  "bsky.app", "bluesky.app",
  "pinterest.com", "pin.it", "pinterest.com.br", "pinterest.co.uk", "pinterest.de", "pinterest.fr", "pinterest.es",
  "reddit.com", "redd.it", "v.redd.it",
  "vimeo.com",
  "dailymotion.com", "dai.ly",
  "bilibili.com", "b23.tv", "bilibili.tv",
  "archive.org",
  "streamable.com",
  "tumblr.com",
  "vk.com", "vkvideo.ru", "vk.ru", "vkplay.live",
  "threads.net", "threads.com",
  "rumble.com",
  "odysee.com", "lbry.tv",
  "kwai.com", "kw.ai", "kwai-video.com",
  "twitch.tv",
  "kick.com",
  "snapchat.com",
  "peertube.tv", "tilvids.com", "framatube.org", "makertube.net", "spectra.video", "tube.tchncs.de", "peertube.social", "video.blender.org",
  "bitchute.com",
  "medal.tv",
  "nicovideo.jp", "nico.ms",
  "soundcloud.com", "bandcamp.com", "loom.com", "ted.com", "imgur.com", "coub.com"
];

let activeMainView = isSidePanelMode ? "streams" : "page";
let activeTabMode = "video";
let selectedContainer = "Mp4";
let currentUrl = null;
let currentHost = null;
let currentTab = null;
let analysisData = null;
let toastTimer = null;
let queueInterval = null;
let streamsInterval = null;
let disabledDomains = [];
let shortcuts = { ...DEFAULT_SHORTCUTS };
let recordingButton = null;

// v3.0 Page Media & Streams UI state
let pageScanResult = null;
let pageMediaFilter = "all";
const selectedPageMediaUrls = new Set();
let streamScope = "tab";
let streamSearchQuery = "";
let streamOptions = Detector ? { ...Detector.DEFAULT_STREAM_OPTIONS } : { copyFormat: "yt-dlp", detectionPaused: false };
let visibleStreams = [];
let bridgeOnline = false;

function t(key, ...args) {
  if (I18n && typeof I18n.t === "function") return I18n.t(key, ...args);
  return key;
}

function normalizedHost(rawUrl) {
  try {
    const parsed = new URL(rawUrl);
    if (parsed.protocol !== "http:" && parsed.protocol !== "https:") return null;
    return parsed.hostname.toLowerCase().replace(/^www\./, "");
  } catch {
    return null;
  }
}

function isCompatibleUrl(rawUrl) {
  const host = normalizedHost(rawUrl);
  if (!host) return false;
  return COMPATIBLE_DOMAINS.some((d) => host === d || host.endsWith("." + d));
}

function formatBytesShort(bytes) {
  if (typeof bytes !== "number" || !Number.isFinite(bytes) || bytes <= 0) return "";
  if (bytes >= 1024 * 1024 * 1024) return `${(bytes / (1024 * 1024 * 1024)).toFixed(2)} GB`;
  if (bytes >= 1024 * 1024) return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
  if (bytes >= 1024) return `${Math.round(bytes / 1024)} KB`;
  return `${bytes} B`;
}

function formatClock(ts) {
  try {
    return new Date(ts).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit", second: "2-digit" });
  } catch {
    return "";
  }
}

function renderShortcutButtons() {
  if (toggleShortcuts) toggleShortcuts.checked = shortcuts.enabled !== false;
  if (scInBtn) scInBtn.textContent = shortcuts.markIn;
  if (scOutBtn) scOutBtn.textContent = shortcuts.markOut;
  if (scDlBtn) scDlBtn.textContent = shortcuts.downloadClip;
}

async function loadPrefs() {
  try {
    const res = await ext.storage.local.get({
      showFloatingButton: true,
      disabledDomains: [],
      shortcuts: DEFAULT_SHORTCUTS
    });
    if (toggleFloating) toggleFloating.checked = res?.showFloatingButton !== false;
    disabledDomains = Array.isArray(res?.disabledDomains) ? res.disabledDomains : [];
    shortcuts = { ...DEFAULT_SHORTCUTS, ...(res?.shortcuts || {}) };
    renderShortcutButtons();
  } catch {
    if (toggleFloating) toggleFloating.checked = true;
  }

  try {
    const optRes = await ext.runtime.sendMessage({ type: "DOWN2U_GET_OPTIONS" });
    if (optRes?.ok && optRes.options) {
      streamOptions = optRes.options;
      if (I18n) I18n.setLocale(streamOptions.language || "auto");
      if (streamCopyFormatSelect && streamOptions.copyFormat) {
        streamCopyFormatSelect.value = streamOptions.copyFormat;
      }
    }
  } catch {
    // Ignore when background doesn't support options message in minimal mock
  }
}

if (toggleFloating) {
  toggleFloating.addEventListener("change", () => {
    ext.storage.local.set({ showFloatingButton: toggleFloating.checked });
  });
}

if (toggleDisableSite) {
  toggleDisableSite.addEventListener("change", () => {
    if (!currentHost) return;
    if (toggleDisableSite.checked) {
      if (!disabledDomains.includes(currentHost)) {
        disabledDomains = [...disabledDomains, currentHost];
      }
    } else {
      disabledDomains = disabledDomains.filter((d) => d !== currentHost);
    }
    ext.storage.local.set({ disabledDomains });
  });
}

if (toggleShortcuts) {
  toggleShortcuts.addEventListener("change", () => {
    shortcuts = { ...shortcuts, enabled: toggleShortcuts.checked };
    ext.storage.local.set({ shortcuts });
  });
}

for (const btn of [scInBtn, scOutBtn, scDlBtn].filter(Boolean)) {
  btn.addEventListener("click", () => {
    if (recordingButton) {
      recordingButton.classList.remove("recording");
      renderShortcutButtons();
    }
    recordingButton = btn;
    btn.classList.add("recording");
    btn.textContent = "Pressione...";
  });
}

if (typeof window !== "undefined" && window.addEventListener) {
  window.addEventListener("keydown", (e) => {
    if (!recordingButton) return;
    e.preventDefault();
    e.stopPropagation();

    if (e.key === "Escape") {
      recordingButton.classList.remove("recording");
      recordingButton = null;
      renderShortcutButtons();
      return;
    }

    if (["Control", "Alt", "Shift", "Meta"].includes(e.key)) return;
    const parts = [];
    if (e.ctrlKey) parts.push("Ctrl");
    if (e.altKey) parts.push("Alt");
    if (e.shiftKey) parts.push("Shift");
    if (parts.length === 0) return;
    const key = e.key.length === 1 ? e.key.toUpperCase() : e.key;
    parts.push(key);

    const field = recordingButton.dataset.key;
    shortcuts = { ...shortcuts, [field]: parts.join("+") };
    ext.storage.local.set({ shortcuts });
    recordingButton.classList.remove("recording");
    recordingButton = null;
    renderShortcutButtons();
  });
}

if (scResetBtn) {
  scResetBtn.addEventListener("click", () => {
    shortcuts = { ...DEFAULT_SHORTCUTS };
    ext.storage.local.set({ shortcuts });
    renderShortcutButtons();
  });
}

if (btnOptions) {
  btnOptions.addEventListener("click", () => {
    if (ext.runtime?.openOptionsPage) {
      ext.runtime.openOptionsPage();
    } else if (ext.tabs?.create) {
      void createTabCompat({ url: ext.runtime.getURL("options.html") });
    }
  });
}

if (btnSidePanel) {
  btnSidePanel.addEventListener("click", async () => {
    try {
      const winId = currentTab?.windowId;
      await ext.runtime.sendMessage({ type: "DOWN2U_OPEN_SIDEPANEL", windowId: winId });
      if (typeof window !== "undefined" && !isSidePanelMode) window.close();
    } catch {
      showToast("Painel lateral indisponível neste navegador.", true);
    }
  });
}

function setActiveMainView(view) {
  activeMainView = view === "streams" ? "streams" : "page";
  if (navPageBtn) navPageBtn.classList.toggle("active", activeMainView === "page");
  if (navStreamsBtn) navStreamsBtn.classList.toggle("active", activeMainView === "streams");
  if (contentEl) contentEl.classList.toggle("hidden", activeMainView !== "page");
  if (pageMediaSection) {
    const hasDomMedia = pageScanResult && ((pageScanResult.videos?.length || 0) + (pageScanResult.images?.length || 0) + (pageScanResult.audios?.length || 0) > 0);
    pageMediaSection.classList.toggle("hidden", activeMainView !== "page" || !hasDomMedia);
  }
  if (streamsSection) streamsSection.classList.toggle("hidden", activeMainView !== "streams");

  if (activeMainView === "streams") {
    void refreshStreams();
  }
}

if (navPageBtn) navPageBtn.addEventListener("click", () => setActiveMainView("page"));
if (navStreamsBtn) navStreamsBtn.addEventListener("click", () => setActiveMainView("streams"));

if (typeof document !== "undefined" && document.querySelectorAll) {
  for (const btn of document.querySelectorAll("[data-scope]")) {
    btn.addEventListener("click", () => {
      streamScope = btn.dataset.scope || "tab";
      for (const b of document.querySelectorAll("[data-scope]")) {
        b.classList.toggle("active", b === btn);
      }
      void refreshStreams();
    });
  }

  for (const btn of document.querySelectorAll("[data-pm-filter]")) {
    btn.addEventListener("click", () => {
      pageMediaFilter = btn.dataset.pmFilter || "all";
      for (const b of document.querySelectorAll("[data-pm-filter]")) {
        b.classList.toggle("active", b === btn);
      }
      renderPageMediaSection();
    });
  }
}

if (streamSearchInput) {
  streamSearchInput.addEventListener("input", () => {
    streamSearchQuery = streamSearchInput.value || "";
    void refreshStreams();
  });
}

if (streamCopyFormatSelect) {
  streamCopyFormatSelect.addEventListener("change", async () => {
    const fmt = streamCopyFormatSelect.value || "yt-dlp";
    streamOptions = { ...streamOptions, copyFormat: fmt };
    await ext.runtime.sendMessage({ type: "DOWN2U_SAVE_OPTIONS", options: streamOptions });
  });
}

if (btnPauseDetect) {
  btnPauseDetect.addEventListener("click", async () => {
    const res = await ext.runtime.sendMessage({ type: "DOWN2U_TOGGLE_PAUSE_DETECTION" });
    if (res?.ok && res.options) {
      streamOptions = res.options;
      void refreshStreams();
    }
  });
}

if (btnCopyAll) {
  btnCopyAll.addEventListener("click", async () => {
    if (!visibleStreams.length) return;
    const fmt = streamCopyFormatSelect?.value || streamOptions.copyFormat || "yt-dlp";
    const lines = visibleStreams.map((entry) =>
      Detector ? Detector.generateCliCommand(entry, fmt, streamOptions) : entry.url
    );
    await copyTextWithFeedback(lines.join("\n"));
  });
}

if (btnClearStreams) {
  btnClearStreams.addEventListener("click", async () => {
    await ext.runtime.sendMessage({
      type: "DOWN2U_CLEAR_STREAMS",
      scope: streamScope,
      tabId: currentTab?.id,
      incognito: Boolean(currentTab?.incognito)
    });
    void refreshStreams();
  });
}

if (pmSelectAllBtn) {
  pmSelectAllBtn.addEventListener("click", () => {
    const visible = getFilteredPageMediaItems();
    const allSelected = visible.length > 0 && visible.every((it) => selectedPageMediaUrls.has(it.url));
    if (allSelected) {
      for (const it of visible) selectedPageMediaUrls.delete(it.url);
    } else {
      for (const it of visible) selectedPageMediaUrls.add(it.url);
    }
    renderPageMediaSection();
  });
}

if (pmDownloadSelectedBtn) {
  pmDownloadSelectedBtn.addEventListener("click", async () => {
    const all = getAllPageMediaItems();
    const chosen = all.filter((it) => selectedPageMediaUrls.has(it.url));
    if (chosen.length === 0) return;
    const context = currentUrl ? { referer: currentUrl, pageTitle: currentTab?.title || "" } : undefined;
    const resp = await ext.runtime.sendMessage({
      type: "DOWN2U_DOWNLOAD_BATCH",
      payload: {
        items: chosen.map((it) => ({
          url: it.url,
          title: it.title || currentTab?.title || "",
          mode: it.type === "image" ? "ImageOrCarousel" : it.type === "audio" ? "AudioOnly" : "QuickMp4",
          mediaKind: it.type === "image" ? "Image" : it.type === "audio" ? "Audio" : "Video"
        })),
        context
      }
    });
    if (resp?.ok) {
      selectedPageMediaUrls.clear();
      renderPageMediaSection();
      showToast(t("batchSentToast", resp.data?.count || chosen.length));
      void refreshQueue();
    } else if (resp?.offline) {
      setOfflineUi();
    } else if (resp?.pairingRequired) {
      setPairingUi();
    } else {
      showToast(resp?.error || "Erro ao enviar lote.", true);
    }
  });
}

async function copyTextWithFeedback(text) {
  try {
    if (navigator?.clipboard?.writeText) {
      await navigator.clipboard.writeText(text);
    } else {
      const ta = document.createElement("textarea");
      ta.value = text;
      document.body.appendChild(ta);
      ta.select();
      document.execCommand("copy");
      ta.remove();
    }
    showToast(t("copiedToast"));
  } catch {
    showToast("Não foi possível copiar para a área de transferência.", true);
  }
}

function showToast(msg, isError = false) {
  clearTimeout(toastTimer);
  toastEl.textContent = msg;
  toastEl.className = isError ? "toast error show" : "toast show";
  toastTimer = setTimeout(() => {
    toastEl.classList.remove("show");
  }, 2800);
}

function renderState(text, buttons = []) {
  contentEl.textContent = "";
  const box = document.createElement("div");
  box.className = "state-box";
  const tx = document.createElement("div");
  tx.className = "state-text";
  tx.textContent = text;
  box.appendChild(tx);

  if (buttons.length > 0) {
    const row = document.createElement("div");
    row.className = "btn-row";
    for (const b of buttons) {
      const btn = document.createElement("button");
      btn.className = `btn ${b.primary ? "btn-pri" : "btn-sec"}`;
      btn.textContent = b.label;
      btn.addEventListener("click", b.onClick);
      row.appendChild(btn);
    }
    box.appendChild(row);
  }
  contentEl.appendChild(box);
}

function renderLoading(text) {
  contentEl.textContent = "";
  const box = document.createElement("div");
  box.className = "state-box";
  const sp = document.createElement("div");
  sp.className = "spinner";
  const tx = document.createElement("div");
  tx.className = "state-text";
  tx.textContent = text;
  box.append(sp, tx);
  contentEl.appendChild(box);
}

async function sendDownload(payload) {
  const resp = await ext.runtime.sendMessage({ type: "DOWN2U_DOWNLOAD", payload });
  if (resp && resp.ok) {
    showToast("Enviado para o down2u ✓");
    void refreshQueue();
  } else if (resp && resp.offline) {
    setOfflineUi();
  } else if (resp && resp.pairingRequired) {
    setPairingUi();
  } else {
    showToast((resp && resp.error) || "Erro ao enviar download.", true);
  }
}

async function saveCurrentBookmark(url, title) {
  const resp = await ext.runtime.sendMessage({
    type: "DOWN2U_SAVE_BOOKMARK",
    payload: { url, title }
  });
  if (resp?.ok) {
    showToast(t("bookmarkedToast"));
  } else if (resp?.offline) {
    setOfflineUi();
  } else if (resp?.pairingRequired) {
    setPairingUi();
  } else {
    showToast(resp?.error || "Erro ao salvar favorito.", true);
  }
}

function buildStreamBridgeContext(entry) {
  if (streamOptions.sendHeadersToApp === false) return undefined;
  const ctx = {};
  if (entry.headers?.referer) ctx.referer = entry.headers.referer;
  if (entry.headers?.origin) ctx.origin = entry.headers.origin;
  if (entry.headers?.userAgent) ctx.userAgent = entry.headers.userAgent;
  if (streamOptions.includeCookieInHeaders !== false && entry.headers?.cookie) {
    ctx.cookie = entry.headers.cookie;
  }
  if (entry.tabTitle) ctx.pageTitle = entry.tabTitle;
  return Object.keys(ctx).length > 0 ? ctx : undefined;
}

// ==================== STREAMS TAB RENDERER ====================

async function refreshStreams() {
  if (!streamsListEl) return;
  try {
    const res = await ext.runtime.sendMessage({
      type: "DOWN2U_GET_STREAMS",
      scope: streamScope,
      tabId: currentTab?.id,
      incognito: Boolean(currentTab?.incognito),
      query: streamSearchQuery,
      limit: streamOptions.maxVisiblePopup || 50
    });
    if (!res?.ok) return;
    streamOptions = { ...streamOptions, ...(res.options || {}) };
    visibleStreams = Array.isArray(res.items) ? res.items : [];

    if (streamsCountPill) {
      streamsCountPill.textContent = String(visibleStreams.length);
      streamsCountPill.classList.toggle("hidden", visibleStreams.length === 0);
    }
    if (btnPauseDetect) {
      btnPauseDetect.textContent = res.paused ? t("resumeDetection") : t("pauseDetection");
    }
    if (streamPausedBanner) {
      streamPausedBanner.classList.toggle("hidden", !res.paused);
    }
    renderStreamsList();
  } catch {
    // Ignore errors in minimal mock contexts
  }
}

function renderStreamsList() {
  if (!streamsListEl) return;
  streamsListEl.textContent = "";

  if (visibleStreams.length === 0) {
    const empty = document.createElement("div");
    empty.className = "state-box";
    const tx = document.createElement("div");
    tx.className = "state-text";
    tx.textContent = t("noStreamsDetected");
    empty.appendChild(tx);
    streamsListEl.appendChild(empty);
    return;
  }

  const fmt = streamCopyFormatSelect?.value || streamOptions.copyFormat || "yt-dlp";

  for (const entry of visibleStreams) {
    const card = document.createElement("div");
    card.className = `stream-card ${entry.isMaster ? "master" : ""}`.trim();

    const top = document.createElement("div");
    top.className = "stream-card-top";
    const badges = document.createElement("div");
    badges.className = "stream-badges";

    const fmtBadge = document.createElement("span");
    fmtBadge.className = "badge";
    fmtBadge.textContent = entry.format || entry.category || "MEDIA";
    badges.appendChild(fmtBadge);

    if (entry.isMaster) {
      const mb = document.createElement("span");
      mb.className = "badge-master";
      mb.textContent = t("masterBadge");
      badges.appendChild(mb);
    }

    if (entry.possibleDrm) {
      const db = document.createElement("span");
      db.className = "badge-drm";
      db.textContent = t("possibleDrmBadge");
      badges.appendChild(db);
    }

    const delBtn = document.createElement("button");
    delBtn.className = "q-btn danger";
    delBtn.textContent = "×";
    delBtn.title = t("actionRemove");
    delBtn.addEventListener("click", async () => {
      await ext.runtime.sendMessage({ type: "DOWN2U_DELETE_STREAM", id: entry.id, scope: streamScope });
      void refreshStreams();
    });
    top.append(badges, delBtn);

    const nameEl = document.createElement("div");
    nameEl.className = "stream-name";
    nameEl.textContent = entry.filename || entry.url;
    nameEl.title = entry.url;

    const meta = document.createElement("div");
    meta.className = "stream-meta";
    const leftMeta = document.createElement("span");
    const sourceText = streamOptions.useTabTitleAsSource && entry.tabTitle ? entry.tabTitle : entry.hostname;
    const sizeText = formatBytesShort(entry.contentLength);
    leftMeta.textContent = sizeText ? `${sizeText} · ${sourceText}` : sourceText;
    const rightMeta = document.createElement("span");
    rightMeta.textContent = formatClock(entry.timestamp);
    meta.append(leftMeta, rightMeta);

    const actions = document.createElement("div");
    actions.className = "stream-actions";

    if (bridgeOnline) {
      const analyzeBtn = document.createElement("button");
      analyzeBtn.className = "q-btn pri";
      analyzeBtn.textContent = t("actionAnalyzeApp");
      analyzeBtn.addEventListener("click", async () => {
        const ctx = buildStreamBridgeContext(entry);
        const r = await ext.runtime.sendMessage({ type: "DOWN2U_OPEN_ANALYZE", url: entry.url, context: ctx });
        if (r?.ok) showToast(t("sentToAppToast"));
        else showToast(r?.error || "Erro ao abrir no down2u.", true);
      });
      actions.appendChild(analyzeBtn);

      if (entry.category === "subtitles") {
        const subBtn = document.createElement("button");
        subBtn.className = "q-btn";
        subBtn.textContent = t("actionQuickSub");
        subBtn.addEventListener("click", () =>
          sendDownload({
            url: entry.url,
            mode: "SubtitlesOnly",
            subtitleFormat: "Srt",
            context: buildStreamBridgeContext(entry)
          })
        );
        actions.appendChild(subBtn);
      } else {
        const mp4Btn = document.createElement("button");
        mp4Btn.className = "q-btn";
        mp4Btn.textContent = t("actionQuickMp4");
        mp4Btn.addEventListener("click", () =>
          sendDownload({
            url: entry.url,
            mode: "QuickMp4",
            videoQuality: "Best",
            videoContainer: "Mp4",
            context: buildStreamBridgeContext(entry)
          })
        );
        const audioBtn = document.createElement("button");
        audioBtn.className = "q-btn";
        audioBtn.textContent = t("actionQuickAudio");
        audioBtn.addEventListener("click", () =>
          sendDownload({
            url: entry.url,
            mode: "AudioOnly",
            audioFormat: "Mp3",
            audioBitrate: "Kbps320",
            context: buildStreamBridgeContext(entry)
          })
        );
        actions.append(mp4Btn, audioBtn);
      }
    }

    if (!entry.isManifest) {
      const dlBtn = document.createElement("button");
      dlBtn.className = "q-btn";
      dlBtn.textContent = t("actionDirectDownload");
      dlBtn.addEventListener("click", async () => {
        const r = await ext.runtime.sendMessage({ type: "DOWN2U_DIRECT_DOWNLOAD", entry });
        if (r?.ok) showToast("Download iniciado no navegador ✓");
        else showToast(r?.error || "Falha no download direto.", true);
      });
      actions.appendChild(dlBtn);
    }

    const copyBtn = document.createElement("button");
    copyBtn.className = "q-btn";
    copyBtn.textContent = `${t("actionCopy")} (${fmt})`;
    copyBtn.addEventListener("click", async () => {
      const cmd = Detector ? Detector.generateCliCommand(entry, fmt, streamOptions) : entry.url;
      await copyTextWithFeedback(cmd);
    });
    actions.appendChild(copyBtn);

    card.append(top, nameEl, meta, actions);
    streamsListEl.appendChild(card);
  }
}

// ==================== UNIFIED PAGE MEDIA (VIDEOS + IMAGES + AUDIOS) ====================

function getAllPageMediaItems() {
  if (!pageScanResult) return [];
  return [
    ...(pageScanResult.videos || []),
    ...(pageScanResult.images || []),
    ...(pageScanResult.audios || [])
  ];
}

function getFilteredPageMediaItems() {
  const all = getAllPageMediaItems();
  if (pageMediaFilter === "all") return all;
  return all.filter((it) => it.type === pageMediaFilter);
}

async function scanActiveTabMedia() {
  if (!pageMediaSection || !currentTab || typeof currentTab.id !== "number" || !ext.tabs?.sendMessage) return;
  try {
    const res = await ext.tabs.sendMessage(currentTab.id, { type: "DOWN2U_SCAN_PAGE_MEDIA" });
    if (res && (res.videos || res.images || res.audios)) {
      pageScanResult = res;
      renderPageMediaSection();
    }
  } catch {
    // Restricted page (chrome://, about:, etc.)
    pageScanResult = null;
  }
}

function renderPageMediaSection() {
  if (!pageMediaSection || !pageMediaListEl || !pageMediaSummaryEl) return;
  const vCount = pageScanResult?.videos?.length || 0;
  const iCount = pageScanResult?.images?.length || 0;
  const aCount = pageScanResult?.audios?.length || 0;
  const total = vCount + iCount + aCount;

  if (total === 0 || activeMainView !== "page") {
    pageMediaSection.classList.add("hidden");
    return;
  }

  pageMediaSection.classList.remove("hidden");
  pageMediaSummaryEl.textContent = t("pageMediaSummary", vCount, iCount, aCount);

  if (pmDownloadSelectedBtn) {
    pmDownloadSelectedBtn.classList.toggle("hidden", selectedPageMediaUrls.size === 0);
    pmDownloadSelectedBtn.textContent = t("downloadSelected", selectedPageMediaUrls.size);
  }

  pageMediaListEl.textContent = "";
  const items = getFilteredPageMediaItems().slice(0, 40);
  const context = currentUrl ? { referer: currentUrl, pageTitle: currentTab?.title || "" } : undefined;

  for (const it of items) {
    const row = document.createElement("div");
    row.className = "pm-item";

    const cb = document.createElement("input");
    cb.type = "checkbox";
    cb.checked = selectedPageMediaUrls.has(it.url);
    cb.addEventListener("change", () => {
      if (cb.checked) selectedPageMediaUrls.add(it.url);
      else selectedPageMediaUrls.delete(it.url);
      if (pmDownloadSelectedBtn) {
        pmDownloadSelectedBtn.classList.toggle("hidden", selectedPageMediaUrls.size === 0);
        pmDownloadSelectedBtn.textContent = t("downloadSelected", selectedPageMediaUrls.size);
      }
    });

    let thumb;
    if (it.thumb) {
      thumb = document.createElement("img");
      thumb.className = "pm-thumb";
      thumb.src = it.thumb;
      thumb.alt = "";
    } else {
      thumb = document.createElement("div");
      thumb.className = "pm-thumb-ph";
      thumb.textContent = it.type === "audio" ? "AUD" : it.type === "video" ? "VID" : "IMG";
    }

    const info = document.createElement("div");
    info.className = "pm-info";
    const ttl = document.createElement("div");
    ttl.className = "pm-title";
    ttl.textContent = it.title || it.url;
    ttl.title = it.url;
    const mt = document.createElement("div");
    mt.className = "pm-meta";
    mt.textContent = it.width > 0 && it.height > 0 ? `${it.type.toUpperCase()} · ${it.width}×${it.height}` : it.type.toUpperCase();
    info.append(ttl, mt);

    const acts = document.createElement("div");
    acts.className = "pm-actions";

    const dlBtn = document.createElement("button");
    dlBtn.className = "q-btn pri";
    dlBtn.textContent = "↓";
    dlBtn.title = "Baixar com down2u";
    dlBtn.addEventListener("click", async () => {
      if (it.type === "image") {
        const r = await ext.runtime.sendMessage({
          type: "DOWN2U_DOWNLOAD_BATCH",
          payload: { items: [{ url: it.url, title: it.title, mode: "ImageOrCarousel", mediaKind: "Image" }], context }
        });
        if (r?.ok) showToast(t("sentToAppToast"));
      } else {
        await sendDownload({
          url: it.url,
          mode: it.type === "audio" ? "AudioOnly" : "QuickMp4",
          audioFormat: "Mp3",
          audioBitrate: "Kbps320",
          context
        });
      }
    });
    acts.appendChild(dlBtn);

    if (it.type === "image") {
      const pngBtn = document.createElement("button");
      pngBtn.className = "q-btn";
      pngBtn.textContent = "PNG";
      pngBtn.title = "Converter para PNG com down2u";
      pngBtn.addEventListener("click", async () => {
        const r = await ext.runtime.sendMessage({
          type: "DOWN2U_CONVERT_IMAGE",
          payload: { url: it.url, targetFormat: "Png", title: it.title, context }
        });
        if (r?.ok) showToast(t("sentToAppToast"));
        else showToast(r?.error || "Erro ao converter imagem.", true);
      });
      acts.appendChild(pngBtn);
    }

    row.append(cb, thumb, info, acts);
    pageMediaListEl.appendChild(row);
  }
}

// ==================== LIVE QUEUE ====================

function translateStatus(status) {
  const map = {
    Queued: "Na fila",
    Analyzing: "Analisando",
    Downloading: "Baixando",
    Merging: "Mesclando",
    Converting: "Convertendo",
    Paused: "Pausado",
    Completed: "Concluído",
    Failed: "Erro",
    Cancelled: "Cancelado"
  };
  return map[status] || status;
}

async function refreshQueue() {
  const res = await ext.runtime.sendMessage({ type: "DOWN2U_QUEUE" });
  if (res && res.pairingRequired) {
    setPairingUi();
    return;
  }
  if (!res || !res.ok || !res.data) {
    return;
  }

  const items = Array.isArray(res.data.items) ? res.data.items.slice(0, 4) : [];
  const activeCount = res.data.activeCount || 0;

  if (items.length === 0) {
    queueSection.classList.add("hidden");
    return;
  }

  queueSection.classList.remove("hidden");
  queueCountEl.textContent = activeCount > 0 ? `${activeCount} ativo(s)` : `${items.length} recente(s)`;
  queueListEl.textContent = "";

  for (const job of items) {
    const row = document.createElement("div");
    row.className = "queue-item";

    const top = document.createElement("div");
    top.className = "queue-item-top";
    const title = document.createElement("div");
    title.className = "queue-item-title";
    title.textContent = job.title || job.fileName;
    title.title = job.title || job.fileName;

    const actions = document.createElement("div");
    actions.className = "queue-item-actions";

    if (job.canPause) {
      const pauseBtn = document.createElement("button");
      pauseBtn.className = "q-btn";
      pauseBtn.textContent = "Pausar";
      pauseBtn.addEventListener("click", async () => {
        await ext.runtime.sendMessage({ type: "DOWN2U_JOB_ACTION", action: "pause", jobId: job.id });
        void refreshQueue();
      });
      actions.appendChild(pauseBtn);
    } else if (job.canResume) {
      const resumeBtn = document.createElement("button");
      resumeBtn.className = "q-btn";
      resumeBtn.textContent = "Retomar";
      resumeBtn.addEventListener("click", async () => {
        await ext.runtime.sendMessage({ type: "DOWN2U_JOB_ACTION", action: "resume", jobId: job.id });
        void refreshQueue();
      });
      actions.appendChild(resumeBtn);
    }

    if (job.status === "Completed" && job.canOpenFolder) {
      const folderBtn = document.createElement("button");
      folderBtn.className = "q-btn";
      folderBtn.textContent = "Abrir pasta";
      folderBtn.addEventListener("click", async () => {
        await ext.runtime.sendMessage({ type: "DOWN2U_JOB_ACTION", action: "open-folder", jobId: job.id });
      });
      actions.appendChild(folderBtn);
    }

    top.append(title, actions);

    const track = document.createElement("div");
    track.className = "q-bar-track";
    const fill = document.createElement("div");
    fill.className = `q-bar-fill ${job.status === "Completed" ? "done" : job.status === "Failed" ? "err" : ""}`.trim();
    const pct = Math.max(0, Math.min(100, Number(job.progressPercent) || 0));
    fill.style.width = `${job.status === "Completed" ? 100 : pct}%`;
    track.appendChild(fill);

    const meta = document.createElement("div");
    meta.className = "queue-item-meta";
    const leftMeta = document.createElement("span");
    leftMeta.textContent = `${translateStatus(job.status)} · ${job.format || ""}`.trim();
    const rightMeta = document.createElement("span");
    const telemetry = [];
    if (job.status === "Downloading") telemetry.push(`${Math.round(pct)}%`);
    if (job.speedText) telemetry.push(job.speedText);
    if (job.etaText) telemetry.push(job.etaText);
    rightMeta.textContent = telemetry.join(" · ") || (job.quality || "");
    meta.append(leftMeta, rightMeta);

    row.append(top, track, meta);
    queueListEl.appendChild(row);
  }
}

function startQueuePolling() {
  stopQueuePolling();
  void refreshQueue();
  queueInterval = setInterval(refreshQueue, 1250);
}

function stopQueuePolling() {
  if (queueInterval) {
    clearInterval(queueInterval);
    queueInterval = null;
  }
}

// ==================== FORMAT PICKER (COMPATIBLE PLATFORMS) ====================

function renderFormats() {
  if (!analysisData) return;
  const d = analysisData;
  contentEl.textContent = "";

  const meta = document.createElement("div");
  meta.className = "meta-card";
  const topRow = document.createElement("div");
  topRow.className = "bookmark-row";
  const tEl = document.createElement("div");
  tEl.className = "meta-title";
  tEl.textContent = d.title || currentUrl;
  const bmBtn = document.createElement("button");
  bmBtn.className = "q-btn";
  bmBtn.textContent = "☆";
  bmBtn.title = t("actionBookmark");
  bmBtn.addEventListener("click", () => saveCurrentBookmark(d.originalUrl || currentUrl, d.title || currentTab?.title || currentUrl));
  topRow.append(tEl, bmBtn);

  const sub = document.createElement("div");
  sub.className = "meta-sub";
  const badge = document.createElement("span");
  badge.className = "badge";
  badge.textContent = d.platform || "Mídia";
  sub.appendChild(badge);
  if (d.alreadyDownloaded) {
    const dup = document.createElement("span");
    dup.className = "badge-ok";
    dup.textContent = d.alreadyDownloaded.formattedDate
      ? `✓ Baixado em ${d.alreadyDownloaded.formattedDate}`
      : "✓ Já baixado";
    sub.appendChild(dup);
  }
  if (d.duration) {
    const dur = document.createElement("span");
    dur.textContent = d.duration;
    sub.appendChild(dur);
  }
  if (d.author) {
    const au = document.createElement("span");
    au.textContent = d.author;
    sub.appendChild(au);
  }
  meta.append(topRow, sub);
  contentEl.appendChild(meta);

  if ((d.isCollection && d.itemCount > 1) || d.isLikelyPlaylist) {
    const banner = document.createElement("div");
    banner.className = "playlist-banner";
    const title = document.createElement("div");
    title.className = "playlist-title";
    const kind = d.collectionKind === "Carousel" ? "Carrossel" : "Playlist";
    title.textContent = d.itemCount > 1
      ? `${kind} detectada (${d.itemCount} itens)`
      : `${kind} detectada nesta aba`;

    const acts = document.createElement("div");
    acts.className = "playlist-actions";

    const oneBtn = document.createElement("button");
    oneBtn.className = "btn btn-sec";
    oneBtn.textContent = "Baixar só este";
    oneBtn.addEventListener("click", () =>
      sendDownload({
        url: d.singleVideoUrl || currentUrl,
        mode: "QuickMp4",
        videoQuality: "Best",
        videoContainer: "Mp4",
        singleItemOnly: true
      })
    );

    const openBtn = document.createElement("button");
    openBtn.className = "btn btn-pri";
    openBtn.textContent = "Abrir seleção no down2u";
    openBtn.addEventListener("click", async () => {
      const resp = await ext.runtime.sendMessage({ type: "DOWN2U_OPEN_ANALYZE", url: currentUrl });
      if (resp && resp.ok) {
        showToast("Abrindo seleção completa no down2u...");
      } else {
        showToast("Não foi possível abrir no down2u.", true);
      }
    });

    acts.append(oneBtn, openBtn);
    banner.append(title, acts);
    contentEl.appendChild(banner);
  }

  const tabs = document.createElement("div");
  tabs.className = "tabs";
  for (const [id, label] of [["video", "Vídeo"], ["audio", "Áudio"], ["extras", "Extras"]]) {
    const tb = document.createElement("button");
    tb.className = `tab ${activeTabMode === id ? "active" : ""}`;
    tb.textContent = label;
    tb.addEventListener("click", () => {
      activeTabMode = id;
      renderFormats();
    });
    tabs.appendChild(tb);
  }
  contentEl.appendChild(tabs);

  if (activeTabMode === "video") {
    const cRow = document.createElement("div");
    cRow.className = "containers";
    const cLbl = document.createElement("span");
    cLbl.className = "containers-label";
    cLbl.textContent = "Formato:";
    cRow.appendChild(cLbl);
    for (const c of ["Mp4", "Mkv", "WebM"]) {
      const chip = document.createElement("button");
      chip.className = `chip ${selectedContainer === c ? "active" : ""}`;
      chip.textContent = c.toUpperCase();
      chip.addEventListener("click", () => {
        selectedContainer = c;
        renderFormats();
      });
      cRow.appendChild(chip);
    }
    contentEl.appendChild(cRow);

    const list = document.createElement("div");
    list.className = "list";

    const quick = document.createElement("button");
    quick.className = "option-btn primary";
    const qm = document.createElement("span");
    qm.className = "option-main";
    qm.textContent = "Rápido (MP4 compatível)";
    const qs = document.createElement("span");
    qs.className = "option-sub";
    qs.textContent = "H.264 + AAC";
    quick.append(qm, qs);
    quick.addEventListener("click", () =>
      sendDownload({
        url: d.url || currentUrl,
        mode: "QuickMp4",
        videoQuality: "Best",
        videoContainer: "Mp4",
        singleItemOnly: true
      })
    );
    list.appendChild(quick);

    for (const r of (d.videoResolutions || [])) {
      const btn = document.createElement("button");
      btn.className = "option-btn";
      const m = document.createElement("span");
      m.className = "option-main";
      m.textContent = r.label || r.preset;
      const s = document.createElement("span");
      s.className = "option-sub";
      s.textContent = r.estimatedSize ? `${selectedContainer.toUpperCase()} · ${r.estimatedSize}` : selectedContainer.toUpperCase();
      btn.append(m, s);
      btn.addEventListener("click", () =>
        sendDownload({
          url: d.url || currentUrl,
          mode: "Video",
          videoQuality: r.preset,
          videoContainer: selectedContainer,
          singleItemOnly: true
        })
      );
      list.appendChild(btn);
    }
    contentEl.appendChild(list);
  } else if (activeTabMode === "audio") {
    const list = document.createElement("div");
    list.className = "list";
    for (const a of (d.audioFormats || [])) {
      const btn = document.createElement("button");
      btn.className = "option-btn";
      const m = document.createElement("span");
      m.className = "option-main";
      m.textContent = a.label;
      const s = document.createElement("span");
      s.className = "option-sub";
      s.textContent = "Áudio";
      btn.append(m, s);
      btn.addEventListener("click", () =>
        sendDownload({
          url: d.url || currentUrl,
          mode: "AudioOnly",
          audioFormat: a.format,
          audioBitrate: a.bitrate,
          singleItemOnly: true
        })
      );
      list.appendChild(btn);
    }
    contentEl.appendChild(list);
  } else {
    const list = document.createElement("div");
    list.className = "list";
    const extras = [
      { label: "Miniatura em alta resolução", sub: "JPG", payload: { mode: "ThumbnailOnly", thumbnailFormat: "Jpg" } },
      { label: "Miniatura sem compressão", sub: "PNG", payload: { mode: "ThumbnailOnly", thumbnailFormat: "Png" } },
      { label: "Apenas legenda", sub: "SRT", payload: { mode: "SubtitlesOnly", subtitleFormat: "Srt" } },
      { label: "Apenas legenda WebVTT", sub: "VTT", payload: { mode: "SubtitlesOnly", subtitleFormat: "Vtt" } },
      { label: "Transcrição limpa (sem timestamps)", sub: "TXT", payload: { mode: "SubtitlesOnly", subtitleFormat: "Txt" } }
    ];
    for (const ex of extras) {
      const btn = document.createElement("button");
      btn.className = "option-btn";
      const m = document.createElement("span");
      m.className = "option-main";
      m.textContent = ex.label;
      const s = document.createElement("span");
      s.className = "option-sub";
      s.textContent = ex.sub;
      btn.append(m, s);
      btn.addEventListener("click", () =>
        sendDownload({ url: d.url || currentUrl, singleItemOnly: true, ...ex.payload })
      );
      list.appendChild(btn);
    }
    contentEl.appendChild(list);
  }
}

async function createTabCompat(createProperties) {
  if (!ext.tabs || typeof ext.tabs.create !== "function") {
    throw new Error("API de abas indisponível.");
  }
  if (isPromiseApi) {
    return await ext.tabs.create(createProperties);
  }
  return await new Promise((resolve, reject) => {
    try {
      const maybe = ext.tabs.create(createProperties, (tab) => {
        const err = ext.runtime?.lastError;
        if (err) reject(new Error(err.message || "Falha ao abrir aba."));
        else resolve(tab);
      });
      if (maybe && typeof maybe.then === "function") {
        maybe.then(resolve, reject);
      }
    } catch (err) {
      reject(err);
    }
  });
}

async function removeTabCompat(tabId) {
  if (!ext.tabs || typeof ext.tabs.remove !== "function" || tabId === undefined || tabId === null) {
    return;
  }
  if (isPromiseApi) {
    await ext.tabs.remove(tabId);
    return;
  }
  await new Promise((resolve) => {
    try {
      const maybe = ext.tabs.remove(tabId, () => {
        void ext.runtime?.lastError;
        resolve();
      });
      if (maybe && typeof maybe.then === "function") {
        maybe.then(() => resolve(), () => resolve());
      }
    } catch {
      resolve();
    }
  });
}

async function launchDesktopAppFromPopup() {
  const created = await createTabCompat({ url: "down2u://open", active: false });
  if (!created) {
    throw new Error("O navegador não abriu o protocolo down2u://.");
  }
  if (created.id !== undefined && created.id !== null) {
    setTimeout(() => {
      void removeTabCompat(created.id).catch(() => {});
    }, 1500);
  }
  return created;
}

function setOfflineUi() {
  bridgeOnline = false;
  stopQueuePolling();
  queueSection.classList.add("hidden");
  statusPill.className = "status-pill offline";
  statusPill.textContent = "Offline";
  renderState("Abra o down2u no computador para analisar e baixar mídias diretamente (o detector de Streams funciona mesmo offline).", [
    {
      label: "Abrir down2u",
      primary: true,
      onClick: async () => {
        try {
          await launchDesktopAppFromPopup();
          showToast("Abrindo down2u...");
          setTimeout(() => init(false), 2500);
        } catch (err) {
          showToast(
            `Não foi possível abrir o down2u automaticamente (${err?.message || "protocolo indisponível"}). Abra o aplicativo manualmente.`,
            true
          );
        }
      }
    },
    { label: "Reconectar", primary: false, onClick: () => init(false) }
  ]);
  void refreshStreams();
}

function setIncompatibleVersionUi(ping) {
  bridgeOnline = false;
  stopQueuePolling();
  queueSection.classList.add("hidden");
  statusPill.className = "status-pill offline";
  statusPill.textContent = "Atualizar";
  const detected = ping?.apiVersion ?? 1;
  const required = ping?.minApiVersion ?? 2;
  renderState(
    `O down2u instalado usa API v${detected}, incompatível com esta extensão (requer API v${required}+). Atualize o aplicativo down2u para continuar.`,
    [{ label: "Verificar novamente", primary: true, onClick: () => init(false) }]
  );
}

function setPairingUi(version = "") {
  bridgeOnline = false;
  stopQueuePolling();
  queueSection.classList.add("hidden");
  statusPill.className = "status-pill pairing";
  statusPill.textContent = "Parear";

  contentEl.textContent = "";
  const box = document.createElement("div");
  box.className = "state-box";

  const tx = document.createElement("div");
  tx.className = "state-text";
  tx.textContent =
    "Para proteger sua fila e histórico, pareie esta extensão com o down2u: abra Configurações → Geral → Parear extensão e cole o código abaixo.";

  const input = document.createElement("input");
  input.type = "text";
  input.className = "pair-input";
  input.placeholder = "XXXX-XXXX-XXXX";
  input.autocomplete = "off";
  input.spellcheck = false;

  const row = document.createElement("div");
  row.className = "btn-row";

  const submitBtn = document.createElement("button");
  submitBtn.className = "btn btn-pri";
  submitBtn.textContent = "Conectar";

  const doPair = async () => {
    const code = input.value.trim();
    if (!code) {
      showToast("Cole o código de pareamento.", true);
      return;
    }
    submitBtn.disabled = true;
    const res = await ext.runtime.sendMessage({ type: "DOWN2U_PAIR", pairingCode: code });
    submitBtn.disabled = false;
    if (res && res.ok) {
      showToast("Extensão pareada ✓");
      await init(false);
    } else if (res && res.offline) {
      setOfflineUi();
    } else {
      showToast((res && res.error) || "Código inválido ou expirado.", true);
    }
  };

  submitBtn.addEventListener("click", doPair);
  input.addEventListener("keydown", (e) => {
    if (e.key === "Enter") {
      e.preventDefault();
      void doPair();
    }
  });

  row.appendChild(submitBtn);
  box.append(tx, input, row);
  contentEl.appendChild(box);
  if (version) {
    input.focus();
  }
}

async function analyzeActiveUrl() {
  renderLoading("Analisando formatos e resoluções...");
  const res = await ext.runtime.sendMessage({ type: "DOWN2U_ANALYZE", url: currentUrl });
  if (!res || res.offline) {
    setOfflineUi();
    return;
  }
  if (res.pairingRequired) {
    setPairingUi();
    return;
  }
  if (!res.ok) {
    const message = res.protocolError
      ? "Resposta inválida da ponte local do down2u. Atualize o aplicativo ou tente novamente."
      : "Nenhuma mídia pública compatível encontrada nesta página.";
    renderState(message, [
      { label: "Tentar novamente", primary: false, onClick: analyzeActiveUrl }
    ]);
    return;
  }

  analysisData = res.data;
  renderFormats();
}

async function init(forceAnalyze = false) {
  await loadPrefs();

  try {
    if (ext.tabs?.query) {
      const [tab] = await ext.tabs.query({ active: true, currentWindow: true });
      currentTab = tab || null;
      currentUrl = tab?.url || "";
      currentHost = normalizedHost(currentUrl);
    }
  } catch {
    currentTab = null;
    currentUrl = "";
    currentHost = null;
  }

  void refreshStreams();
  if (!streamsInterval && streamsListEl) {
    streamsInterval = setInterval(refreshStreams, 2000);
  }

  renderLoading("Conectando ao down2u...");
  const ping = await ext.runtime.sendMessage({ type: "DOWN2U_PING" });
  if (!ping || !ping.online) {
    setOfflineUi();
    return;
  }

  if (ping.compatible === false) {
    setIncompatibleVersionUi(ping);
    return;
  }

  if (ping.authRequired && !ping.paired) {
    setPairingUi(ping.version || "");
    return;
  }

  bridgeOnline = true;
  statusPill.className = "status-pill online";
  statusPill.textContent = `v${ping.version || "3.0.0"} · Ativo`;
  startQueuePolling();
  void refreshStreams();
  void scanActiveTabMedia();

  if (currentHost && siteToggleRow) {
    siteToggleRow.classList.remove("hidden");
    toggleDisableSiteLabel.textContent = `Desativar só em ${currentHost}`;
    toggleDisableSite.checked = disabledDomains.includes(currentHost);
  } else if (siteToggleRow) {
    siteToggleRow.classList.add("hidden");
  }

  if (isSidePanelMode) {
    setActiveMainView("streams");
    return;
  }

  if (!/^https?:\/\//i.test(currentUrl)) {
    renderState("Abra um site de mídia compatível ou use a aba Streams para capturar fluxos de rede em qualquer página.");
    return;
  }

  if (!forceAnalyze && !isCompatibleUrl(currentUrl)) {
    renderState("Use a aba Streams para fluxos de rede detectados, selecione imagens abaixo ou analise esta página diretamente.", [
      { label: "Analisar no down2u", primary: true, onClick: analyzeActiveUrl },
      { label: "☆ Salvar favorito", primary: false, onClick: () => saveCurrentBookmark(currentUrl, currentTab?.title || currentUrl) }
    ]);
    return;
  }

  await analyzeActiveUrl();
}

if (typeof window !== "undefined" && window.addEventListener) {
  window.addEventListener("unload", () => {
    stopQueuePolling();
    if (streamsInterval) clearInterval(streamsInterval);
  });
}

void init(false);

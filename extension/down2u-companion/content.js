(() => {
  if (window.__down2uCompanionLoaded) return;
  window.__down2uCompanionLoaded = true;

  const rawExt = globalThis.browser ?? globalThis.chrome;
  const runtimeOriginUrl = typeof rawExt?.runtime?.getURL === "function" ? String(rawExt.runtime.getURL("") || "") : "";
  const isFirefox = runtimeOriginUrl.startsWith("moz-extension://") ||
    (typeof globalThis.browser !== "undefined" && typeof globalThis.chrome === "undefined");
  const ext = isFirefox ? (globalThis.browser ?? globalThis.chrome) : (globalThis.chrome ?? globalThis.browser);
  const HOST_ID = "down2u-companion-host";

  const DEFAULT_SHORTCUTS = {
    enabled: true,
    markIn: "Alt+I",
    markOut: "Alt+O",
    downloadClip: "Alt+D"
  };

  // All verified down2u compatible media domains (26 priority platforms + top verified media hosts)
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

  // URLs guaranteed to be dedicated watch / video / audio / playlist pages on compatible platforms
  const DIRECT_VIDEO_URL_PATTERNS = [
    /^https?:\/\/([^/]+\.)?youtube\.com\/(watch|shorts\/[^/?#]+|live\/[^/?#]+|playlist)/i,
    /^https?:\/\/youtu\.be\/[^/?#]+/i,
    /^https?:\/\/([^/]+\.)?youtube-nocookie\.com\/embed\/[^/?#]+/i,
    /^https?:\/\/([^/]+\.)?tiktok\.com\/(@[^/]+\/video\/|video\/|t\/)/i,
    /^https?:\/\/(vm|vt)\.tiktok\.com\/[^/?#]+/i,
    /^https?:\/\/([^/]+\.)?instagram\.com\/(reel|reels|tv)\/[^/?#]+/i,
    /^https?:\/\/([^/]+\.)?facebook\.com\/(watch|reel\/|.*\/videos\/)/i,
    /^https?:\/\/fb\.watch\/[^/?#]+/i,
    /^https?:\/\/([^/]+\.)?vimeo\.com\/(\d+|video\/\d+)/i,
    /^https?:\/\/([^/]+\.)?dailymotion\.com\/video\/[^/?#]+/i,
    /^https?:\/\/dai\.ly\/[^/?#]+/i,
    /^https?:\/\/([^/]+\.)?bilibili\.(com|tv)\/(video|play)\//i,
    /^https?:\/\/b23\.tv\/[^/?#]+/i,
    /^https?:\/\/([^/]+\.)?streamable\.com\/[a-z0-9]{4,}/i,
    /^https?:\/\/([^/]+\.)?(vk\.com|vkvideo\.ru|vk\.ru)\/(video|clip)/i,
    /^https?:\/\/([^/]+\.)?rumble\.com\/v[a-z0-9]+/i,
    /^https?:\/\/([^/]+\.)?(odysee\.com|lbry\.tv)\/@[^/]+\/[^/?#]+/i,
    /^https?:\/\/([^/]+\.)?kwai\.com\/(@[^/]+\/video\/|video\/)/i,
    /^https?:\/\/(s\.kw\.ai|k\.kwai\.com)\/[^/?#]+/i,
    /^https?:\/\/([^/]+\.)?twitch\.tv\/(videos\/\d+|[^/]+\/clip\/[^/?#]+)/i,
    /^https?:\/\/clips\.twitch\.tv\/[^/?#]+/i,
    /^https?:\/\/([^/]+\.)?kick\.com\/[^/]+\/(videos|clips)\//i,
    /^https?:\/\/([^/]+\.)?snapchat\.com\/spotlight\/[^/?#]+/i,
    /^https?:\/\/[^/]+\/(videos\/watch\/|w\/)[^/?#]+/i,
    /^https?:\/\/([^/]+\.)?bitchute\.com\/video\/[^/?#]+/i,
    /^https?:\/\/([^/]+\.)?medal\.tv\/.*\/clips\/[^/?#]+/i,
    /^https?:\/\/([^/]+\.)?nicovideo\.jp\/watch\/[^/?#]+/i,
    /^https?:\/\/nico\.ms\/[^/?#]+/i,
    /^https?:\/\/v\.redd\.it\/[^/?#]+/i,
    /^https?:\/\/([^/]+\.)?loom\.com\/share\/[^/?#]+/i,
    /^https?:\/\/([^/]+\.)?ted\.com\/talks\/[^/?#]+/i,
    /^https?:\/\/([^/]+\.)?coub\.com\/view\/[^/?#]+/i,
    /^https?:\/\/([^/]+\.)?bandcamp\.com\/(track|album)\/[^/?#]+/i,
    /^https?:\/\/([^/]+\.)?soundcloud\.com\/[^/]+\/[^/?#]+/i
  ];

  // Mixed text/photo/video post pages where the button appears ONLY when a real <video> element is present
  const MIXED_POST_URL_PATTERNS = [
    /^https?:\/\/([^/]+\.)?(x|twitter|fxtwitter|vxtwitter)\.com\/[^/]+\/status\/\d+/i,
    /^https?:\/\/([^/]+\.)?instagram\.com\/p\/[^/?#]+/i,
    /^https?:\/\/([^/]+\.)?reddit\.com\/r\/[^/]+\/comments\/[^/?#]+/i,
    /^https?:\/\/([^/]+\.)?(bsky|bluesky)\.app\/profile\/[^/]+\/post\/[^/?#]+/i,
    /^https?:\/\/([^/]+\.)?threads\.(net|com)\/@[^/]+\/post\/[^/?#]+/i,
    /^https?:\/\/([^/]+\.)?pinterest\.[a-z.]+\/pin\/[^/?#]+/i,
    /^https?:\/\/([^/]+\.)?tumblr\.com\/[^/]+\/\d+/i,
    /^https?:\/\/([^/]+\.)?archive\.org\/details\/[^/?#]+/i,
    /^https?:\/\/([^/]+\.)?imgur\.com\/(gallery|a|t)\/[^/?#]+/i
  ];

  let floatingEnabled = true;
  let disabledDomains = [];
  let fabPosition = { right: 20, bottom: 20 };
  let shortcuts = { ...DEFAULT_SHORTCUTS };

  let dismissedForUrl = null;
  let lastUrl = location.href;
  let panelOpen = false;
  let activeTab = "video";
  let selectedContainer = "Mp4";
  let clipIn = null;
  let clipOut = null;
  let historyState = { url: null, downloaded: false, formattedDate: null };
  let analysisState = { url: null, loading: false, offline: false, pairingRequired: false, error: null, data: null };
  let toastTimer = null;
  let fabToastTimer = null;

  let shadow = null;
  let hostEl = null;
  let wrapEl = null;
  let fabEl = null;
  let fabDownloadedPill = null;
  let fabMiniToast = null;
  let popoverEl = null;

  let dragState = { active: false, moved: false, captured: false, pointerId: null, startX: 0, startY: 0, startRight: 20, startBottom: 20 };

  function normalizedHost(hostname) {
    return (hostname || "").toLowerCase().replace(/^www\./, "");
  }

  function isCompatibleHost(hostname) {
    const h = normalizedHost(hostname);
    return COMPATIBLE_DOMAINS.some((d) => h === d || h.endsWith("." + d));
  }

  function isDomainDisabled() {
    const h = normalizedHost(location.hostname);
    return disabledDomains.includes(h);
  }

  function getActiveVideoElement() {
    const videos = Array.from(document.querySelectorAll("video"));
    let best = null;
    let bestArea = 0;
    for (const v of videos) {
      const rect = v.getBoundingClientRect();
      if (rect.width >= 180 && rect.height >= 120 && (v.currentSrc || v.src || v.querySelector("source") || v.readyState > 0)) {
        const area = rect.width * rect.height;
        if (area > bestArea) {
          bestArea = area;
          best = v;
        }
      }
    }
    return best;
  }

  function hasVisiblePlayableVideo() {
    return getActiveVideoElement() !== null;
  }

  function shouldActivateOnCurrentPage() {
    const url = location.href;
    if (!/^https?:\/\//i.test(url)) return false;
    if (!isCompatibleHost(location.hostname)) return false;
    if (isDomainDisabled()) return false;

    if (DIRECT_VIDEO_URL_PATTERNS.some((re) => re.test(url))) {
      return true;
    }

    if (MIXED_POST_URL_PATTERNS.some((re) => re.test(url))) {
      return hasVisiblePlayableVideo();
    }

    return false;
  }

  function formatTime(sec) {
    if (sec === null || sec === undefined || Number.isNaN(sec) || sec < 0) return "--:--";
    const total = Math.floor(sec);
    const h = Math.floor(total / 3600);
    const m = Math.floor((total % 3600) / 60);
    const s = total % 60;
    const mm = String(m).padStart(2, "0");
    const ss = String(s).padStart(2, "0");
    return h > 0 ? `${String(h).padStart(2, "0")}:${mm}:${ss}` : `${mm}:${ss}`;
  }

  function hasValidClipRange() {
    if (clipIn === null && clipOut === null) return false;
    if (clipIn !== null && clipOut !== null && clipOut <= clipIn) return false;
    return true;
  }

  function clipSummaryLabel() {
    if (!hasValidClipRange()) return "";
    const from = formatTime(clipIn ?? 0);
    const to = clipOut !== null ? formatTime(clipOut) : "fim";
    return `${from}–${to}`;
  }

  async function loadPreferences() {
    try {
      const res = await ext.storage.local.get({
        showFloatingButton: true,
        disabledDomains: [],
        fabPosition: { right: 20, bottom: 20 },
        shortcuts: DEFAULT_SHORTCUTS
      });
      floatingEnabled = res?.showFloatingButton !== false;
      disabledDomains = Array.isArray(res?.disabledDomains) ? res.disabledDomains : [];
      if (res?.fabPosition && typeof res.fabPosition.right === "number" && typeof res.fabPosition.bottom === "number") {
        fabPosition = res.fabPosition;
      }
      if (res?.shortcuts && typeof res.shortcuts === "object") {
        shortcuts = { ...DEFAULT_SHORTCUTS, ...res.shortcuts };
      }
      applyHostPosition();
      evaluateVisibility();

      ext.storage.onChanged.addListener((changes, area) => {
        if (area !== "local") return;
        if (changes.showFloatingButton) {
          floatingEnabled = changes.showFloatingButton.newValue !== false;
        }
        if (changes.disabledDomains) {
          disabledDomains = Array.isArray(changes.disabledDomains.newValue) ? changes.disabledDomains.newValue : [];
        }
        if (changes.fabPosition && changes.fabPosition.newValue) {
          fabPosition = changes.fabPosition.newValue;
          applyHostPosition();
        }
        if (changes.shortcuts && changes.shortcuts.newValue) {
          shortcuts = { ...DEFAULT_SHORTCUTS, ...changes.shortcuts.newValue };
        }
        evaluateVisibility();
      });
    } catch {
      floatingEnabled = true;
    }
  }

  function clampFabPosition(right, bottom) {
    const fabW = fabEl ? Math.max(110, fabEl.offsetWidth) : 130;
    const fabH = fabEl ? Math.max(36, fabEl.offsetHeight) : 40;
    const maxRight = Math.max(8, window.innerWidth - fabW - 8);
    const maxBottom = Math.max(8, window.innerHeight - fabH - 8);
    return {
      right: Math.round(Math.min(Math.max(8, right), maxRight)),
      bottom: Math.round(Math.min(Math.max(8, bottom), maxBottom))
    };
  }

  function applyHostPosition() {
    if (!hostEl) return;
    const clamped = clampFabPosition(fabPosition.right, fabPosition.bottom);
    hostEl.style.right = `${clamped.right}px`;
    hostEl.style.bottom = `${clamped.bottom}px`;

    if (wrapEl) {
      const openBelow = clamped.bottom > window.innerHeight * 0.55;
      const alignLeft = clamped.right > window.innerWidth * 0.55;
      wrapEl.classList.toggle("open-below", openBelow);
      wrapEl.classList.toggle("align-left", alignLeft);
    }
  }

  function ensureShadowDom() {
    if (hostEl && document.documentElement.contains(hostEl)) return;

    hostEl = document.createElement("div");
    hostEl.id = HOST_ID;
    hostEl.style.cssText = "all:initial; position:fixed; bottom:20px; right:20px; z-index:2147483646; font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',Inter,sans-serif;";
    shadow = hostEl.attachShadow({ mode: "open" });

    const style = document.createElement("style");
    style.textContent = `
      * { box-sizing: border-box; font-family: -apple-system, BlinkMacSystemFont, "Segoe UI Variable Text", "Segoe UI", Inter, sans-serif; }
      .d2u-wrap { position: relative; display: flex; flex-direction: column; align-items: flex-end; gap: 9px; }
      .d2u-wrap.align-left { align-items: flex-start; }
      .d2u-wrap.open-below { flex-direction: column-reverse; }

      .d2u-fab-row { display: flex; align-items: center; gap: 5px; background: rgba(17, 18, 24, 0.94); border: 1px solid rgba(203, 216, 245, 0.16); border-radius: 999px; padding: 5px 7px 5px 10px; box-shadow: 0 10px 30px rgba(0,0,0,0.45); backdrop-filter: blur(14px); transition: border-color .15s ease; user-select: none; touch-action: none; cursor: grab; }
      .d2u-fab-row.dragging { cursor: grabbing; border-color: rgba(167, 204, 247, 0.65); }
      .d2u-fab-row:hover { border-color: rgba(167, 204, 247, 0.45); }
      .d2u-fab-btn { all: unset; cursor: pointer; display: inline-flex; align-items: center; gap: 7px; color: #F3F4F8; font-size: 13px; font-weight: 600; padding: 3px 4px 3px 0; }
      .d2u-fab-btn img { width: 20px; height: 20px; display: block; pointer-events: none; }
      .d2u-fab-done { display: none; font-size: 10.5px; font-weight: 700; color: #6EE7B7; background: rgba(110, 231, 183, 0.14); border: 1px solid rgba(110, 231, 183, 0.32); border-radius: 999px; padding: 1.5px 7px; white-space: nowrap; }
      .d2u-fab-done.show { display: inline-flex; align-items: center; }
      .d2u-fab-close { all: unset; cursor: pointer; width: 22px; height: 22px; border-radius: 50%; display: inline-flex; align-items: center; justify-content: center; color: #8B90A5; font-size: 14px; line-height: 1; transition: background .12s ease, color .12s ease; }
      .d2u-fab-close:hover { background: rgba(203, 216, 245, 0.12); color: #F3F4F8; }

      .d2u-fab-toast { display: none; background: rgba(20, 22, 29, 0.96); border: 1px solid rgba(167, 204, 247, 0.35); color: #A7CCF7; font-size: 11.5px; font-weight: 600; padding: 6px 11px; border-radius: 9px; box-shadow: 0 8px 24px rgba(0,0,0,0.45); white-space: nowrap; }
      .d2u-fab-toast.ok { border-color: rgba(110, 231, 183, 0.42); color: #6EE7B7; }
      .d2u-fab-toast.err { border-color: rgba(252, 165, 165, 0.42); color: #FCA5A5; }
      .d2u-fab-toast.show { display: block; }

      .d2u-popover { width: 352px; background: #14161D; border: 1px solid rgba(203, 216, 245, 0.15); border-radius: 14px; padding: 14px; color: #F3F4F8; box-shadow: 0 18px 48px rgba(0, 0, 0, 0.58); display: none; flex-direction: column; gap: 10px; }
      .d2u-popover.open { display: flex; }

      .d2u-head { display: flex; align-items: center; justify-content: space-between; gap: 8px; }
      .d2u-brand { display: flex; align-items: center; gap: 8px; }
      .d2u-brand img { width: 22px; height: 22px; }
      .d2u-brand-title { font-size: 14px; font-weight: 600; letter-spacing: -0.01em; color: #F3F4F8; }
      .d2u-head-actions { display: flex; align-items: center; gap: 4px; }
      .d2u-close { all: unset; cursor: pointer; width: 26px; height: 26px; border-radius: 7px; display: inline-flex; align-items: center; justify-content: center; color: #8B90A5; font-size: 16px; }
      .d2u-close:hover { background: rgba(203, 216, 245, 0.1); color: #F3F4F8; }

      .d2u-meta { background: #181A22; border: 1px solid rgba(203, 216, 245, 0.09); border-radius: 10px; padding: 10px 11px; display: flex; flex-direction: column; gap: 4px; }
      .d2u-title { font-size: 12.5px; font-weight: 600; color: #F3F4F8; display: -webkit-box; -webkit-line-clamp: 2; -webkit-box-orient: vertical; overflow: hidden; line-height: 1.35; }
      .d2u-sub { font-size: 11px; color: #989DB0; display: flex; align-items: center; gap: 6px; flex-wrap: wrap; }
      .d2u-badge { background: rgba(167, 204, 247, 0.14); color: #A7CCF7; border-radius: 5px; padding: 1.5px 6px; font-size: 10.5px; font-weight: 600; }
      .d2u-badge-ok { background: rgba(110, 231, 183, 0.14); color: #6EE7B7; border-radius: 5px; padding: 1.5px 6px; font-size: 10.5px; font-weight: 600; }

      .d2u-playlist-banner { background: rgba(167, 204, 247, 0.09); border: 1px solid rgba(167, 204, 247, 0.25); border-radius: 10px; padding: 9px 10px; display: flex; flex-direction: column; gap: 7px; }
      .d2u-playlist-txt { font-size: 11.5px; font-weight: 600; color: #D8E6FB; }
      .d2u-playlist-btns { display: grid; grid-template-columns: 1fr 1fr; gap: 6px; }
      .d2u-mini-btn { all: unset; cursor: pointer; text-align: center; font-size: 11px; font-weight: 600; padding: 6px 8px; border-radius: 7px; background: #20232E; color: #F3F4F8; border: 1px solid rgba(203, 216, 245, 0.16); transition: background .12s; }
      .d2u-mini-btn:hover { background: #2A2E3D; }
      .d2u-mini-btn.pri { background: #F2F4F8; color: #111218; border-color: transparent; }
      .d2u-mini-btn.pri:hover { background: #FFFFFF; }

      .d2u-clip-bar { background: #181A22; border: 1px solid rgba(203, 216, 245, 0.1); border-radius: 9px; padding: 7px 9px; display: flex; align-items: center; justify-content: space-between; gap: 6px; }
      .d2u-clip-btn { all: unset; cursor: pointer; font-size: 11px; font-weight: 600; color: #A7CCF7; background: rgba(167, 204, 247, 0.12); border: 1px solid rgba(167, 204, 247, 0.28); border-radius: 6px; padding: 4px 8px; white-space: nowrap; }
      .d2u-clip-btn:hover { background: rgba(167, 204, 247, 0.22); }
      .d2u-clip-range { font-size: 11px; font-weight: 600; color: #B4B9CB; text-align: center; flex: 1; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
      .d2u-clip-range.active { color: #6EE7B7; }
      .d2u-clip-clear { all: unset; cursor: pointer; font-size: 13px; color: #8B90A5; padding: 0 4px; }
      .d2u-clip-clear:hover { color: #FCA5A5; }

      .d2u-chapters { display: flex; gap: 5px; overflow-x: auto; padding-bottom: 2px; }
      .d2u-chapters::-webkit-scrollbar { height: 4px; }
      .d2u-chapters::-webkit-scrollbar-thumb { background: rgba(203, 216, 245, 0.2); border-radius: 2px; }
      .d2u-ch-chip { all: unset; cursor: pointer; flex: 0 0 auto; font-size: 10.5px; color: #B4B9CB; background: #1B1E28; border: 1px solid rgba(203, 216, 245, 0.11); border-radius: 6px; padding: 3px 7px; max-width: 150px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
      .d2u-ch-chip:hover { border-color: rgba(167, 204, 247, 0.45); color: #F3F4F8; }

      .d2u-tabs { display: grid; grid-template-columns: 1fr 1fr 1fr; gap: 4px; background: #111218; border-radius: 9px; padding: 3px; border: 1px solid rgba(203, 216, 245, 0.08); }
      .d2u-tab { all: unset; cursor: pointer; text-align: center; font-size: 12px; font-weight: 500; color: #989DB0; padding: 6px 6px; border-radius: 6px; transition: background .12s, color .12s; }
      .d2u-tab.active { background: #20232E; color: #F3F4F8; font-weight: 600; }

      .d2u-containers { display: flex; align-items: center; gap: 6px; }
      .d2u-containers-lbl { font-size: 11px; color: #8B90A5; margin-right: 2px; }
      .d2u-chip { all: unset; cursor: pointer; font-size: 11px; font-weight: 600; color: #989DB0; background: #181A22; border: 1px solid rgba(203, 216, 245, 0.12); border-radius: 6px; padding: 3px 9px; }
      .d2u-chip.active { background: rgba(167, 204, 247, 0.16); border-color: rgba(167, 204, 247, 0.45); color: #A7CCF7; }

      .d2u-list { display: flex; flex-direction: column; gap: 6px; max-height: 215px; overflow-y: auto; padding-right: 2px; }
      .d2u-list::-webkit-scrollbar { width: 5px; }
      .d2u-list::-webkit-scrollbar-thumb { background: rgba(203, 216, 245, 0.22); border-radius: 3px; }

      .d2u-opt { all: unset; cursor: pointer; display: flex; align-items: center; justify-content: space-between; gap: 8px; background: #1B1E28; border: 1px solid rgba(203, 216, 245, 0.1); border-radius: 9px; padding: 8.5px 11px; transition: background .12s, border-color .12s; }
      .d2u-opt:hover { background: #242836; border-color: rgba(167, 204, 247, 0.4); }
      .d2u-opt.primary { background: #F2F4F8; color: #111218; border-color: transparent; font-weight: 600; }
      .d2u-opt.primary:hover { background: #FFFFFF; }
      .d2u-opt-main { font-size: 12.5px; font-weight: 600; }
      .d2u-opt-sub { font-size: 11px; color: #989DB0; }
      .d2u-opt.primary .d2u-opt-sub { color: #3D4254; }

      .d2u-state { background: #181A22; border: 1px solid rgba(203, 216, 245, 0.1); border-radius: 10px; padding: 14px; text-align: center; display: flex; flex-direction: column; align-items: center; gap: 8px; }
      .d2u-state-text { font-size: 12.5px; color: #B4B9CB; line-height: 1.4; }
      .d2u-spinner { width: 20px; height: 20px; border: 2px solid rgba(167,204,247,0.22); border-top-color: #A7CCF7; border-radius: 50%; animation: d2u-spin .75s linear infinite; }
      @keyframes d2u-spin { to { transform: rotate(360deg); } }

      .d2u-actions { display: flex; gap: 8px; width: 100%; justify-content: center; margin-top: 2px; }
      .d2u-btn { all: unset; cursor: pointer; font-size: 12px; font-weight: 600; padding: 7px 13px; border-radius: 8px; }
      .d2u-btn-pri { background: #F2F4F8; color: #111218; }
      .d2u-btn-pri:hover { background: #FFFFFF; }
      .d2u-btn-sec { background: #20232E; color: #F3F4F8; border: 1px solid rgba(203, 216, 245, 0.16); }
      .d2u-btn-sec:hover { background: #292D3B; }

      .d2u-toast { font-size: 12px; font-weight: 600; padding: 8px 11px; border-radius: 8px; background: rgba(110, 231, 183, 0.15); border: 1px solid rgba(110, 231, 183, 0.38); color: #6EE7B7; display: none; text-align: center; }
      .d2u-toast.error { background: rgba(252, 165, 165, 0.15); border-color: rgba(252, 165, 165, 0.38); color: #FCA5A5; }
      .d2u-toast.show { display: block; }

      .d2u-pop-foot { display: flex; align-items: center; justify-content: space-between; border-top: 1px solid rgba(203, 216, 245, 0.08); padding-top: 7px; font-size: 10.5px; color: #7C8196; }
      .d2u-link-btn { all: unset; cursor: pointer; color: #8B90A5; font-size: 10.5px; }
      .d2u-link-btn:hover { color: #FCA5A5; }
    `;

    wrapEl = document.createElement("div");
    wrapEl.className = "d2u-wrap";

    popoverEl = document.createElement("div");
    popoverEl.className = "d2u-popover";

    fabMiniToast = document.createElement("div");
    fabMiniToast.className = "d2u-fab-toast";

    fabEl = document.createElement("div");
    fabEl.className = "d2u-fab-row";
    fabEl.title = "Clique para abrir ou arraste para reposicionar";

    const fabBtn = document.createElement("button");
    fabBtn.type = "button";
    fabBtn.className = "d2u-fab-btn";
    const fabImg = document.createElement("img");
    fabImg.src = ext.runtime.getURL("icons/logo-mark.png");
    fabImg.alt = "down2u";
    const fabLbl = document.createElement("span");
    fabLbl.textContent = "Baixar";
    fabBtn.append(fabImg, fabLbl);

    fabDownloadedPill = document.createElement("span");
    fabDownloadedPill.className = "d2u-fab-done";
    fabDownloadedPill.textContent = "✓ Baixado";

    const hideBtn = document.createElement("button");
    hideBtn.type = "button";
    hideBtn.className = "d2u-fab-close";
    hideBtn.title = "Ocultar nesta página";
    hideBtn.textContent = "×";
    hideBtn.addEventListener("click", (e) => {
      e.stopPropagation();
      dismissedForUrl = location.href;
      panelOpen = false;
      evaluateVisibility();
    });

    // Click anywhere on the floating pill (except close button) opens/closes the popover
    fabEl.addEventListener("click", (e) => {
      if (e.target && e.target.closest && e.target.closest(".d2u-fab-close")) return;
      if (dragState.moved) {
        e.preventDefault();
        e.stopPropagation();
        return;
      }
      togglePopover();
    });

    // Feature #14: Smooth pointer drag for the floating pill with persisted position
    // IMPORTANT: Never call setPointerCapture on pointerdown, or browsers retarget pointerup/click
    // away from child buttons and swallow clicks on the floating pill. Capture only after moving >= 6px.
    fabEl.addEventListener("pointerdown", (e) => {
      if (e.button !== 0) return;
      if (e.target && e.target.closest && e.target.closest(".d2u-fab-close")) return;
      dragState = {
        active: true,
        moved: false,
        captured: false,
        pointerId: e.pointerId,
        startX: e.clientX,
        startY: e.clientY,
        startRight: fabPosition.right,
        startBottom: fabPosition.bottom
      };
    });

    window.addEventListener("pointermove", (e) => {
      if (!dragState.active || (dragState.pointerId !== null && e.pointerId !== dragState.pointerId)) return;
      const dx = e.clientX - dragState.startX;
      const dy = e.clientY - dragState.startY;
      if (!dragState.moved && Math.hypot(dx, dy) < 6) return;

      if (!dragState.moved) {
        dragState.moved = true;
        fabEl.classList.add("dragging");
        try {
          fabEl.setPointerCapture(e.pointerId);
          dragState.captured = true;
        } catch {}
      }
      fabPosition = clampFabPosition(dragState.startRight - dx, dragState.startBottom - dy);
      applyHostPosition();
    });

    const endDrag = (e) => {
      if (!dragState.active || (dragState.pointerId !== null && e.pointerId !== dragState.pointerId)) return;
      const wasMoved = dragState.moved;
      const wasCaptured = dragState.captured;
      const pid = dragState.pointerId;
      dragState.active = false;
      dragState.captured = false;
      dragState.pointerId = null;
      fabEl.classList.remove("dragging");
      if (wasCaptured && pid !== null) {
        try {
          if (!fabEl.hasPointerCapture || fabEl.hasPointerCapture(pid)) {
            fabEl.releasePointerCapture(pid);
          }
        } catch {}
      }
      if (wasMoved) {
        ext.storage.local.set({ fabPosition }).catch(() => {});
        setTimeout(() => { dragState.moved = false; }, 80);
      }
    };
    window.addEventListener("pointerup", endDrag);
    window.addEventListener("pointercancel", endDrag);

    fabEl.append(fabBtn, fabDownloadedPill, hideBtn);
    wrapEl.append(popoverEl, fabMiniToast, fabEl);
    shadow.append(style, wrapEl);
    document.documentElement.appendChild(hostEl);
    applyHostPosition();
  }

  function showFabToast(message, variant = "") {
    ensureShadowDom();
    if (!fabMiniToast) return;
    clearTimeout(fabToastTimer);
    fabMiniToast.textContent = message;
    fabMiniToast.className = `d2u-fab-toast show ${variant}`.trim();
    fabToastTimer = setTimeout(() => {
      fabMiniToast.classList.remove("show");
    }, 2600);
  }

  function updateDownloadedBadgeUi() {
    if (!fabDownloadedPill) return;
    if (historyState.url === location.href && historyState.downloaded) {
      fabDownloadedPill.classList.add("show");
      fabDownloadedPill.title = historyState.formattedDate
        ? `Já baixado em ${historyState.formattedDate}`
        : "Já baixado anteriormente";
    } else {
      fabDownloadedPill.classList.remove("show");
    }
  }

  async function checkHistoryForCurrentUrl() {
    const targetUrl = location.href;
    if (historyState.url === targetUrl) return;
    historyState = { url: targetUrl, downloaded: false, formattedDate: null };
    updateDownloadedBadgeUi();

    try {
      const resp = await ext.runtime.sendMessage({ type: "DOWN2U_HISTORY_CHECK", url: targetUrl });
      if (location.href !== targetUrl) return;
      if (resp && resp.ok && resp.data?.downloaded) {
        historyState = {
          url: targetUrl,
          downloaded: true,
          formattedDate: resp.data.formattedDate || null
        };
        updateDownloadedBadgeUi();
        if (panelOpen) renderPopover();
      }
    } catch {
      // Bridge offline or unreachable — keep quiet
    }
  }

  function evaluateVisibility() {
    const shouldShow =
      floatingEnabled &&
      !document.fullscreenElement &&
      dismissedForUrl !== location.href &&
      shouldActivateOnCurrentPage();

    if (shouldShow) {
      ensureShadowDom();
      hostEl.style.display = "block";
      applyHostPosition();
      void checkHistoryForCurrentUrl();
    } else if (hostEl) {
      hostEl.style.display = "none";
      panelOpen = false;
      if (popoverEl) popoverEl.classList.remove("open");
    }
  }

  function togglePopover() {
    panelOpen = !panelOpen;
    if (!panelOpen) {
      popoverEl.classList.remove("open");
      return;
    }
    applyHostPosition();
    popoverEl.classList.add("open");
    if (analysisState.url !== location.href || (!analysisState.data && !analysisState.loading)) {
      analyzeCurrentPage();
    } else {
      renderPopover();
    }
  }

  async function analyzeCurrentPage() {
    const targetUrl = location.href;
    analysisState = { url: targetUrl, loading: true, offline: false, pairingRequired: false, error: null, data: null };
    renderPopover();

    let resp = null;
    try {
      resp = await ext.runtime.sendMessage({ type: "DOWN2U_ANALYZE", url: targetUrl });
    } catch {
      resp = { offline: true };
    }
    if (location.href !== targetUrl) return;

    if (!resp || resp.offline) {
      analysisState = { url: targetUrl, loading: false, offline: true, pairingRequired: false, error: null, data: null };
    } else if (resp.pairingRequired) {
      analysisState = {
        url: targetUrl,
        loading: false,
        offline: false,
        pairingRequired: true,
        error: "Extensão ainda não pareada com o down2u. Clique no ícone do down2u na barra do navegador e cole o código gerado em Configurações → Geral → Parear extensão.",
        data: null
      };
    } else if (!resp.ok) {
      analysisState = { url: targetUrl, loading: false, offline: false, pairingRequired: false, error: resp.error || "Falha ao analisar este vídeo.", data: null };
    } else {
      analysisState = { url: targetUrl, loading: false, offline: false, pairingRequired: false, error: null, data: resp.data };
      if (resp.data?.alreadyDownloaded) {
        historyState = {
          url: targetUrl,
          downloaded: true,
          formattedDate: resp.data.alreadyDownloaded.formattedDate || null
        };
        updateDownloadedBadgeUi();
      }
    }
    renderPopover();
  }

  function attachClipPayload(payload) {
    if (!hasValidClipRange()) return payload;
    const next = { ...payload };
    if (clipIn !== null) next.startSec = clipIn;
    if (clipOut !== null) next.endSec = clipOut;
    return next;
  }

  async function triggerDownload(payload, showFloatingFeedback = false) {
    let resp = null;
    try {
      resp = await ext.runtime.sendMessage({ type: "DOWN2U_DOWNLOAD", payload });
    } catch {
      resp = { offline: true };
    }
    const toast = popoverEl ? popoverEl.querySelector(".d2u-toast") : null;

    if (resp && resp.ok) {
      const msg = payload.startSec !== undefined || payload.endSec !== undefined
        ? `Trecho ${formatTime(payload.startSec ?? 0)}–${payload.endSec !== undefined ? formatTime(payload.endSec) : "fim"} na fila ✓`
        : "Enviado para a fila do down2u ✓";

      if (showFloatingFeedback || !panelOpen) {
        showFabToast(msg, "ok");
      }
      if (toast) {
        clearTimeout(toastTimer);
        toast.className = "d2u-toast show";
        toast.textContent = msg;
        toastTimer = setTimeout(() => toast.classList.remove("show"), 2800);
      }
    } else if (resp && resp.offline) {
      if (showFloatingFeedback || !panelOpen) {
        showFabToast("down2u offline — abra o app", "err");
      }
      analysisState = { url: location.href, loading: false, offline: true, pairingRequired: false, error: null, data: null };
      if (panelOpen) renderPopover();
    } else if (resp && resp.pairingRequired) {
      const pairShortMsg = "Pareie a extensão pelo ícone do down2u na barra do navegador.";
      if (showFloatingFeedback || !panelOpen) {
        showFabToast(pairShortMsg, "err");
      }
      analysisState = {
        url: location.href,
        loading: false,
        offline: false,
        pairingRequired: true,
        error: "Extensão ainda não pareada com o down2u. Clique no ícone do down2u na barra do navegador e cole o código gerado em Configurações → Geral → Parear extensão.",
        data: null
      };
      if (panelOpen) renderPopover();
    } else {
      const errMsg = (resp && resp.error) || "Erro ao iniciar download.";
      if (showFloatingFeedback || !panelOpen) {
        showFabToast(errMsg, "err");
      }
      if (toast) {
        clearTimeout(toastTimer);
        toast.className = "d2u-toast error show";
        toast.textContent = errMsg;
      }
    }
  }

  function capturePlayerTime(kind) {
    const video = getActiveVideoElement();
    if (!video || Number.isNaN(video.currentTime)) {
      showFabToast("Nenhum player de vídeo ativo encontrado", "err");
      return false;
    }
    const sec = Math.max(0, Math.round(video.currentTime * 10) / 10);
    if (kind === "in") {
      clipIn = sec;
      if (clipOut !== null && clipOut <= clipIn) clipOut = null;
      showFabToast(`Início marcado: ${formatTime(clipIn)}`);
    } else {
      clipOut = sec;
      if (clipIn !== null && clipOut <= clipIn) {
        clipIn = Math.max(0, clipOut - 1);
      }
      showFabToast(`Fim marcado: ${formatTime(clipOut)}`);
    }
    if (panelOpen) renderPopover();
    return true;
  }

  async function disableCurrentDomain() {
    const h = normalizedHost(location.hostname);
    if (!disabledDomains.includes(h)) {
      disabledDomains = [...disabledDomains, h];
      await ext.storage.local.set({ disabledDomains });
    }
    panelOpen = false;
    evaluateVisibility();
  }

  function renderPopover() {
    if (!popoverEl) return;
    popoverEl.textContent = "";

    const head = document.createElement("div");
    head.className = "d2u-head";
    const brand = document.createElement("div");
    brand.className = "d2u-brand";
    const img = document.createElement("img");
    img.src = ext.runtime.getURL("icons/logo-mark.png");
    const brandTitle = document.createElement("span");
    brandTitle.className = "d2u-brand-title";
    brandTitle.textContent = "down2u";
    brand.append(img, brandTitle);

    const closeBtn = document.createElement("button");
    closeBtn.className = "d2u-close";
    closeBtn.textContent = "×";
    closeBtn.addEventListener("click", () => {
      panelOpen = false;
      popoverEl.classList.remove("open");
    });
    head.append(brand, closeBtn);
    popoverEl.appendChild(head);

    if (analysisState.loading) {
      const box = document.createElement("div");
      box.className = "d2u-state";
      const sp = document.createElement("div");
      sp.className = "d2u-spinner";
      const tx = document.createElement("div");
      tx.className = "d2u-state-text";
      tx.textContent = "Analisando formatos e resoluções disponíveis...";
      box.append(sp, tx);
      popoverEl.appendChild(box);
      return;
    }

    if (analysisState.offline) {
      const box = document.createElement("div");
      box.className = "d2u-state";
      const tx = document.createElement("div");
      tx.className = "d2u-state-text";
      tx.textContent = "O aplicativo down2u está fechado ou com a extensão desativada em Configurações.";
      const actions = document.createElement("div");
      actions.className = "d2u-actions";

      const openBtn = document.createElement("button");
      openBtn.className = "d2u-btn d2u-btn-pri";
      openBtn.textContent = "Abrir down2u";
      openBtn.addEventListener("click", () => {
        window.location.href = "down2u://open";
        setTimeout(analyzeCurrentPage, 2500);
      });

      const retryBtn = document.createElement("button");
      retryBtn.className = "d2u-btn d2u-btn-sec";
      retryBtn.textContent = "Tentar novamente";
      retryBtn.addEventListener("click", analyzeCurrentPage);

      actions.append(openBtn, retryBtn);
      box.append(tx, actions);
      popoverEl.appendChild(box);
      return;
    }

    if (analysisState.error || !analysisState.data) {
      const box = document.createElement("div");
      box.className = "d2u-state";
      const tx = document.createElement("div");
      tx.className = "d2u-state-text";
      tx.textContent = analysisState.error || "Nenhuma mídia pública detectada nesta página.";
      const retryBtn = document.createElement("button");
      retryBtn.className = "d2u-btn d2u-btn-sec";
      retryBtn.textContent = "Tentar novamente";
      retryBtn.addEventListener("click", analyzeCurrentPage);
      box.append(tx, retryBtn);
      popoverEl.appendChild(box);
      return;
    }

    const d = analysisState.data;

    // Media metadata card
    const meta = document.createElement("div");
    meta.className = "d2u-meta";
    const titleEl = document.createElement("div");
    titleEl.className = "d2u-title";
    titleEl.textContent = d.title || document.title;
    const sub = document.createElement("div");
    sub.className = "d2u-sub";
    const badge = document.createElement("span");
    badge.className = "d2u-badge";
    badge.textContent = d.platform || "Mídia";
    sub.appendChild(badge);

    if (historyState.downloaded && historyState.url === location.href) {
      const dupBadge = document.createElement("span");
      dupBadge.className = "d2u-badge-ok";
      dupBadge.textContent = historyState.formattedDate ? `✓ Baixado em ${historyState.formattedDate}` : "✓ Já baixado";
      sub.appendChild(dupBadge);
    }
    if (d.duration) {
      const dur = document.createElement("span");
      dur.textContent = d.duration;
      sub.appendChild(dur);
    }
    if (d.author) {
      const auth = document.createElement("span");
      auth.textContent = d.author;
      sub.appendChild(auth);
    }
    meta.append(titleEl, sub);
    popoverEl.appendChild(meta);

    // Feature #15: Smart Playlist / Carousel detection banner
    if ((d.isCollection && d.itemCount > 1) || d.isLikelyPlaylist) {
      const plBanner = document.createElement("div");
      plBanner.className = "d2u-playlist-banner";
      const plTxt = document.createElement("div");
      plTxt.className = "d2u-playlist-txt";
      const kindLabel = d.collectionKind === "Carousel" ? "Carrossel" : "Playlist";
      plTxt.textContent = d.itemCount > 1
        ? `${kindLabel} detectada (${d.itemCount} itens)`
        : `${kindLabel} detectada nesta página`;

      const plBtns = document.createElement("div");
      plBtns.className = "d2u-playlist-btns";

      const onlyOneBtn = document.createElement("button");
      onlyOneBtn.className = "d2u-mini-btn";
      onlyOneBtn.textContent = "Baixar só este";
      onlyOneBtn.addEventListener("click", () => {
        triggerDownload(attachClipPayload({
          url: d.singleVideoUrl || d.originalUrl || location.href,
          mode: "QuickMp4",
          videoQuality: "Best",
          videoContainer: "Mp4",
          singleItemOnly: true
        }));
      });

      const openAllBtn = document.createElement("button");
      openAllBtn.className = "d2u-mini-btn pri";
      openAllBtn.textContent = "Abrir seleção no down2u";
      openAllBtn.addEventListener("click", async () => {
        const resp = await ext.runtime.sendMessage({ type: "DOWN2U_OPEN_ANALYZE", url: d.originalUrl || location.href });
        const toast = popoverEl.querySelector(".d2u-toast");
        if (toast) {
          toast.className = resp && resp.ok ? "d2u-toast show" : "d2u-toast error show";
          toast.textContent = resp && resp.ok ? "Abrindo seleção completa no down2u..." : "down2u offline.";
        }
      });

      plBtns.append(onlyOneBtn, openAllBtn);
      plBanner.append(plTxt, plBtns);
      popoverEl.appendChild(plBanner);
    }

    // Feature #9: In / Out live player clip bar (Video & Audio tabs)
    if (activeTab !== "extras") {
      const clipBar = document.createElement("div");
      clipBar.className = "d2u-clip-bar";

      const inBtn = document.createElement("button");
      inBtn.className = "d2u-clip-btn";
      inBtn.textContent = "[ Início";
      inBtn.title = `Marcar início no tempo atual (${shortcuts.markIn})`;
      inBtn.addEventListener("click", () => capturePlayerTime("in"));

      const rangeEl = document.createElement("span");
      rangeEl.className = `d2u-clip-range ${hasValidClipRange() ? "active" : ""}`;
      rangeEl.textContent = hasValidClipRange()
        ? `Trecho ${clipSummaryLabel()}`
        : "Vídeo inteiro";

      const outBtn = document.createElement("button");
      outBtn.className = "d2u-clip-btn";
      outBtn.textContent = "Fim ]";
      outBtn.title = `Marcar fim no tempo atual (${shortcuts.markOut})`;
      outBtn.addEventListener("click", () => capturePlayerTime("out"));

      clipBar.append(inBtn, rangeEl, outBtn);

      if (clipIn !== null || clipOut !== null) {
        const clearClipBtn = document.createElement("button");
        clearClipBtn.className = "d2u-clip-clear";
        clearClipBtn.title = "Limpar recorte";
        clearClipBtn.textContent = "×";
        clearClipBtn.addEventListener("click", () => {
          clipIn = null;
          clipOut = null;
          renderPopover();
        });
        clipBar.appendChild(clearClipBtn);
      }
      popoverEl.appendChild(clipBar);

      if (Array.isArray(d.chapters) && d.chapters.length > 0) {
        const chStrip = document.createElement("div");
        chStrip.className = "d2u-chapters";
        for (const ch of d.chapters.slice(0, 20)) {
          const chip = document.createElement("button");
          chip.className = "d2u-ch-chip";
          chip.textContent = `${ch.startLabel} ${ch.title}`;
          chip.title = `Recortar capítulo: ${ch.title}`;
          chip.addEventListener("click", () => {
            clipIn = ch.startSec;
            clipOut = ch.endSec;
            renderPopover();
          });
          chStrip.appendChild(chip);
        }
        popoverEl.appendChild(chStrip);
      }
    }

    // 3 Tabs: Vídeo | Áudio | Extras (Feature #13)
    const tabs = document.createElement("div");
    tabs.className = "d2u-tabs";

    for (const [id, label] of [["video", "Vídeo"], ["audio", "Áudio"], ["extras", "Extras"]]) {
      const tabBtn = document.createElement("button");
      tabBtn.className = `d2u-tab ${activeTab === id ? "active" : ""}`;
      tabBtn.textContent = label;
      tabBtn.addEventListener("click", () => {
        activeTab = id;
        renderPopover();
      });
      tabs.appendChild(tabBtn);
    }
    popoverEl.appendChild(tabs);

    const clipTag = clipSummaryLabel();

    if (activeTab === "video") {
      const contRow = document.createElement("div");
      contRow.className = "d2u-containers";
      const lbl = document.createElement("span");
      lbl.className = "d2u-containers-lbl";
      lbl.textContent = "Formato:";
      contRow.appendChild(lbl);
      for (const c of ["Mp4", "Mkv", "WebM"]) {
        const chip = document.createElement("button");
        chip.className = `d2u-chip ${selectedContainer === c ? "active" : ""}`;
        chip.textContent = c.toUpperCase();
        chip.addEventListener("click", () => {
          selectedContainer = c;
          renderPopover();
        });
        contRow.appendChild(chip);
      }
      popoverEl.appendChild(contRow);

      const list = document.createElement("div");
      list.className = "d2u-list";

      const quickBtn = document.createElement("button");
      quickBtn.className = "d2u-opt primary";
      const qMain = document.createElement("span");
      qMain.className = "d2u-opt-main";
      qMain.textContent = clipTag ? `Baixar trecho (${clipTag})` : "Rápido (MP4 compatível)";
      const qSub = document.createElement("span");
      qSub.className = "d2u-opt-sub";
      qSub.textContent = "H.264 + AAC";
      quickBtn.append(qMain, qSub);
      quickBtn.addEventListener("click", () => {
        triggerDownload(attachClipPayload({
          url: d.url || location.href,
          mode: "QuickMp4",
          videoQuality: "Best",
          videoContainer: "Mp4",
          singleItemOnly: true
        }));
      });
      list.appendChild(quickBtn);

      for (const r of (d.videoResolutions || [])) {
        const btn = document.createElement("button");
        btn.className = "d2u-opt";
        const m = document.createElement("span");
        m.className = "d2u-opt-main";
        m.textContent = r.label || r.preset;
        const s = document.createElement("span");
        s.className = "d2u-opt-sub";
        s.textContent = r.estimatedSize ? `${selectedContainer.toUpperCase()} · ${r.estimatedSize}` : selectedContainer.toUpperCase();
        btn.append(m, s);
        btn.addEventListener("click", () => {
          triggerDownload(attachClipPayload({
            url: d.url || location.href,
            mode: "Video",
            videoQuality: r.preset,
            videoContainer: selectedContainer,
            singleItemOnly: true
          }));
        });
        list.appendChild(btn);
      }
      popoverEl.appendChild(list);
    } else if (activeTab === "audio") {
      const list = document.createElement("div");
      list.className = "d2u-list";
      for (const a of (d.audioFormats || [])) {
        const btn = document.createElement("button");
        btn.className = "d2u-opt";
        const m = document.createElement("span");
        m.className = "d2u-opt-main";
        m.textContent = a.label;
        const s = document.createElement("span");
        s.className = "d2u-opt-sub";
        s.textContent = clipTag ? clipTag : "Áudio";
        btn.append(m, s);
        btn.addEventListener("click", () => {
          triggerDownload(attachClipPayload({
            url: d.url || location.href,
            mode: "AudioOnly",
            audioFormat: a.format,
            audioBitrate: a.bitrate,
            singleItemOnly: true
          }));
        });
        list.appendChild(btn);
      }
      popoverEl.appendChild(list);
    } else {
      // Feature #13: Thumbnail-only & Subtitle-only quick actions
      const list = document.createElement("div");
      list.className = "d2u-list";

      const extras = [
        { label: "Miniatura em alta resolução", sub: "JPG", payload: { mode: "ThumbnailOnly", thumbnailFormat: "Jpg" } },
        { label: "Miniatura sem compressão", sub: "PNG", payload: { mode: "ThumbnailOnly", thumbnailFormat: "Png" } },
        { label: "Apenas legenda", sub: "SRT", payload: { mode: "SubtitlesOnly", subtitleFormat: "Srt" } },
        { label: "Apenas legenda WebVTT", sub: "VTT", payload: { mode: "SubtitlesOnly", subtitleFormat: "Vtt" } },
        { label: "Transcrição limpa (sem timestamps)", sub: "TXT", payload: { mode: "SubtitlesOnly", subtitleFormat: "Txt" } }
      ];

      for (const ex of extras) {
        const btn = document.createElement("button");
        btn.className = "d2u-opt";
        const m = document.createElement("span");
        m.className = "d2u-opt-main";
        m.textContent = ex.label;
        const s = document.createElement("span");
        s.className = "d2u-opt-sub";
        s.textContent = ex.sub;
        btn.append(m, s);
        btn.addEventListener("click", () => {
          triggerDownload({ url: d.url || location.href, singleItemOnly: true, ...ex.payload });
        });
        list.appendChild(btn);
      }
      popoverEl.appendChild(list);
    }

    const toast = document.createElement("div");
    toast.className = "d2u-toast";
    popoverEl.appendChild(toast);

    // Popover footer: shortcuts hint + disable per site (Feature #14)
    const foot = document.createElement("div");
    foot.className = "d2u-pop-foot";
    const scHint = document.createElement("span");
    scHint.textContent = shortcuts.enabled
      ? `${shortcuts.markIn} / ${shortcuts.markOut} / ${shortcuts.downloadClip}`
      : "Atalhos desativados";

    const disableBtn = document.createElement("button");
    disableBtn.className = "d2u-link-btn";
    disableBtn.textContent = `Desativar em ${normalizedHost(location.hostname)}`;
    disableBtn.addEventListener("click", disableCurrentDomain);

    foot.append(scHint, disableBtn);
    popoverEl.appendChild(foot);
  }

  // Feature #11: Keyboard shortcuts (strictly inactive inside text inputs)
  function isEditableTarget(e) {
    const check = (el) => {
      if (!el || el.nodeType !== 1) return false;
      const tag = el.tagName;
      if (tag === "INPUT" || tag === "TEXTAREA" || tag === "SELECT") return true;
      if (el.isContentEditable) return true;
      return false;
    };
    if (check(document.activeElement)) return true;
    const path = typeof e.composedPath === "function" ? e.composedPath() : [e.target];
    return path.some(check);
  }

  function eventToCombo(e) {
    const parts = [];
    if (e.ctrlKey) parts.push("Ctrl");
    if (e.altKey) parts.push("Alt");
    if (e.shiftKey) parts.push("Shift");
    let key = e.key;
    if (!key || ["Control", "Alt", "Shift", "Meta"].includes(key)) return null;
    if (key.length === 1) key = key.toUpperCase();
    parts.push(key);
    return parts.join("+");
  }

  window.addEventListener("keydown", (e) => {
    if (e.key === "Escape" && panelOpen) {
      panelOpen = false;
      if (popoverEl) popoverEl.classList.remove("open");
      return;
    }
    if (!shortcuts.enabled) return;
    if (!shouldActivateOnCurrentPage()) return;
    if (isEditableTarget(e)) return;

    const combo = eventToCombo(e);
    if (!combo) return;

    if (combo.toLowerCase() === (shortcuts.markIn || "").toLowerCase()) {
      e.preventDefault();
      capturePlayerTime("in");
    } else if (combo.toLowerCase() === (shortcuts.markOut || "").toLowerCase()) {
      e.preventDefault();
      capturePlayerTime("out");
    } else if (combo.toLowerCase() === (shortcuts.downloadClip || "").toLowerCase()) {
      e.preventDefault();
      triggerDownload(attachClipPayload({
        url: location.href,
        mode: "QuickMp4",
        videoQuality: "Best",
        videoContainer: "Mp4",
        singleItemOnly: true
      }), true);
    }
  });

  function handleUrlChange() {
    if (location.href !== lastUrl) {
      lastUrl = location.href;
      panelOpen = false;
      clipIn = null;
      clipOut = null;
      historyState = { url: null, downloaded: false, formattedDate: null };
      analysisState = { url: null, loading: false, offline: false, pairingRequired: false, error: null, data: null };
      if (popoverEl) popoverEl.classList.remove("open");
      updateDownloadedBadgeUi();
      evaluateVisibility();
    }
  }

  document.addEventListener("pointerdown", (e) => {
    if (!panelOpen || !hostEl) return;
    const path = typeof e.composedPath === "function" ? e.composedPath() : [e.target];
    if (!path.includes(hostEl)) {
      panelOpen = false;
      if (popoverEl) popoverEl.classList.remove("open");
    }
  });

  document.addEventListener("fullscreenchange", evaluateVisibility);
  window.addEventListener("popstate", handleUrlChange);
  window.addEventListener("yt-navigate-finish", handleUrlChange);
  window.addEventListener("resize", applyHostPosition);

  // ==================== v3.0 UNIFIED PAGE MEDIA SCANNER & PASSIVE DRM SIGNAL ====================

  let drmSignaledForUrl = null;

  function toPublicHttpUrl(raw) {
    if (!raw || typeof raw !== "string") return null;
    const trimmed = raw.trim();
    if (!trimmed || trimmed.startsWith("data:") || trimmed.startsWith("blob:") || trimmed.startsWith("javascript:")) {
      return null;
    }
    try {
      const parsed = new URL(trimmed, location.href);
      if (parsed.protocol !== "http:" && parsed.protocol !== "https:") return null;
      if (parsed.hostname === "127.0.0.1" || parsed.hostname === "localhost") return null;
      return parsed.href;
    } catch {
      return null;
    }
  }

  function detectPassiveDrmSignals() {
    let detected = false;
    try {
      for (const el of document.querySelectorAll("video, audio")) {
        if (el.mediaKeys) {
          detected = true;
          break;
        }
      }
    } catch {
      // Ignore cross-origin / sandbox errors
    }
    if (detected && drmSignaledForUrl !== location.href) {
      drmSignaledForUrl = location.href;
      try {
        ext.runtime.sendMessage({ type: "DOWN2U_DRM_SIGNAL", url: location.href });
      } catch {
        // Ignore background disconnect
      }
    }
    return detected;
  }

  document.addEventListener("encrypted", () => {
    if (drmSignaledForUrl !== location.href) {
      drmSignaledForUrl = location.href;
      try {
        ext.runtime.sendMessage({ type: "DOWN2U_DRM_SIGNAL", url: location.href });
      } catch {
        // Ignore
      }
    }
  }, true);

  function scanPageMedia() {
    const videos = [];
    const audios = [];
    const images = [];
    const seen = new Set();

    function pushUnique(arr, item) {
      if (!item || !item.url || seen.has(item.url)) return;
      seen.add(item.url);
      arr.push(item);
    }

    // 1. Videos (<video> & nested <source>)
    for (const v of document.querySelectorAll("video")) {
      const poster = toPublicHttpUrl(v.getAttribute("poster"));
      const candidates = [v.currentSrc, v.getAttribute("src")];
      for (const s of v.querySelectorAll("source")) {
        candidates.push(s.getAttribute("src"));
      }
      for (const raw of candidates) {
        const url = toPublicHttpUrl(raw);
        if (url) {
          pushUnique(videos, {
            url,
            type: "video",
            title: v.getAttribute("title") || v.getAttribute("aria-label") || document.title || "Video",
            thumb: poster || "",
            width: v.videoWidth || 0,
            height: v.videoHeight || 0
          });
        }
      }
    }

    // 2. Audios (<audio> & nested <source>)
    for (const a of document.querySelectorAll("audio")) {
      const candidates = [a.currentSrc, a.getAttribute("src")];
      for (const s of a.querySelectorAll("source")) {
        candidates.push(s.getAttribute("src"));
      }
      for (const raw of candidates) {
        const url = toPublicHttpUrl(raw);
        if (url) {
          pushUnique(audios, {
            url,
            type: "audio",
            title: a.getAttribute("title") || a.getAttribute("aria-label") || document.title || "Audio",
            thumb: ""
          });
        }
      }
    }

    // 3. Images (<img>, <picture> highest-res srcset, OpenGraph image)
    for (const img of document.querySelectorAll("img")) {
      const w = img.naturalWidth || img.width || 0;
      const h = img.naturalHeight || img.height || 0;
      if ((w > 0 && w < 80) || (h > 0 && h < 80)) continue; // Skip UI icons and 1x1 tracking pixels

      let bestSrc = img.currentSrc || img.getAttribute("src") || img.getAttribute("data-src") || "";
      const srcset = img.getAttribute("srcset");
      if (srcset) {
        const parts = srcset.split(",").map((p) => p.trim().split(/\s+/)[0]).filter(Boolean);
        if (parts.length > 0) bestSrc = parts[parts.length - 1];
      }
      const url = toPublicHttpUrl(bestSrc);
      if (url && !/\.svg(?:$|\?)/i.test(url)) {
        pushUnique(images, {
          url,
          type: "image",
          alt: (img.getAttribute("alt") || "").trim(),
          title: (img.getAttribute("alt") || img.getAttribute("title") || "").trim() || url.split("/").pop()?.split("?")[0] || "Image",
          thumb: url,
          width: w,
          height: h
        });
      }
      if (images.length >= 80) break;
    }

    const ogImg = document.querySelector('meta[property="og:image"], meta[name="twitter:image"]');
    if (ogImg) {
      const ogUrl = toPublicHttpUrl(ogImg.getAttribute("content"));
      if (ogUrl && !/\.svg(?:$|\?)/i.test(ogUrl)) {
        pushUnique(images, {
          url: ogUrl,
          type: "image",
          alt: document.title || "Cover",
          title: document.title || "Cover",
          thumb: ogUrl,
          width: 0,
          height: 0
        });
      }
    }

    return {
      pageUrl: location.href,
      pageTitle: document.title || "",
      videos,
      audios,
      images,
      drmDetected: detectPassiveDrmSignals()
    };
  }

  ext.runtime.onMessage.addListener((msg, _sender, sendResponse) => {
    if (!msg || typeof msg !== "object") return false;
    if (msg.type === "DOWN2U_SCAN_PAGE_MEDIA") {
      const result = scanPageMedia();
      if (isFirefox || typeof sendResponse !== "function") {
        return Promise.resolve(result);
      }
      sendResponse(result);
      return true;
    }
    return false;
  });

  if (isCompatibleHost(location.hostname)) {
    let evalTimer = null;
    const observer = new MutationObserver(() => {
      if (document.hidden || document.fullscreenElement) return;
      if (evalTimer) return;
      evalTimer = setTimeout(() => {
        evalTimer = null;
        handleUrlChange();
        evaluateVisibility();
      }, 800);
    });
    observer.observe(document.body || document.documentElement, { childList: true, subtree: true });

    setInterval(() => {
      if (!document.hidden) handleUrlChange();
    }, 2000);
    loadPreferences();
    setTimeout(evaluateVisibility, 650);
  }
})();

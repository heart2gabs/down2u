(() => {
  if (window.__down2uCompanionLoaded) return;
  window.__down2uCompanionLoaded = true;

  const ext = globalThis.browser ?? globalThis.chrome;
  const HOST_ID = "down2u-companion-host";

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

  // URLs guaranteed to be dedicated watch / video / audio pages on compatible platforms
  const DIRECT_VIDEO_URL_PATTERNS = [
    /^https?:\/\/([^/]+\.)?youtube\.com\/(watch|shorts\/[^/?#]+|live\/[^/?#]+)/i,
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
  let dismissedForUrl = null;
  let lastUrl = location.href;
  let panelOpen = false;
  let activeTab = "video";
  let selectedContainer = "Mp4";
  let analysisState = { url: null, loading: false, offline: false, error: null, data: null };
  let toastTimer = null;

  let shadow = null;
  let hostEl = null;
  let fabEl = null;
  let popoverEl = null;

  function isCompatibleHost(hostname) {
    const h = (hostname || "").toLowerCase().replace(/^www\./, "");
    return COMPATIBLE_DOMAINS.some((d) => h === d || h.endsWith("." + d));
  }

  function hasVisiblePlayableVideo() {
    const videos = document.querySelectorAll("video");
    for (const v of videos) {
      const rect = v.getBoundingClientRect();
      if (rect.width >= 180 && rect.height >= 120 && (v.currentSrc || v.src || v.querySelector("source") || v.readyState > 0)) {
        return true;
      }
    }
    return false;
  }

  function shouldActivateOnCurrentPage() {
    const url = location.href;
    if (!/^https?:\/\//i.test(url)) return false;
    if (!isCompatibleHost(location.hostname)) return false;

    // 1. Dedicated video/audio watch page on a compatible site
    if (DIRECT_VIDEO_URL_PATTERNS.some((re) => re.test(url))) {
      return true;
    }

    // 2. Mixed-content post page on a compatible site ONLY when an actual video element is mounted
    if (MIXED_POST_URL_PATTERNS.some((re) => re.test(url))) {
      return hasVisiblePlayableVideo();
    }

    return false;
  }

  async function loadPreferences() {
    try {
      const res = await ext.storage.local.get({ showFloatingButton: true });
      floatingEnabled = res?.showFloatingButton !== false;
      evaluateVisibility();
      ext.storage.onChanged.addListener((changes, area) => {
        if (area === "local" && changes.showFloatingButton) {
          floatingEnabled = changes.showFloatingButton.newValue !== false;
          evaluateVisibility();
        }
      });
    } catch {
      floatingEnabled = true;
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
      .d2u-wrap { position: relative; display: flex; flex-direction: column; align-items: flex-end; gap: 10px; }
      .d2u-fab-row { display: flex; align-items: center; gap: 4px; background: rgba(17, 18, 24, 0.94); border: 1px solid rgba(203, 216, 245, 0.16); border-radius: 999px; padding: 5px 7px 5px 10px; box-shadow: 0 10px 30px rgba(0,0,0,0.45); backdrop-filter: blur(14px); transition: transform .15s ease, border-color .15s ease; }
      .d2u-fab-row:hover { border-color: rgba(167, 204, 247, 0.45); transform: translateY(-1px); }
      .d2u-fab-btn { all: unset; cursor: pointer; display: inline-flex; align-items: center; gap: 8px; color: #F3F4F8; font-size: 13px; font-weight: 600; padding: 3px 6px 3px 0; }
      .d2u-fab-btn img { width: 20px; height: 20px; display: block; }
      .d2u-fab-close { all: unset; cursor: pointer; width: 22px; height: 22px; border-radius: 50%; display: inline-flex; align-items: center; justify-content: center; color: #8B90A5; font-size: 14px; line-height: 1; transition: background .12s ease, color .12s ease; }
      .d2u-fab-close:hover { background: rgba(203, 216, 245, 0.12); color: #F3F4F8; }

      .d2u-popover { width: 336px; background: #14161D; border: 1px solid rgba(203, 216, 245, 0.15); border-radius: 14px; padding: 14px; color: #F3F4F8; box-shadow: 0 18px 48px rgba(0, 0, 0, 0.58); display: none; flex-direction: column; gap: 11px; }
      .d2u-popover.open { display: flex; }

      .d2u-head { display: flex; align-items: center; justify-content: space-between; gap: 8px; }
      .d2u-brand { display: flex; align-items: center; gap: 8px; }
      .d2u-brand img { width: 22px; height: 22px; }
      .d2u-brand-title { font-size: 14px; font-weight: 600; letter-spacing: -0.01em; color: #F3F4F8; }
      .d2u-close { all: unset; cursor: pointer; width: 26px; height: 26px; border-radius: 7px; display: inline-flex; align-items: center; justify-content: center; color: #8B90A5; font-size: 16px; }
      .d2u-close:hover { background: rgba(203, 216, 245, 0.1); color: #F3F4F8; }

      .d2u-meta { background: #181A22; border: 1px solid rgba(203, 216, 245, 0.09); border-radius: 10px; padding: 10px 11px; display: flex; flex-direction: column; gap: 4px; }
      .d2u-title { font-size: 12.5px; font-weight: 600; color: #F3F4F8; display: -webkit-box; -webkit-line-clamp: 2; -webkit-box-orient: vertical; overflow: hidden; line-height: 1.35; }
      .d2u-sub { font-size: 11px; color: #989DB0; display: flex; align-items: center; gap: 6px; flex-wrap: wrap; }
      .d2u-badge { background: rgba(167, 204, 247, 0.14); color: #A7CCF7; border-radius: 5px; padding: 1.5px 6px; font-size: 10.5px; font-weight: 600; }

      .d2u-tabs { display: grid; grid-template-columns: 1fr 1fr; gap: 4px; background: #111218; border-radius: 9px; padding: 3px; border: 1px solid rgba(203, 216, 245, 0.08); }
      .d2u-tab { all: unset; cursor: pointer; text-align: center; font-size: 12px; font-weight: 500; color: #989DB0; padding: 6px 8px; border-radius: 6px; transition: background .12s, color .12s; }
      .d2u-tab.active { background: #20232E; color: #F3F4F8; font-weight: 600; }

      .d2u-containers { display: flex; align-items: center; gap: 6px; }
      .d2u-containers-lbl { font-size: 11px; color: #8B90A5; margin-right: 2px; }
      .d2u-chip { all: unset; cursor: pointer; font-size: 11px; font-weight: 600; color: #989DB0; background: #181A22; border: 1px solid rgba(203, 216, 245, 0.12); border-radius: 6px; padding: 3px 9px; }
      .d2u-chip.active { background: rgba(167, 204, 247, 0.16); border-color: rgba(167, 204, 247, 0.45); color: #A7CCF7; }

      .d2u-list { display: flex; flex-direction: column; gap: 6px; max-height: 230px; overflow-y: auto; padding-right: 2px; }
      .d2u-list::-webkit-scrollbar { width: 5px; }
      .d2u-list::-webkit-scrollbar-thumb { background: rgba(203, 216, 245, 0.22); border-radius: 3px; }

      .d2u-opt { all: unset; cursor: pointer; display: flex; align-items: center; justify-content: space-between; gap: 8px; background: #1B1E28; border: 1px solid rgba(203, 216, 245, 0.1); border-radius: 9px; padding: 9px 11px; transition: background .12s, border-color .12s; }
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
    `;

    const wrap = document.createElement("div");
    wrap.className = "d2u-wrap";

    popoverEl = document.createElement("div");
    popoverEl.className = "d2u-popover";

    fabEl = document.createElement("div");
    fabEl.className = "d2u-fab-row";

    const fabBtn = document.createElement("button");
    fabBtn.className = "d2u-fab-btn";
    const fabImg = document.createElement("img");
    fabImg.src = ext.runtime.getURL("icons/logo-mark.png");
    fabImg.alt = "down2u";
    const fabLbl = document.createElement("span");
    fabLbl.textContent = "Baixar";
    fabBtn.append(fabImg, fabLbl);
    fabBtn.addEventListener("click", togglePopover);

    const hideBtn = document.createElement("button");
    hideBtn.className = "d2u-fab-close";
    hideBtn.title = "Ocultar nesta página";
    hideBtn.textContent = "×";
    hideBtn.addEventListener("click", (e) => {
      e.stopPropagation();
      dismissedForUrl = location.href;
      panelOpen = false;
      evaluateVisibility();
    });

    fabEl.append(fabBtn, hideBtn);
    wrap.append(popoverEl, fabEl);
    shadow.append(style, wrap);
    document.documentElement.appendChild(hostEl);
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
    popoverEl.classList.add("open");
    if (analysisState.url !== location.href || (!analysisState.data && !analysisState.loading)) {
      analyzeCurrentPage();
    } else {
      renderPopover();
    }
  }

  async function analyzeCurrentPage() {
    const targetUrl = location.href;
    analysisState = { url: targetUrl, loading: true, offline: false, error: null, data: null };
    renderPopover();

    const resp = await ext.runtime.sendMessage({ type: "DOWN2U_ANALYZE", url: targetUrl });
    if (location.href !== targetUrl) return;

    if (!resp || resp.offline) {
      analysisState = { url: targetUrl, loading: false, offline: true, error: null, data: null };
    } else if (!resp.ok) {
      analysisState = { url: targetUrl, loading: false, offline: false, error: resp.error || "Falha ao analisar este vídeo.", data: null };
    } else {
      analysisState = { url: targetUrl, loading: false, offline: false, error: null, data: resp.data };
    }
    renderPopover();
  }

  async function triggerDownload(payload) {
    const toast = popoverEl.querySelector(".d2u-toast");
    const resp = await ext.runtime.sendMessage({ type: "DOWN2U_DOWNLOAD", payload });
    if (!toast) return;

    clearTimeout(toastTimer);
    if (resp && resp.ok) {
      toast.className = "d2u-toast show";
      toast.textContent = "Enviado para o down2u ✓";
      toastTimer = setTimeout(() => {
        toast.classList.remove("show");
      }, 2800);
    } else if (resp && resp.offline) {
      analysisState = { url: location.href, loading: false, offline: true, error: null, data: null };
      renderPopover();
    } else {
      toast.className = "d2u-toast error show";
      toast.textContent = (resp && resp.error) || "Erro ao iniciar download.";
    }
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

    const tabs = document.createElement("div");
    tabs.className = "d2u-tabs";
    const vidTab = document.createElement("button");
    vidTab.className = `d2u-tab ${activeTab === "video" ? "active" : ""}`;
    vidTab.textContent = "Vídeo";
    vidTab.addEventListener("click", () => {
      activeTab = "video";
      renderPopover();
    });

    const audTab = document.createElement("button");
    audTab.className = `d2u-tab ${activeTab === "audio" ? "active" : ""}`;
    audTab.textContent = "Áudio";
    audTab.addEventListener("click", () => {
      activeTab = "audio";
      renderPopover();
    });
    tabs.append(vidTab, audTab);
    popoverEl.appendChild(tabs);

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
      qMain.textContent = "Rápido (MP4 compatível)";
      const qSub = document.createElement("span");
      qSub.className = "d2u-opt-sub";
      qSub.textContent = "H.264 + AAC";
      quickBtn.append(qMain, qSub);
      quickBtn.addEventListener("click", () => {
        triggerDownload({
          url: d.url || location.href,
          mode: "QuickMp4",
          videoQuality: "Best",
          videoContainer: "Mp4"
        });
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
          triggerDownload({
            url: d.url || location.href,
            mode: "Video",
            videoQuality: r.preset,
            videoContainer: selectedContainer
          });
        });
        list.appendChild(btn);
      }
      popoverEl.appendChild(list);
    } else {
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
        s.textContent = "Áudio";
        btn.append(m, s);
        btn.addEventListener("click", () => {
          triggerDownload({
            url: d.url || location.href,
            mode: "AudioOnly",
            audioFormat: a.format,
            audioBitrate: a.bitrate
          });
        });
        list.appendChild(btn);
      }
      popoverEl.appendChild(list);
    }

    const toast = document.createElement("div");
    toast.className = "d2u-toast";
    popoverEl.appendChild(toast);
  }

  function handleUrlChange() {
    if (location.href !== lastUrl) {
      lastUrl = location.href;
      panelOpen = false;
      analysisState = { url: null, loading: false, offline: false, error: null, data: null };
      if (popoverEl) popoverEl.classList.remove("open");
      evaluateVisibility();
    }
  }

  document.addEventListener("fullscreenchange", evaluateVisibility);
  window.addEventListener("popstate", handleUrlChange);
  window.addEventListener("yt-navigate-finish", handleUrlChange);

  let evalTimer = null;
  const observer = new MutationObserver(() => {
    clearTimeout(evalTimer);
    evalTimer = setTimeout(() => {
      handleUrlChange();
      evaluateVisibility();
    }, 500);
  });
  observer.observe(document.documentElement, { childList: true, subtree: true });

  setInterval(handleUrlChange, 1200);
  loadPreferences();
  setTimeout(evaluateVisibility, 650);
})();

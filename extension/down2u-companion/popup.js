const isPromiseApi = typeof globalThis.browser !== "undefined";
const ext = globalThis.browser ?? globalThis.chrome;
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

let activeTabMode = "video";
let selectedContainer = "Mp4";
let currentUrl = null;
let currentHost = null;
let analysisData = null;
let toastTimer = null;
let queueInterval = null;
let disabledDomains = [];
let shortcuts = { ...DEFAULT_SHORTCUTS };
let recordingButton = null;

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

function renderShortcutButtons() {
  toggleShortcuts.checked = shortcuts.enabled !== false;
  scInBtn.textContent = shortcuts.markIn;
  scOutBtn.textContent = shortcuts.markOut;
  scDlBtn.textContent = shortcuts.downloadClip;
}

async function loadPrefs() {
  try {
    const res = await ext.storage.local.get({
      showFloatingButton: true,
      disabledDomains: [],
      shortcuts: DEFAULT_SHORTCUTS
    });
    toggleFloating.checked = res?.showFloatingButton !== false;
    disabledDomains = Array.isArray(res?.disabledDomains) ? res.disabledDomains : [];
    shortcuts = { ...DEFAULT_SHORTCUTS, ...(res?.shortcuts || {}) };
    renderShortcutButtons();
  } catch {
    toggleFloating.checked = true;
  }
}

toggleFloating.addEventListener("change", () => {
  ext.storage.local.set({ showFloatingButton: toggleFloating.checked });
});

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

toggleShortcuts.addEventListener("change", () => {
  shortcuts = { ...shortcuts, enabled: toggleShortcuts.checked };
  ext.storage.local.set({ shortcuts });
});

for (const btn of [scInBtn, scOutBtn, scDlBtn]) {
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
  if (parts.length === 0) return; // Require at least one modifier key so normal typing never collides
  const key = e.key.length === 1 ? e.key.toUpperCase() : e.key;
  parts.push(key);

  const field = recordingButton.dataset.key;
  shortcuts = { ...shortcuts, [field]: parts.join("+") };
  ext.storage.local.set({ shortcuts });
  recordingButton.classList.remove("recording");
  recordingButton = null;
  renderShortcutButtons();
});

scResetBtn.addEventListener("click", () => {
  shortcuts = { ...DEFAULT_SHORTCUTS };
  ext.storage.local.set({ shortcuts });
  renderShortcutButtons();
});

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

function renderFormats() {
  if (!analysisData) return;
  const d = analysisData;
  contentEl.textContent = "";

  const meta = document.createElement("div");
  meta.className = "meta-card";
  const t = document.createElement("div");
  t.className = "meta-title";
  t.textContent = d.title || currentUrl;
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
  meta.append(t, sub);
  contentEl.appendChild(meta);

  // Feature #15: Smart Playlist / Carousel detection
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
    // Firefox Promise API rejects unexpected callback arguments (BUG-030)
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
  stopQueuePolling();
  queueSection.classList.add("hidden");
  statusPill.className = "status-pill offline";
  statusPill.textContent = "Offline";
  renderState("Abra o down2u no computador para analisar e baixar vídeos diretamente do navegador.", [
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
}

function setIncompatibleVersionUi(ping) {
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
    "Para proteger sua fila e histórico, pareie esta extensão com o down2u: abra Configurações → Extensão → Parear extensão e cole o código abaixo.";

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

  statusPill.className = "status-pill online";
  statusPill.textContent = `v${ping.version || "2.0.0"} · Ativo`;
  startQueuePolling();

  const [tab] = await ext.tabs.query({ active: true, currentWindow: true });
  currentUrl = tab?.url || "";
  currentHost = normalizedHost(currentUrl);

  if (currentHost) {
    siteToggleRow.classList.remove("hidden");
    toggleDisableSiteLabel.textContent = `Desativar só em ${currentHost}`;
    toggleDisableSite.checked = disabledDomains.includes(currentHost);
  } else {
    siteToggleRow.classList.add("hidden");
  }

  if (!/^https?:\/\//i.test(currentUrl)) {
    renderState("Abra um site de vídeo compatível (YouTube, TikTok, Instagram, X, Vimeo, Twitch, etc.) para baixar.");
    return;
  }

  if (!forceAnalyze && !isCompatibleUrl(currentUrl)) {
    renderState("Este site não está na lista de plataformas de vídeo com detecção automática.", [
      { label: "Analisar mesmo assim", primary: false, onClick: analyzeActiveUrl }
    ]);
    return;
  }

  await analyzeActiveUrl();
}

window.addEventListener("unload", stopQueuePolling);
init(false);

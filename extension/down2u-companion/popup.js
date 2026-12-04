const statusPill = document.getElementById("status-pill");
const contentEl = document.getElementById("content");
const toastEl = document.getElementById("toast");
const toggleFloating = document.getElementById("toggle-floating");

let activeTabMode = "video";
let selectedContainer = "Mp4";
let currentUrl = null;
let analysisData = null;
let toastTimer = null;

chrome.storage.local.get({ showFloatingButton: true }, (res) => {
  toggleFloating.checked = res.showFloatingButton !== false;
});

toggleFloating.addEventListener("change", () => {
  chrome.storage.local.set({ showFloatingButton: toggleFloating.checked });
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
  const resp = await chrome.runtime.sendMessage({ type: "DOWN2U_DOWNLOAD", payload });
  if (resp && resp.ok) {
    showToast("Enviado para o down2u ✓");
  } else if (resp && resp.offline) {
    setOfflineUi();
  } else {
    showToast((resp && resp.error) || "Erro ao enviar download.", true);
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

  const tabs = document.createElement("div");
  tabs.className = "tabs";
  const vTab = document.createElement("button");
  vTab.className = `tab ${activeTabMode === "video" ? "active" : ""}`;
  vTab.textContent = "Vídeo";
  vTab.addEventListener("click", () => {
    activeTabMode = "video";
    renderFormats();
  });

  const aTab = document.createElement("button");
  aTab.className = `tab ${activeTabMode === "audio" ? "active" : ""}`;
  aTab.textContent = "Áudio";
  aTab.addEventListener("click", () => {
    activeTabMode = "audio";
    renderFormats();
  });
  tabs.append(vTab, aTab);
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
        videoContainer: "Mp4"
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
          videoContainer: selectedContainer
        })
      );
      list.appendChild(btn);
    }
    contentEl.appendChild(list);
  } else {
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
          audioBitrate: a.bitrate
        })
      );
      list.appendChild(btn);
    }
    contentEl.appendChild(list);
  }
}

function setOfflineUi() {
  statusPill.className = "status-pill offline";
  statusPill.textContent = "Offline";
  renderState("Abra o down2u no computador para analisar e baixar vídeos diretamente do navegador.", [
    {
      label: "Abrir down2u",
      primary: true,
      onClick: () => {
        chrome.tabs.create({ url: "down2u://open", active: false });
        setTimeout(init, 2500);
      }
    },
    { label: "Reconectar", primary: false, onClick: init }
  ]);
}

async function init() {
  renderLoading("Conectando ao down2u...");
  const ping = await chrome.runtime.sendMessage({ type: "DOWN2U_PING" });
  if (!ping || !ping.online) {
    setOfflineUi();
    return;
  }

  statusPill.className = "status-pill online";
  statusPill.textContent = `v${ping.version || "1.1.0"} · Ativo`;

  const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
  currentUrl = tab?.url || "";
  if (!/^https?:\/\//i.test(currentUrl)) {
    renderState("Abra uma página com vídeo (YouTube, TikTok, Instagram, X, Vimeo, Twitch e 1.700+ sites) para baixar.");
    return;
  }

  renderLoading("Analisando formatos e resoluções...");
  const res = await chrome.runtime.sendMessage({ type: "DOWN2U_ANALYZE", url: currentUrl });
  if (!res || res.offline) {
    setOfflineUi();
    return;
  }
  if (!res.ok) {
    renderState("Nenhuma mídia pública compatível encontrada nesta página.", [
      { label: "Tentar novamente", primary: false, onClick: init }
    ]);
    return;
  }

  analysisData = res.data;
  renderFormats();
}

init();

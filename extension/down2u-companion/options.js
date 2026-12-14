const rawExt = globalThis.browser ?? globalThis.chrome;
const runtimeOriginUrl = typeof rawExt?.runtime?.getURL === "function" ? String(rawExt.runtime.getURL("") || "") : "";
const isFirefox = runtimeOriginUrl.startsWith("moz-extension://") ||
  (typeof globalThis.browser !== "undefined" && typeof globalThis.chrome === "undefined");
const ext = isFirefox ? (globalThis.browser ?? globalThis.chrome) : (globalThis.chrome ?? globalThis.browser);
const Detector = globalThis.Down2uStreamDetector;
const I18n = globalThis.Down2uI18n;

const statusBanner = document.getElementById("status-banner");
const importFileInput = document.getElementById("import-file-input");

const BOOL_FIELDS = [
  "sendHeadersToApp",
  "includeCookieInHeaders",
  "noRestorePref",
  "detectStreams",
  "detectSubtitles",
  "detectDirectFiles",
  "detectCustom",
  "hideSegments",
  "useTabTitleAsSource",
  "useTabTitleAsFilename",
  "appendTimestampToFilename",
  "disableDetectionNotifications",
  "disableAllNotifications",
  "autoDownloadEnabled",
  "streamlinkUsePlayer"
];

const NUM_FIELDS = ["minSizeMb", "maxVisiblePopup", "ytDlpFragments"];

const STR_FIELDS = [
  "language",
  "outputExtension",
  "blacklist",
  "customExtensions",
  "customContentTypes",
  "copyFormat",
  "proxyUrl",
  "ytDlpDownloader",
  "ytDlpCookiesFromBrowser",
  "ytDlpExtraArgs",
  "ffmpegExtraArgs",
  "streamlinkExtraArgs",
  "nm3u8ExtraArgs",
  "userCommand1",
  "userCommand2",
  "userCommand3",
  "regexPattern",
  "regexReplacement"
];

let currentOptions = { ...Detector.DEFAULT_STREAM_OPTIONS };

function showBanner(msg, isError = false) {
  statusBanner.textContent = msg;
  statusBanner.className = isError ? "banner error" : "banner";
  statusBanner.classList.remove("hidden");
  setTimeout(() => statusBanner.classList.add("hidden"), 4000);
}

function populateForm(opts) {
  currentOptions = { ...Detector.DEFAULT_STREAM_OPTIONS, ...opts };
  for (const k of BOOL_FIELDS) {
    const el = document.getElementById(`opt-${k}`);
    if (el) el.checked = Boolean(currentOptions[k]);
  }
  for (const k of NUM_FIELDS) {
    const el = document.getElementById(`opt-${k}`);
    if (el) el.value = String(currentOptions[k] ?? 0);
  }
  for (const k of STR_FIELDS) {
    const el = document.getElementById(`opt-${k}`);
    if (el) el.value = String(currentOptions[k] ?? "");
  }
}

function readForm() {
  const next = { ...currentOptions };
  for (const k of BOOL_FIELDS) {
    const el = document.getElementById(`opt-${k}`);
    if (el) next[k] = Boolean(el.checked);
  }
  for (const k of NUM_FIELDS) {
    const el = document.getElementById(`opt-${k}`);
    if (el) next[k] = Number(el.value) || 0;
  }
  for (const k of STR_FIELDS) {
    const el = document.getElementById(`opt-${k}`);
    if (el) next[k] = String(el.value ?? "");
  }
  return next;
}

async function loadOptions() {
  const res = await ext.runtime.sendMessage({ type: "DOWN2U_GET_OPTIONS" });
  if (res?.ok && res.options) {
    populateForm(res.options);
    if (I18n) I18n.setLocale(res.options.language || "auto");
  } else {
    populateForm(Detector.DEFAULT_STREAM_OPTIONS);
  }
}

document.getElementById("btn-save").addEventListener("click", async () => {
  const candidate = readForm();
  const check = Detector.validateAndNormalizeOptions(candidate);
  if (!check.valid) {
    showBanner(check.error || "Configuração inválida.", true);
    return;
  }
  const res = await ext.runtime.sendMessage({ type: "DOWN2U_SAVE_OPTIONS", options: check.options });
  if (res?.ok) {
    populateForm(res.options);
    showBanner(I18n ? I18n.t("optionsSaved") : "Configurações salvas ✓");
  } else {
    showBanner(res?.error || "Falha ao salvar.", true);
  }
});

document.getElementById("btn-reset").addEventListener("click", async () => {
  const res = await ext.runtime.sendMessage({ type: "DOWN2U_SAVE_OPTIONS", options: { ...Detector.DEFAULT_STREAM_OPTIONS } });
  if (res?.ok) {
    populateForm(res.options);
    showBanner(I18n ? I18n.t("optionsResetDone") : "Configurações restauradas.");
  }
});

document.getElementById("btn-export").addEventListener("click", () => {
  const payload = Detector.exportOptionsPayload(readForm());
  const blob = new Blob([JSON.stringify(payload, null, 2)], { type: "application/json" });
  const url = URL.createObjectURL(blob);
  const a = document.createElement("a");
  a.href = url;
  a.download = "down2u-companion-options-v3.json";
  a.click();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
  showBanner(I18n ? I18n.t("optionsExportDone") : "Exportado ✓");
});

document.getElementById("btn-import").addEventListener("click", () => {
  importFileInput.value = "";
  importFileInput.click();
});

importFileInput.addEventListener("change", async () => {
  const file = importFileInput.files?.[0];
  if (!file) return;
  if (file.size > 512 * 1024) {
    showBanner("Arquivo excede limite máximo (512 KB).", true);
    return;
  }
  try {
    const text = await file.text();
    const parsed = JSON.parse(text);
    const check = Detector.validateAndNormalizeOptions(parsed);
    if (!check.valid || !check.options) {
      showBanner(I18n ? I18n.t("optionsImportError", check.error || "schema") : (check.error || "JSON inválido"), true);
      return;
    }
    const res = await ext.runtime.sendMessage({ type: "DOWN2U_SAVE_OPTIONS", options: check.options });
    if (res?.ok) {
      populateForm(res.options);
      showBanner(I18n ? I18n.t("optionsImportDone") : "Configurações importadas ✓");
    } else {
      showBanner(res?.error || "Erro ao aplicar importação.", true);
    }
  } catch (err) {
    showBanner(I18n ? I18n.t("optionsImportError", err?.message || "parse") : "JSON inválido.", true);
  }
});

void loadOptions();

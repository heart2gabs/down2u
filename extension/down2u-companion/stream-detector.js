/**
 * down2u Companion v3.0 — Clean-Room Universal Network Stream & Media Detector Engine (MIT License)
 * Zero third-party MPL-2.0 code. Built strictly for MV3 Service Workers / Event Pages & Node unit tests.
 */
(() => {
  const DEFAULT_STREAM_OPTIONS = Object.freeze({
    language: "auto",
    detectionPaused: false,
    detectStreams: true,
    detectSubtitles: true,
    detectDirectFiles: false,
    detectCustom: true,
    hideSegments: true,
    minSizeMb: 0,
    maxSessionEntries: 250,
    maxVisiblePopup: 50,
    noRestorePref: false,
    sendHeadersToApp: true,
    includeCookieInHeaders: true,
    useTabTitleAsSource: true,
    useTabTitleAsFilename: true,
    appendTimestampToFilename: false,
    outputExtension: "mp4", // ts | mp4 | mkv
    copyFormat: "yt-dlp", // url | kodi | table | yt-dlp | ffmpeg | streamlink | hlsdl | n_m3u8dl_re | user1 | user2 | user3
    directDownloadNonManifest: false,
    autoDownloadEnabled: false,
    disableDetectionNotifications: false,
    disableAllNotifications: false,
    blacklist: "",
    customExtensions: "",
    customContentTypes: "",
    proxyUrl: "",
    ytDlpFragments: 4,
    ytDlpDownloader: "",
    ytDlpCookiesFromBrowser: "",
    ytDlpExtraArgs: "",
    ffmpegExtraArgs: "",
    streamlinkUsePlayer: false,
    streamlinkExtraArgs: "",
    hlsdlExtraArgs: "",
    nm3u8ExtraArgs: "",
    userCommand1: "yt-dlp --referer \"%referer%\" -o \"%filename%.mp4\" \"%url%\"",
    userCommand2: "ffmpeg -i \"%url%\" -c copy \"%filename%.mp4\"",
    userCommand3: "\"%url%\"",
    regexPattern: "",
    regexReplacement: ""
  });

  const ALLOWED_COPY_FORMATS = new Set([
    "url", "kodi", "table", "yt-dlp", "ffmpeg", "streamlink", "hlsdl", "n_m3u8dl_re", "user1", "user2", "user3"
  ]);
  const ALLOWED_OUTPUT_EXTS = new Set(["ts", "mp4", "mkv"]);
  const ALLOWED_LANGUAGES = new Set(["auto", "pt-BR", "en-US", "es-ES"]);

  const STREAM_EXTENSIONS = new Map([
    ["m3u8", { category: "stream", format: "HLS", isManifest: true }],
    ["mpd", { category: "stream", format: "DASH", isManifest: true }],
    ["f4m", { category: "stream", format: "HDS", isManifest: true }]
  ]);

  const STREAM_CONTENT_TYPES = new Map([
    ["application/x-mpegurl", { category: "stream", format: "HLS", isManifest: true }],
    ["application/vnd.apple.mpegurl", { category: "stream", format: "HLS", isManifest: true }],
    ["audio/vnd.apple.mpegurl", { category: "stream", format: "HLS", isManifest: true }],
    ["audio/mpegurl", { category: "stream", format: "HLS", isManifest: true }],
    ["application/dash+xml", { category: "stream", format: "DASH", isManifest: true }],
    ["application/f4m", { category: "stream", format: "HDS", isManifest: true }],
    ["application/f4m+xml", { category: "stream", format: "HDS", isManifest: true }],
    ["application/vnd.ms-sstr+xml", { category: "stream", format: "MSS", isManifest: true }]
  ]);

  const SUBTITLE_EXTENSIONS = new Map([
    ["vtt", { category: "subtitles", format: "VTT", isManifest: false }],
    ["srt", { category: "subtitles", format: "SRT", isManifest: false }],
    ["ttml", { category: "subtitles", format: "TTML", isManifest: false }],
    ["ttml2", { category: "subtitles", format: "TTML", isManifest: false }],
    ["dfxp", { category: "subtitles", format: "DFXP", isManifest: false }]
  ]);

  const SUBTITLE_CONTENT_TYPES = new Map([
    ["text/vtt", { category: "subtitles", format: "VTT", isManifest: false }],
    ["application/x-subrip", { category: "subtitles", format: "SRT", isManifest: false }],
    ["application/ttml+xml", { category: "subtitles", format: "TTML", isManifest: false }],
    ["application/ttaf+xml", { category: "subtitles", format: "DFXP", isManifest: false }]
  ]);

  const DIRECT_FILE_EXTENSIONS = new Map([
    ["mp4", { category: "files", format: "MP4", isManifest: false }],
    ["m4v", { category: "files", format: "MP4", isManifest: false }],
    ["m4s", { category: "files", format: "MP4", isManifest: false, isSegmentExt: true }],
    ["cmfv", { category: "files", format: "MP4", isManifest: false, isSegmentExt: true }],
    ["cmfa", { category: "files", format: "AAC", isManifest: false, isSegmentExt: true }],
    ["ts", { category: "files", format: "TS", isManifest: false, isSegmentExt: true }],
    ["m2t", { category: "files", format: "TS", isManifest: false }],
    ["aac", { category: "files", format: "AAC", isManifest: false }],
    ["m4a", { category: "files", format: "AAC", isManifest: false }],
    ["mp3", { category: "files", format: "MP3", isManifest: false }],
    ["ogg", { category: "files", format: "OGG", isManifest: false }],
    ["ogv", { category: "files", format: "OGG", isManifest: false }],
    ["oga", { category: "files", format: "OGG", isManifest: false }],
    ["opus", { category: "files", format: "OGG", isManifest: false }],
    ["weba", { category: "files", format: "WEBM", isManifest: false }],
    ["webm", { category: "files", format: "WEBM", isManifest: false }]
  ]);

  const DIRECT_FILE_CONTENT_TYPES = new Map([
    ["video/mp4", { category: "files", format: "MP4", isManifest: false }],
    ["video/x-m4v", { category: "files", format: "MP4", isManifest: false }],
    ["video/mp2t", { category: "files", format: "TS", isManifest: false, isSegmentMime: true }],
    ["audio/aac", { category: "files", format: "AAC", isManifest: false }],
    ["audio/mp4", { category: "files", format: "AAC", isManifest: false }],
    ["audio/x-m4a", { category: "files", format: "AAC", isManifest: false }],
    ["audio/mpeg", { category: "files", format: "MP3", isManifest: false }],
    ["audio/ogg", { category: "files", format: "OGG", isManifest: false }],
    ["video/ogg", { category: "files", format: "OGG", isManifest: false }],
    ["audio/opus", { category: "files", format: "OGG", isManifest: false }],
    ["audio/webm", { category: "files", format: "WEBM", isManifest: false }],
    ["video/webm", { category: "files", format: "WEBM", isManifest: false }]
  ]);

  const SEGMENT_NAME_REGEX = /(?:^|[_\-/])(?:seg(?:ment)?|chunk|frag(?:ment)?|media|part|init)[_\-]?\d+/i;
  const MASTER_PLAYLIST_REGEX = /(?:^|[_\-/])(?:master|index|playlist|manifest|hls_master|main)(?:\.[^./]+)?$/i;

  function normalizeContentType(rawHeader) {
    if (typeof rawHeader !== "string") return "";
    const semi = rawHeader.indexOf(";");
    const core = semi >= 0 ? rawHeader.slice(0, semi) : rawHeader;
    return core.trim().toLowerCase();
  }

  function parseHeaderList(headers) {
    const out = {};
    if (!Array.isArray(headers)) return out;
    for (const h of headers) {
      if (!h || typeof h.name !== "string") continue;
      const key = h.name.trim().toLowerCase();
      if (!key) continue;
      const val = typeof h.value === "string" ? h.value : "";
      if (key === "cookie" && out[key]) {
        out[key] = `${out[key]}; ${val}`;
      } else {
        out[key] = val;
      }
    }
    return out;
  }

  function extractFinalPathSegment(parsedUrl) {
    if (!parsedUrl || typeof parsedUrl.pathname !== "string") return "";
    const rawPath = parsedUrl.pathname;
    const segments = rawPath.split("/").filter((s) => s.length > 0);
    if (segments.length === 0) return "";
    let last = segments[segments.length - 1];
    try {
      last = decodeURIComponent(last);
    } catch {
      // Keep raw segment if invalid URI encoding
    }
    return last;
  }

  /**
   * Extracts the file extension strictly from the final path segment.
   * Eliminates false positives like /thumb.mp4.jpg (returns "jpg") or /assets.ts/img.png (returns "png").
   */
  function extractPathExtension(parsedUrl) {
    const seg = extractFinalPathSegment(parsedUrl);
    if (!seg) return "";
    const dot = seg.lastIndexOf(".");
    if (dot <= 0 || dot === seg.length - 1) return "";
    const ext = seg.slice(dot + 1).toLowerCase();
    if (!/^[a-z0-9]{1,10}$/.test(ext)) return "";
    return ext;
  }

  function parseLineList(raw) {
    if (typeof raw !== "string" || !raw.trim()) return [];
    return raw
      .split(/\r?\n/)
      .map((l) => l.trim().toLowerCase())
      .filter((l) => l.length > 0 && !l.startsWith("#"));
  }

  function isMssManifestUrl(parsedUrl) {
    const lowerPath = (parsedUrl.pathname || "").toLowerCase();
    return /\.ism\/manifest(?:$|[/?])/i.test(lowerPath) || lowerPath.endsWith(".ism/manifest");
  }

  function isVimeoDashJsonUrl(parsedUrl) {
    const pathAndSearch = `${parsedUrl.pathname || ""}${parsedUrl.search || ""}`.toLowerCase();
    return /\/master\.json\b/i.test(parsedUrl.pathname || "") && pathAndSearch.includes("base64_init=1");
  }

  function isSegmentEntry(parsedUrl, ext, mime, isManifest) {
    if (isManifest) return false;
    if (ext === "m4s" || ext === "cmfv" || ext === "cmfa" || ext === "ts") return true;
    if (mime === "video/mp2t") return true;
    const seg = extractFinalPathSegment(parsedUrl);
    if (SEGMENT_NAME_REGEX.test(seg) && (ext === "mp4" || ext === "m4a" || ext === "aac" || ext === "webm" || ext === "ts" || ext === "m4s")) {
      return true;
    }
    return false;
  }

  function isMasterPlaylist(parsedUrl, format) {
    if (format !== "HLS" && format !== "DASH" && format !== "MSS" && format !== "HDS") return false;
    const seg = extractFinalPathSegment(parsedUrl);
    if (isVimeoDashJsonUrl(parsedUrl) || isMssManifestUrl(parsedUrl) || format === "DASH") return true;
    if (MASTER_PLAYLIST_REGEX.test(seg)) return true;
    const lower = `${parsedUrl.pathname}${parsedUrl.search}`.toLowerCase();
    if (lower.includes("chunklist") || lower.includes("variant") || /_\d{3,4}p\.m3u8$/i.test(seg)) return false;
    return seg.toLowerCase().endsWith(".m3u8");
  }

  function isBlacklisted(entry, blacklistLines) {
    if (!blacklistLines || blacklistLines.length === 0) return false;
    const haystack = [
      entry.url || "",
      entry.documentUrl || "",
      entry.originUrl || "",
      entry.initiator || "",
      entry.contentType || "",
      entry.category || "",
      entry.format || ""
    ].join(" ").toLowerCase();

    for (const rule of blacklistLines) {
      if (haystack.includes(rule)) return true;
    }
    return false;
  }

  /**
   * Core clean-room media classifier for a network request/response pair.
   * Returns a normalized entry descriptor or null if ignored/filtered.
   */
  function detectNetworkMedia(input, options = DEFAULT_STREAM_OPTIONS) {
    const opts = { ...DEFAULT_STREAM_OPTIONS, ...(options || {}) };
    if (opts.detectionPaused) return null;
    if (!input || typeof input.url !== "string") return null;

    let parsedUrl;
    try {
      parsedUrl = new URL(input.url);
    } catch {
      return null;
    }

    if (parsedUrl.protocol !== "http:" && parsedUrl.protocol !== "https:") return null;
    // Never capture traffic to down2u's own local bridge
    if (parsedUrl.hostname === "127.0.0.1" || parsedUrl.hostname === "localhost") return null;

    const ext = extractPathExtension(parsedUrl);
    const mime = normalizeContentType(input.contentType || "");
    const customExts = new Set(parseLineList(opts.customExtensions).map((e) => e.replace(/^\./, "")));
    const customMimes = new Set(parseLineList(opts.customContentTypes));

    let match = null;

    // 1. Special adaptive stream signatures (MSS .ism/manifest, Vimeo master.json?base64_init=1)
    if (isMssManifestUrl(parsedUrl)) {
      match = { category: "stream", format: "MSS", isManifest: true };
    } else if (isVimeoDashJsonUrl(parsedUrl)) {
      match = { category: "stream", format: "DASH", isManifest: true };
    }

    // 2. Match by final path extension (strict final-segment match)
    if (!match && ext) {
      if (STREAM_EXTENSIONS.has(ext)) {
        match = { ...STREAM_EXTENSIONS.get(ext) };
      } else if (SUBTITLE_EXTENSIONS.has(ext)) {
        match = { ...SUBTITLE_EXTENSIONS.get(ext) };
      } else if (DIRECT_FILE_EXTENSIONS.has(ext)) {
        match = { ...DIRECT_FILE_EXTENSIONS.get(ext) };
      } else if (customExts.has(ext)) {
        match = { category: "custom", format: ext.toUpperCase(), isManifest: false };
      }
    }

    // 3. Match by normalized Content-Type (works even on extensionless URLs and ; charset=utf-8 headers!)
    if (!match && mime) {
      if (STREAM_CONTENT_TYPES.has(mime)) {
        match = { ...STREAM_CONTENT_TYPES.get(mime) };
      } else if (SUBTITLE_CONTENT_TYPES.has(mime)) {
        match = { ...SUBTITLE_CONTENT_TYPES.get(mime) };
      } else if (DIRECT_FILE_CONTENT_TYPES.has(mime)) {
        match = { ...DIRECT_FILE_CONTENT_TYPES.get(mime) };
      } else if (customMimes.has(mime)) {
        match = { category: "custom", format: mime.split("/")[1]?.toUpperCase() || "CUSTOM", isManifest: false };
      }
    }

    if (!match) return null;

    // Category toggles
    if (match.category === "stream" && !opts.detectStreams) return null;
    if (match.category === "subtitles" && !opts.detectSubtitles) return null;
    if (match.category === "files" && !opts.detectDirectFiles) return null;
    if (match.category === "custom" && !opts.detectCustom) return null;

    // Smart anti-spam segment filtering
    const segment = isSegmentEntry(parsedUrl, ext, mime, match.isManifest);
    if (segment && opts.hideSegments) return null;

    // Minimum size filter (applied to direct files & custom non-manifest entries when Content-Length is known)
    const contentLength = typeof input.contentLength === "number" && Number.isFinite(input.contentLength) && input.contentLength >= 0
      ? input.contentLength
      : null;
    const minBytes = Math.max(0, Number(opts.minSizeMb) || 0) * 1024 * 1024;
    if (!match.isManifest && match.category !== "subtitles" && minBytes > 0 && contentLength !== null && contentLength < minBytes) {
      return null;
    }

    const reqHeaders = input.requestHeaders || {};
    const filename = extractFinalPathSegment(parsedUrl) || `${match.format.toLowerCase()}.${ext || "stream"}`;
    const master = isMasterPlaylist(parsedUrl, match.format);

    const entry = {
      id: `${Date.now().toString(36)}_${Math.random().toString(36).slice(2, 8)}`,
      url: parsedUrl.href,
      filename,
      extension: ext || (match.format === "HLS" ? "m3u8" : match.format === "DASH" ? "mpd" : ""),
      category: match.category,
      format: match.format,
      isManifest: Boolean(match.isManifest),
      isMaster: Boolean(master),
      isSegment: Boolean(segment),
      contentType: mime,
      contentLength,
      tabId: typeof input.tabId === "number" ? input.tabId : -1,
      tabTitle: typeof input.tabTitle === "string" ? input.tabTitle : "",
      hostname: parsedUrl.hostname,
      documentUrl: typeof input.documentUrl === "string" ? input.documentUrl : "",
      originUrl: typeof input.originUrl === "string" ? input.originUrl : "",
      initiator: typeof input.initiator === "string" ? input.initiator : "",
      incognito: Boolean(input.incognito),
      possibleDrm: Boolean(input.possibleDrm),
      timestamp: typeof input.timestamp === "number" ? input.timestamp : Date.now(),
      headers: {
        referer: typeof reqHeaders.referer === "string" ? reqHeaders.referer : "",
        origin: typeof reqHeaders.origin === "string" ? reqHeaders.origin : "",
        userAgent: typeof reqHeaders["user-agent"] === "string"
          ? reqHeaders["user-agent"]
          : (typeof reqHeaders.userAgent === "string" ? reqHeaders.userAgent : ""),
        cookie: typeof reqHeaders.cookie === "string" ? reqHeaders.cookie : ""
      }
    };

    const blacklistLines = parseLineList(opts.blacklist);
    if (isBlacklisted(entry, blacklistLines)) return null;

    return entry;
  }

  /**
   * Ephemeral in-memory correlation cache keyed by webRequest requestId (TTL ~15s).
   * Preserves Referer, Origin, User-Agent, and Cookie between onBeforeSendHeaders and onHeadersReceived.
   */
  function createRequestHeaderCache(ttlMs = 15000, maxEntries = 600) {
    const map = new Map();

    function prune(now = Date.now()) {
      for (const [key, rec] of map.entries()) {
        if (now - rec.storedAt > ttlMs) {
          map.delete(key);
        }
      }
      while (map.size > maxEntries) {
        const oldestKey = map.keys().next().value;
        map.delete(oldestKey);
      }
    }

    return {
      set(requestId, record, now = Date.now()) {
        if (!requestId) return;
        if (map.size >= maxEntries) prune(now);
        map.set(String(requestId), { ...record, storedAt: now });
      },
      get(requestId, now = Date.now()) {
        if (!requestId) return null;
        const rec = map.get(String(requestId));
        if (!rec) return null;
        if (now - rec.storedAt > ttlMs) {
          map.delete(String(requestId));
          return null;
        }
        return rec;
      },
      delete(requestId) {
        if (!requestId) return;
        map.delete(String(requestId));
      },
      prune,
      size: () => map.size
    };
  }

  /**
   * Strips Cookie/Set-Cookie and excludes incognito entries before any disk persistence (Previous Sessions).
   */
  function sanitizeEntriesForPreviousSessions(entries) {
    if (!Array.isArray(entries)) return [];
    const safe = [];
    for (const item of entries) {
      if (!item || item.incognito === true) continue;
      const cleanHeaders = item.headers ? {
        referer: item.headers.referer || "",
        origin: item.headers.origin || "",
        userAgent: item.headers.userAgent || ""
        // NEVER persist cookie / set-cookie to storage.local
      } : {};
      safe.push({
        id: item.id,
        url: item.url,
        filename: item.filename,
        extension: item.extension,
        category: item.category,
        format: item.format,
        isManifest: Boolean(item.isManifest),
        isMaster: Boolean(item.isMaster),
        contentType: item.contentType || "",
        contentLength: item.contentLength ?? null,
        tabId: -1,
        tabTitle: item.tabTitle || "",
        hostname: item.hostname || "",
        incognito: false,
        possibleDrm: Boolean(item.possibleDrm),
        timestamp: item.timestamp || Date.now(),
        headers: cleanHeaders
      });
    }
    return safe;
  }

  /**
   * Filters session entries respecting strict incognito isolation.
   */
  function filterEntriesForScope(entries, { scope = "tab", activeTabId = -1, isIncognitoContext = false, query = "", limit = 50 } = {}) {
    const q = String(query || "").trim().toLowerCase();
    const list = (Array.isArray(entries) ? entries : []).filter((e) => {
      if (!e) return false;
      // Strict incognito isolation: normal windows never see incognito entries; incognito windows only see incognito/their tab
      if (Boolean(e.incognito) !== Boolean(isIncognitoContext)) return false;
      if (scope === "tab" && e.tabId !== activeTabId) return false;
      if (q) {
        const hay = `${e.filename || ""} ${e.url || ""} ${e.format || ""} ${e.category || ""} ${e.tabTitle || ""} ${e.hostname || ""}`.toLowerCase();
        if (!hay.includes(q)) return false;
      }
      return true;
    });

    // Prioritize Master Playlists visually inside the same recency window, then newest first
    list.sort((a, b) => {
      if (a.isMaster !== b.isMaster) return a.isMaster ? -1 : 1;
      return (b.timestamp || 0) - (a.timestamp || 0);
    });

    const cap = Math.max(1, Math.min(500, Number(limit) || 50));
    return list.slice(0, cap);
  }

  // ==================== SAFE SHELL SANITIZATION & REGEX GUARD (ANTI-COMMAND INJECTION) ====================

  /**
   * Sanitizes any interpolated value before embedding in a CLI command string.
   * Strips CR/LF/NUL/control chars and neutralizes quotes, backticks, $(...), ${...}, and Windows %VAR% expansion.
   */
  function sanitizeShellValue(raw, maxLen = 4096) {
    if (typeof raw !== "string") return "";
    let s = raw
      .replace(/[\r\n\0\u0001-\u001F\u007F]/g, " ")
      .slice(0, maxLen);

    // Neutralize command substitution & shell expansion vectors across Bash, PowerShell, and CMD
    s = s
      .replace(/`/g, "")
      .replace(/\$\(/g, "(")
      .replace(/\$\{/g, "{")
      .replace(/%([A-Za-z_][A-Za-z0-9_]*)%/g, "$1")
      .replace(/"/g, "'")
      .replace(/[|&;<>]/g, (m) => encodeURIComponent(m));

    return s.trim();
  }

  function sanitizeFilenameBase(raw, fallback = "stream") {
    const base = String(raw || "")
      .replace(/[\r\n\0\u0001-\u001F\u007F]/g, " ")
      .replace(/[\\/:*?"<>|`$%;&]/g, "_")
      .replace(/\s+/g, " ")
      .trim()
      .replace(/^\.+|\.+$/g, "");
    const safe = base.slice(0, 120);
    return safe || fallback;
  }

  function quoteArg(value) {
    const clean = sanitizeShellValue(value);
    return `"${clean}"`;
  }

  function validateUserRegex(pattern) {
    if (!pattern || typeof pattern !== "string") return { valid: true, regex: null };
    if (pattern.length > 200) return { valid: false, error: "Regex pattern too long (max 200 chars)." };
    // Guard against classic ReDoS nested quantifiers like (a+)+, (.*)+, ([a-z]+)*, (a|aa)+
    if (/\([^)]*[+*?][^)]*\)[+*{]/.test(pattern) || /\(\.\*\)[+*{]/.test(pattern)) {
      return { valid: false, error: "Potentially unsafe nested quantifier regex rejected (ReDoS protection)." };
    }
    try {
      const rx = new RegExp(pattern, "g");
      return { valid: true, regex: rx };
    } catch (err) {
      return { valid: false, error: err?.message || "Invalid regex syntax." };
    }
  }

  function applySafeRegexReplace(text, pattern, replacement) {
    if (!pattern) return text;
    const check = validateUserRegex(pattern);
    if (!check.valid || !check.regex) return text;
    const bounded = String(text || "").slice(0, 8192);
    const cleanRepl = sanitizeShellValue(String(replacement || ""), 512);
    return bounded.replace(check.regex, cleanRepl);
  }

  function buildOutputFilename(entry, options) {
    const opts = { ...DEFAULT_STREAM_OPTIONS, ...(options || {}) };
    const ext = ALLOWED_OUTPUT_EXTS.has(opts.outputExtension) ? opts.outputExtension : "mp4";
    const rawBase = opts.useTabTitleAsFilename && entry.tabTitle
      ? entry.tabTitle
      : (entry.filename || "stream").replace(/\.[^.]+$/, "");
    let base = sanitizeFilenameBase(rawBase, "stream");
    if (opts.appendTimestampToFilename) {
      const ts = new Date(entry.timestamp || Date.now()).toISOString().replace(/[:.]/g, "-").slice(0, 19);
      base = `${base}_${ts}`;
    }
    return { base, full: `${base}.${ext}`, ext };
  }

  function generateCliCommand(entry, formatOverride, options = DEFAULT_STREAM_OPTIONS) {
    const opts = { ...DEFAULT_STREAM_OPTIONS, ...(options || {}) };
    const format = ALLOWED_COPY_FORMATS.has(formatOverride) ? formatOverride : (ALLOWED_COPY_FORMATS.has(opts.copyFormat) ? opts.copyFormat : "yt-dlp");
    const safeUrl = sanitizeShellValue(entry.url || "", 4096);
    const includeCookie = opts.includeCookieInHeaders !== false;
    const referer = opts.sendHeadersToApp !== false ? sanitizeShellValue(entry.headers?.referer || "", 2048) : "";
    const origin = opts.sendHeadersToApp !== false ? sanitizeShellValue(entry.headers?.origin || "", 512) : "";
    const ua = opts.sendHeadersToApp !== false ? sanitizeShellValue(entry.headers?.userAgent || "", 512) : "";
    const cookie = opts.sendHeadersToApp !== false && includeCookie ? sanitizeShellValue(entry.headers?.cookie || "", 4096) : "";
    const proxy = sanitizeShellValue(opts.proxyUrl || "", 512);
    const tabTitle = sanitizeFilenameBase(entry.tabTitle || entry.hostname || "stream");
    const { base: fileBase, full: fileFull } = buildOutputFilename(entry, opts);
    const timestamp = new Date(entry.timestamp || Date.now()).toISOString();

    let cmd = "";

    if (format === "url") {
      cmd = entry.url || "";
    } else if (format === "kodi") {
      const kodiParams = [];
      if (ua) kodiParams.push(`User-Agent=${encodeURIComponent(ua)}`);
      if (referer) kodiParams.push(`Referer=${encodeURIComponent(referer)}`);
      if (origin) kodiParams.push(`Origin=${encodeURIComponent(origin)}`);
      if (cookie) kodiParams.push(`Cookie=${encodeURIComponent(cookie)}`);
      cmd = kodiParams.length > 0 ? `${safeUrl}|${kodiParams.join("&")}` : safeUrl;
    } else if (format === "table") {
      const source = sanitizeShellValue(opts.useTabTitleAsSource && entry.tabTitle ? entry.tabTitle : (entry.hostname || ""), 240);
      cmd = [entry.format || entry.category, entry.filename || "", safeUrl, source, timestamp].join("\t");
    } else if (format === "yt-dlp") {
      const parts = ["yt-dlp", "--no-part", "--restrict-filenames"];
      const frags = Math.max(1, Math.min(16, Number(opts.ytDlpFragments) || 4));
      parts.push("-N", String(frags));
      if (opts.ytDlpDownloader) parts.push("--downloader", quoteArg(opts.ytDlpDownloader));
      if (proxy) parts.push("--proxy", quoteArg(proxy));
      if (referer) parts.push("--referer", quoteArg(referer));
      if (ua) parts.push("--user-agent", quoteArg(ua));
      if (origin) parts.push("--add-header", quoteArg(`Origin: ${origin}`));
      if (cookie) {
        parts.push("--add-header", quoteArg(`Cookie: ${cookie}`));
      } else if (opts.ytDlpCookiesFromBrowser) {
        parts.push("--cookies-from-browser", quoteArg(opts.ytDlpCookiesFromBrowser));
      }
      parts.push("-o", quoteArg(`${fileBase}.%(ext)s`));
      if (opts.ytDlpExtraArgs) parts.push(sanitizeShellValue(opts.ytDlpExtraArgs, 512));
      parts.push("--", quoteArg(safeUrl));
      cmd = parts.join(" ");
    } else if (format === "ffmpeg") {
      const parts = ["ffmpeg"];
      const hdrs = [];
      if (referer) hdrs.push(`Referer: ${referer}`);
      if (origin) hdrs.push(`Origin: ${origin}`);
      if (ua) hdrs.push(`User-Agent: ${ua}`);
      if (cookie) hdrs.push(`Cookie: ${cookie}`);
      if (hdrs.length > 0) parts.push("-headers", quoteArg(hdrs.join("\\r\\n") + "\\r\\n"));
      if (proxy) parts.push("-http_proxy", quoteArg(proxy));
      parts.push("-i", quoteArg(safeUrl), "-c", "copy");
      if (opts.ffmpegExtraArgs) parts.push(sanitizeShellValue(opts.ffmpegExtraArgs, 512));
      parts.push(quoteArg(fileFull));
      cmd = parts.join(" ");
    } else if (format === "streamlink") {
      const parts = ["streamlink"];
      if (referer) parts.push("--http-header", quoteArg(`Referer=${referer}`));
      if (origin) parts.push("--http-header", quoteArg(`Origin=${origin}`));
      if (ua) parts.push("--http-header", quoteArg(`User-Agent=${ua}`));
      if (cookie) parts.push("--http-header", quoteArg(`Cookie=${cookie}`));
      if (proxy) parts.push("--http-proxy", quoteArg(proxy));
      if (!opts.streamlinkUsePlayer) parts.push("-o", quoteArg(fileFull));
      if (opts.streamlinkExtraArgs) parts.push(sanitizeShellValue(opts.streamlinkExtraArgs, 512));
      parts.push(quoteArg(safeUrl), "best");
      cmd = parts.join(" ");
    } else if (format === "hlsdl") {
      const parts = ["hlsdl", "-b"];
      if (ua) parts.push("-u", quoteArg(ua));
      if (referer) parts.push("-h", quoteArg(`Referer: ${referer}`));
      if (cookie) parts.push("-h", quoteArg(`Cookie: ${cookie}`));
      if (proxy) parts.push("-p", quoteArg(proxy));
      parts.push("-o", quoteArg(fileFull));
      if (opts.hlsdlExtraArgs) parts.push(sanitizeShellValue(opts.hlsdlExtraArgs, 512));
      parts.push(quoteArg(safeUrl));
      cmd = parts.join(" ");
    } else if (format === "n_m3u8dl_re") {
      const parts = ["N_m3u8DL-RE", quoteArg(safeUrl), "--save-name", quoteArg(fileBase)];
      if (referer) parts.push("-H", quoteArg(`Referer: ${referer}`));
      if (origin) parts.push("-H", quoteArg(`Origin: ${origin}`));
      if (ua) parts.push("-H", quoteArg(`User-Agent: ${ua}`));
      if (cookie) parts.push("-H", quoteArg(`Cookie: ${cookie}`));
      if (proxy) parts.push("--custom-proxy", quoteArg(proxy));
      if (opts.nm3u8ExtraArgs) parts.push(sanitizeShellValue(opts.nm3u8ExtraArgs, 512));
      cmd = parts.join(" ");
    } else if (format === "user1" || format === "user2" || format === "user3") {
      const tplKey = format === "user1" ? "userCommand1" : format === "user2" ? "userCommand2" : "userCommand3";
      const tpl = String(opts[tplKey] || "\"%url%\"");
      const replacements = {
        "%url%": safeUrl,
        "%filename%": fileBase,
        "%useragent%": ua,
        "%referer%": referer,
        "%cookie%": cookie,
        "%proxy%": proxy,
        "%origin%": origin,
        "%tabtitle%": tabTitle,
        "%timestamp%": timestamp
      };
      cmd = tpl.replace(/%(url|filename|useragent|referer|cookie|proxy|origin|tabtitle|timestamp)%/gi, (m) => {
        return replacements[m.toLowerCase()] ?? "";
      });
      // Scrub any residual control characters from user template
      cmd = cmd.replace(/[\r\n\0]/g, " ").trim();
    }

    if (opts.regexPattern && format !== "url") {
      cmd = applySafeRegexReplace(cmd, opts.regexPattern, opts.regexReplacement);
    }

    return cmd;
  }

  // ==================== STRICT OPTIONS JSON SCHEMA VALIDATOR ====================

  function validateAndNormalizeOptions(raw) {
    if (!raw || typeof raw !== "object" || Array.isArray(raw)) {
      return { valid: false, error: "Root JSON must be an object.", options: null };
    }

    // Accept either { schemaVersion: 1, options: {...} } or flat options object
    let source = raw;
    if ("options" in raw) {
      if (typeof raw.schemaVersion !== "number" || raw.schemaVersion < 1 || raw.schemaVersion > 1) {
        return { valid: false, error: "Unsupported options schemaVersion.", options: null };
      }
      if (!raw.options || typeof raw.options !== "object" || Array.isArray(raw.options)) {
        return { valid: false, error: "Invalid options object.", options: null };
      }
      source = raw.options;
    }

    const allowedKeys = new Set(Object.keys(DEFAULT_STREAM_OPTIONS));
    let recognized = 0;
    const unknown = [];
    for (const k of Object.keys(source)) {
      if (allowedKeys.has(k)) recognized++;
      else unknown.push(k);
    }
    if (recognized === 0) {
      return { valid: false, error: "No recognized down2u Companion option keys found.", options: null };
    }
    if (unknown.length > 0 && recognized < unknown.length) {
      return { valid: false, error: `Too many unrecognized keys: ${unknown.slice(0, 5).join(", ")}`, options: null };
    }

    const normalized = { ...DEFAULT_STREAM_OPTIONS };
    for (const key of Object.keys(DEFAULT_STREAM_OPTIONS)) {
      if (!(key in source)) continue;
      const defVal = DEFAULT_STREAM_OPTIONS[key];
      const val = source[key];
      if (typeof defVal === "boolean") {
        if (typeof val !== "boolean") return { valid: false, error: `Option '${key}' must be boolean.`, options: null };
        normalized[key] = val;
      } else if (typeof defVal === "number") {
        if (typeof val !== "number" || !Number.isFinite(val)) return { valid: false, error: `Option '${key}' must be a finite number.`, options: null };
        normalized[key] = val;
      } else if (typeof defVal === "string") {
        if (typeof val !== "string") return { valid: false, error: `Option '${key}' must be a string.`, options: null };
        if (val.length > 8192) return { valid: false, error: `Option '${key}' exceeds max length.`, options: null };
        normalized[key] = val;
      }
    }

    if (!ALLOWED_LANGUAGES.has(normalized.language)) normalized.language = "auto";
    if (!ALLOWED_OUTPUT_EXTS.has(normalized.outputExtension)) normalized.outputExtension = "mp4";
    if (!ALLOWED_COPY_FORMATS.has(normalized.copyFormat)) normalized.copyFormat = "yt-dlp";
    normalized.minSizeMb = Math.max(0, Math.min(10000, normalized.minSizeMb));
    normalized.maxSessionEntries = Math.max(20, Math.min(1000, Math.round(normalized.maxSessionEntries)));
    normalized.maxVisiblePopup = Math.max(5, Math.min(500, Math.round(normalized.maxVisiblePopup)));
    normalized.ytDlpFragments = Math.max(1, Math.min(16, Math.round(normalized.ytDlpFragments)));

    if (normalized.regexPattern) {
      const rxCheck = validateUserRegex(normalized.regexPattern);
      if (!rxCheck.valid) {
        return { valid: false, error: `Invalid regexPattern: ${rxCheck.error}`, options: null };
      }
    }

    return { valid: true, error: null, options: normalized };
  }

  function exportOptionsPayload(options) {
    const check = validateAndNormalizeOptions(options);
    return {
      schemaVersion: 1,
      app: "down2u-companion",
      version: "3.0.0",
      exportedAtUtc: new Date().toISOString(),
      options: check.valid ? check.options : { ...DEFAULT_STREAM_OPTIONS }
    };
  }

  const api = {
    DEFAULT_STREAM_OPTIONS,
    normalizeContentType,
    parseHeaderList,
    extractPathExtension,
    extractFinalPathSegment,
    detectNetworkMedia,
    createRequestHeaderCache,
    sanitizeEntriesForPreviousSessions,
    filterEntriesForScope,
    sanitizeShellValue,
    sanitizeFilenameBase,
    validateUserRegex,
    applySafeRegexReplace,
    generateCliCommand,
    validateAndNormalizeOptions,
    exportOptionsPayload
  };

  globalThis.Down2uStreamDetector = api;
  if (typeof module !== "undefined" && module.exports) {
    module.exports = api;
  }
})();

# down2u Companion v3.0 (Chromium / Edge Extension)

Official Manifest V3 browser companion extension for **down2u v3.0** — compatible with **Google Chrome, Microsoft Edge, Brave, Opera, Vivaldi, and Arc**. *(For Mozilla Firefox 140+, use `extension/down2u-companion-firefox`.)*

## What's New in v3.0

- **Always-On Universal Network Stream & Media Detector (100% Clean-Room MIT)**:
  - Passively detects HLS (`.m3u8`), DASH (`.mpd` & Vimeo `master.json?base64_init=1`), HDS (`.f4m`), MSS (`.ism/manifest`), Subtitles (`.vtt`, `.srt`, `.ttml`, `.dfxp`), Direct Media files (`.mp4`, `.m4a`, `.mp3`, `.webm`, `.ogg`, etc.), and user-defined custom extensions/MIME types via MV3 `webRequest` — including extensionless CDN streams with `; charset=utf-8` Content-Type normalization.
  - Strict final-segment extension matching eliminates false positives (e.g. `/thumb.mp4.jpg` or `/assets.ts/img.png`), with smart **Master vs. segment anti-spam filtering**, minimum size MB threshold, domain/MIME blacklist, and `requestId` header correlation (`Referer`, `Origin`, `User-Agent`, `Cookie`).
- **Unified Page Media Picker + Side Panel (`sidePanel`)**:
  - **Page** tab scans Videos, Audios, and Images on the current page with type filters, thumbnail previews, and individual or batch 1-click sends to `down2u` (`/api/download-batch`).
  - **Streams** tab (available in both the Toolbar Popup and persistent Chrome/Edge **Side Panel**) offers *Current Tab*, *Current Session*, and *Previous Sessions* scopes, live search, Pause/Resume toggle, 1-click **Analyze / Download in down2u**, direct browser download, and **anti-Command Injection CLI generators** (`yt-dlp`, `FFmpeg`, `Streamlink`, `hlsdl`, `N_m3u8DL-RE`, `Kodi`, `URL`, `Table`, and 3 custom templates with ReDoS-guarded regex).
- **Expanded Right-Click Context Menus**:
  - Quick MP4, Extract Audio (MP3), Thumbnail (JPG), Clean Subtitles (.TXT), **Download Image**, **Convert Image to PNG**, **Save Page Images**, and **Save Link to down2u Bookmarks**.
- **Dedicated Options Page (`options.html`)**: Full configuration for categories, blacklist, custom extensions/Content-Types, file naming, notifications, CLI tools, strict schema-validated JSON Export/Import, and Reset.
- **All v2.x Favorites Preserved**: Draggable floating picker on compatible video sites, In/Out player clipping with customizable shortcuts (`Alt+I` / `Alt+O` / `Alt+D`), live popup queue progress, smart toolbar badge priority, `✓ Baixado` badge, and per-site toggle.

## Privacy, Permissions & Ethical Boundaries

- **100% Local & Private**: Zero telemetry, zero accounts, zero external servers. All bridge traffic stays strictly on `http://127.0.0.1:47291` with origin-bound local pairing tokens (`X-Down2u-Token`).
- **Ephemeral RAM-Only Cookies**: Captured headers/cookies live strictly in `chrome.storage.session` (RAM) and are forwarded only to your local `down2u` desktop app (or copied CLI commands if enabled). Cookies are **never** written to `storage.local`, SQLite, backups, or logs. Incognito tabs are strictly isolated and excluded from previous sessions.
- **No DRM or Anti-Bot Bypass**: Passive EME detection only shows an informational `Possible DRM` badge. The extension never extracts DRM keys or circumvents DRM, CAPTCHAs, or Cloudflare/Turnstile challenges.
- **Why `<all_urls>` & `webRequest`?** Required strictly so the passive, non-blocking stream detector can inspect media response headers on any website you visit without blocking or altering requests. See [PRIVACY.md](../../PRIVACY.md) for full details.

## How to Install (Chromium / Edge)

1. Open `chrome://extensions` (Chrome/Brave/Opera/Vivaldi/Arc) or `edge://extensions` (Edge).
2. Enable **Developer mode**.
3. Click **Load unpacked** (*Carregar sem compactação*) and select this folder (`extension/down2u-companion`).
4. Click the **down2u Companion** icon and enter the 6-character local pairing code shown in **down2u → Settings → General**.

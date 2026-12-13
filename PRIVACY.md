# Privacy Policy — down2u & down2u Companion

**Last updated:** December 13, 2026

**down2u** (the Windows desktop application, `v3.0`) and **down2u Companion** (`v3.0`, the browser extension for Microsoft Edge, Chromium browsers, and Mozilla Firefox) are built to be 100% local and private.

## Data Collection

- **Zero personal data collected:** Neither the desktop app nor the browser extension collects, logs, sells, or transmits personal information, browsing history, analytics, crash reports, or usage telemetry to any developer or third-party server.
- **No accounts or tracking:** No sign-in, external analytics cookies, advertising SDKs, or remote scripts are used. Firefox builds explicitly declare `data_collection_permissions: ["none"]`.

## How the Browser Extension Works (`down2u Companion` v3.0)

- **Always-on Universal Network Media & Stream Detector (100% Local, Passive `webRequest`):**
  - The extension uses passive, non-blocking `webRequest` listeners (`onBeforeSendHeaders` / `onHeadersReceived`) over `<all_urls>` strictly inside your browser to identify publicly accessible adaptive stream manifests (HLS `.m3u8`, DASH `.mpd`, HDS, MSS, Vimeo `master.json`), subtitles (`.vtt`, `.srt`, `.ttml`), and direct media files so you can send them to your local `down2u` desktop app or copy sanitized CLI commands.
  - The detector never modifies, blocks, redirects, or injects external scripts into arbitrary web pages. The floating download picker (`content.js`) activates only on compatible media sites, and detection can be paused globally or silenced per domain/blacklist at any time.
- **Strictly Local & Ephemeral Cookie/Header Policy (`v3.0`):**
  - To enable downloading authenticated or hotlink-protected media that you already have access to in your own browser, the extension temporarily correlates `Referer`, `Origin`, `User-Agent`, and `Cookie` headers in volatile RAM (`chrome.storage.session` / `browser.storage.session`, ~15s `requestId` correlation cache) and forwards them **exclusively over loopback (`http://127.0.0.1:47291`)** to your own running `down2u` desktop app (or into CLI commands you explicitly copy).
  - **Zero Disk Persistence of Cookies:** `Cookie` and `Set-Cookie` headers are **NEVER** written to disk — never stored in `storage.local` ("Previous sessions" strips all cookies), never serialized into SQLite (`DownloadQueue.RequestJson`, `ScheduledDownloads`, or `DownloadHistory`), never exported in `.json` backups, and always redacted from local diagnostic logs (`DiagnosticsLogger`).
  - **Strict Incognito / Private Window Isolation:** Streams detected in incognito/private tabs are isolated strictly to private windows and are **never** saved into `storage.local` previous sessions.
  - **Full User Control (Opt-Out):** You can disable sending headers or cookies at any time in **down2u Companion → Options**.
- **Local-Only Communication:** All extension-to-app requests communicate exclusively with `http://127.0.0.1:47291` using origin-bound local pairing tokens (`X-Down2u-Token`) and custom CSRF headers (`X-Down2u-Client: extension`). Nothing is ever sent to external servers by the extension.
- **Ethical Boundaries:** The extension never extracts DRM keys or circumvents DRM (Widevine/PlayReady/FairPlay), CAPTCHAs, or anti-bot challenges (Cloudflare/Turnstile). Passive EME signals only display an informational `Possible DRM` badge.
- **Local Preference Storage:** `storage.local` stores only non-sensitive UI preferences (language, floating button position, disabled domains, shortcuts, stream detector options, blacklist, and optional cookie-free non-incognito previous session metadata).

## Local Desktop Data

- All SQLite databases (`history.db` containing downloads, queue, RSS feeds, profiles, capture presets, automations, watch folders, schedules, and bookmarks), settings, caches, and optional on-demand AI models remain strictly on your device.

## Open Source Verification

All source code for both the desktop application and browser extensions is publicly auditable under the MIT License at:
https://github.com/heart2gabs/down2u

## Contact

For privacy questions or security reports, please open an issue or private Security Advisory on the repository above.

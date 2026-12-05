# Changelog

All notable changes to **down2u** will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.1.5] - 2026-12-04

### Fixed
- **Clean Frameless Titlebar on Windows 11 Mica**:
  - Stripped `WS_SYSMENU` on `MainWindow.OnSourceInitialized` (while keeping `WS_CAPTION` and `WS_THICKFRAME`) so Windows 11 DWM no longer draws duplicate ghost native `- □ ×` icons behind the custom rounded caption buttons.
  - Disabled default WPF keyboard focus rectangles (`Focusable="False"` / `FocusVisualStyle="{x:Null}"`) on `ScrollViewer`, `UserControl`, `ListBox`, `ItemsControl`, and `MainWindow` to eliminate the dotted horizontal line at the top of the workspace.

## [1.1.4] - 2026-12-04

### Added
- **Individual Clear & Clear All Controls**:
  - Added an individual remove button (`DangerGhostButton`) to each finished, failed, or cancelled row in **Downloads** and to every row in **Home → Recent downloads** (plus right-click context menu).
  - Added a **Clear all** (`Limpar tudo`) action to the **Recent downloads** header to clear non-active entries without touching files on disk.

### Changed
- **Refined Window Caption Controls**:
  - Replaced legacy Aero caption overlays (`UseAeroCaptionButtons="False"`) with custom modern rounded pill buttons (`CornerRadius="7"`) for Minimize, Maximize/Restore (dynamic glyph & tooltip), and Close, featuring smooth 130 ms hover fade animations adapted for both Dark and Light themes.

### Fixed
- **Post-Update Invisible / Ghost Window Fix**:
  - Enforced Win32 `ShowWindow(SW_SHOW / SW_RESTORE)` and `SetForegroundWindow` in `MainWindow` so the window always appears visibly on screen and on the taskbar even when launched by a silent installer (`/SILENT`) or hidden parent process (`SW_HIDE`).
  - Released the single-instance mutex at the start of `App.OnExit`, added graceful takeover wait during update restarts, switched Inno Setup auto-update invocation to `UseShellExecute = true` with `/NORESTARTAPPLICATIONS` + `runasoriginaluser`, and passed `-WindowStyle Normal` in the portable update script.

## [1.1.3] - 2026-12-04

### Fixed
- **Instant Startup Auto-Update Check (`MainViewModel`, `AppUpdateService`)**:
  - Decoupled GitHub Releases auto-update check into an independent, fault-isolated parallel task that runs ~400 ms after window load instead of waiting 10–18 seconds behind FFmpeg SHA-256 verification and GPU encoder probing.
  - Added explicit `[AppUpdate]` diagnostic logging for release check results.

## [1.1.2] - 2026-12-04

### Fixed
- **Offline & DNS Error Detection (`ErrorClassifier`)**:
  - Properly classifies `SocketException` (`HostNotFound`, `NetworkUnreachable`, etc.), wrapped transport/timeout exceptions, and localized Windows DNS errors (such as `"Este host não é conhecido."` / `"No such host is known."`) as `NetworkFailure` instead of falling back to generic `Unknown`.
  - Eliminated duplicate lines in technical error details when `rawError` and `exception.Message` were identical.
  - Short-circuited fallback extractors in `MediaAnalysisService` on `NetworkFailure` for instant offline feedback.
  - Improved user-facing network error message across `pt-BR`, `en-US`, and `es-ES` (*"A conexão com a internet falhou. Verifique sua rede e tente novamente."*).

## [1.1.1] - 2026-12-04

### Added
- **Mozilla Firefox Companion Extension (`extension/down2u-companion-firefox`)**:
  - Full Manifest V3 Firefox port (Firefox 109+) with `browser_specific_settings.gecko` metadata, background scripts, Promise-based WebExtension messaging, and bundled icons.
  - Added `moz-extension://` origin support in `CompanionBridgeServer` while keeping all regular web page origins strictly blocked.
  - Bundled both Chromium and Firefox extensions inside release packages (`extension/`) and updated Settings → **Open extension folder** to open the parent `extension/` directory directly.

### Changed
- **Strict Compatible-Video-Site Scoping (Chromium & Firefox)**:
  - Replaced global `<all_urls>` / `https://*/*` content-script injection with 67 explicit compatible platform match patterns matching all 26 priority platforms in `PlatformRegistry` plus verified media hosts (SoundCloud, Bandcamp, Loom, TED, Imgur, Coub).
  - On mixed feeds/social platforms (X/Twitter, Reddit, Instagram `/p/`, Bluesky, Threads, Pinterest, Tumblr, Internet Archive, Imgur), the floating download button now only appears when a real playable `<video>` element is detected — staying completely invisible on homepages, text posts, and non-video sites.
  - Toolbar popup now indicates whether the active tab is a verified video site and offers an optional **Analyze anyway** trigger for generic `yt-dlp`-compatible URLs.

## [1.1.0] - 2026-12-04

### Added
- **Dynamic Version Display & GitHub Releases Self-Updater (`AppUpdateService`)**:
  - Shows the active application version dynamically in the sidebar footer and Settings.
  - Automatically checks official `heart2gabs/down2u` GitHub Releases on startup (configurable) and shows a sleek in-app prompt asking whether to update or keep the current version.
  - Verifies SHA-256 against official `CHECKSUMS.txt` before updating both Installed (Inno Setup) and Portable builds (preserving `./data/`).
- **Chromium Browser Companion Extension (`extension/down2u-companion`) + Localhost Bridge (`CompanionBridgeServer`)**:
  - Manifest V3 companion extension for Chrome, Edge, Brave, Opera, Vivaldi, and Arc with Shadow DOM floating video download button, live real resolution & audio format picker, toolbar popup, and right-click context menu.
  - Hardened loopback-only HTTP bridge (`127.0.0.1:47291`) restricted to browser extension origins + CSRF header, plus per-user `down2u://` URI protocol registration.

## [1.0.1] - 2026-12-04

### Security
- Added `PublicNetworkAddress` to block RFC 1918 private, loopback, link-local, CGNAT, multicast/reserved IPv4/IPv6 ranges, and internal domains (`.local`, `.internal`, `.localhost`, `.home.arpa`).
- Hardened `HttpClient` with `SocketsHttpHandler` (`UseProxy = false`, `UseCookies = false`, capped redirects) and DNS-resolving `ConnectCallback` to prevent SSRF and DNS rebinding.
- Hardened `ProcessRunner` to require explicit absolute executable paths, pre-validate DNS destinations for `yt-dlp`, and enforce `--ignore-config --no-plugin-dirs`.
- Restricted local FFmpeg conversions in `DownloadManager` with `-protocol_whitelist file,pipe` and enforced co-located verified `ffmpeg.exe` + `ffprobe.exe` pair checks (`Error_MissingFfmpeg`).
- Hardened `DependencyManager` to remove implicit `PATH` fallback, require recorded `.sha256` sidecars, refuse missing official SHA-256 manifests, validate official GitHub release origins, reject ambiguous/invalid checksums, and cap extracted archive binary sizes.
- Redacted full URLs (`[url redacted]`) and sensitive HTTP headers (`Authorization`, `Cookie`, `Set-Cookie`) in `DiagnosticsLogger`.
- Disabled `AutoCheckDependencyUpdates` by default for silent, zero-network startup.
- Updated `installer/build-release.ps1` to always bundle official SHA-256 verified binaries with `.sha256` integrity sidecars.

## [1.0.0] - 2026-12-03

### Added
- Native Windows 10/11 desktop application built in C# / .NET 10 LTS with WPF + MVVM (zero Electron / WebView).
- Seamless dark graphite, pastel sky blue, and soft lilac visual identity with embedded official **Geist** typography, Windows 11 DWM Mica backdrop, Dark / Light / Automatic themes, and customizable accent color.
- Modular extractor architecture supporting 26 priority platforms + 1,700+ sites via `yt-dlp`, plus dedicated public extractors for **Threads**, **Kwai**, Vimeo public player fallback, and public Bluesky/Reddit/OpenGraph fallback.
- Real-time download manager with live progress telemetry, pause/resume (`.part` + `--continue` / HTTP `Range`), cancellation without orphan processes via Windows Job Objects, concurrency control, speed limiting, retry, duplicate handling, batch links, and selectable playlists/carousels.
- Hardware-accelerated transcoding probe (NVIDIA NVENC, AMD AMF, Intel QSV) with lossless remux prioritized by default and automatic CPU fallback.
- Persistent SQLite (WAL mode) history and download queue recovery across restarts.
- Native Windows integrations: System Tray, Taskbar progress, interactive Toast notifications, optional privacy-first Clipboard monitor (off by default), Drag & Drop, keyboard shortcuts, and instant localization (`pt-BR`, `en-US`, `es-ES`).
- Self-contained Windows x64 installer (Inno Setup 6), x64 & ARM64 portable ZIP packages, and SHA-256 verified dependency updates for `yt-dlp` and `FFmpeg`.

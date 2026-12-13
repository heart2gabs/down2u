<p align="center">
  <img src="assets/app-icon-256.png" width="96" height="96" alt="down2u icon" />
</p>

<h1 align="center">down2u</h1>

<p align="center">
  <strong>Download. Capture. Convert. Transform.</strong><br/>
  A fast, native, privacy-first Windows 10/11 desktop media studio built with C# &amp; .NET 10 (WPF + MVVM).
</p>

<p align="center">
  <img src="https://img.shields.io/badge/platform-Windows%2010%20%2F%2011-0078D4?style=flat-square" alt="Platform Windows 10/11" />
  <img src="https://img.shields.io/badge/.NET-10.0%20LTS-512BD4?style=flat-square" alt=".NET 10 LTS" />
  <img src="https://img.shields.io/badge/UI-Native%20WPF%20%2B%20Mica-A7CCF7?style=flat-square" alt="Native WPF + Mica" />
  <img src="https://img.shields.io/badge/license-MIT-6EE7B7?style=flat-square" alt="MIT License" />
  <a href="https://addons.mozilla.org/en-US/firefox/addon/down2u-companion/versions/"><img src="https://img.shields.io/badge/Firefox%20Add--on-down2u%20Companion-FF7139?style=flat-square&amp;logo=firefox-browser&amp;logoColor=white" alt="Firefox Add-on: down2u Companion" /></a>
</p>

---

<p align="center">
  <img src="docs/images/home-dark.png" width="820" alt="down2u Dark Theme" />
</p>

<details>
<summary>More screenshots (Light Theme, Local Converter &amp; Settings)</summary>
<br/>
<p align="center">
  <img src="docs/images/home-light.png" width="820" alt="down2u Light Theme" /><br/><br/>
  <img src="docs/images/converter-dark.png" width="820" alt="down2u Offline Local Converter" /><br/><br/>
  <img src="docs/images/settings-dark.png" width="820" alt="down2u Settings" />
</p>
</details>

---

## Why down2u?

- **100% Native Windows App**: Built directly in **WPF (.NET 10 LTS)** with native Windows 11 **Mica** backdrop, native DWM Snap Layouts, and embedded **Geist** typography — zero Electron, zero WebView, low memory footprint.
- **100% Local & Private**: No accounts, no telemetry, no ads, no tracking, no external backend servers.
- **Public & Ethical by Design**: Works strictly with publicly accessible or authorized media. Never circumvents DRM, paywalls, or anti-bot protections.
- **Ready Out of the Box**: Release packages bundle `yt-dlp`, `FFmpeg`, and `FFprobe`, with built-in official **SHA-256 verified** self-updates.

## Key Features

- **Native Screen Capture, Instant Editor & Screen Recorder (`v2.5` — 0 MB Base Bloat)**: Lightweight, optional, 100% local screen capture & recording suite integrated into the System Tray, global hotkeys, **Tools** hub, **Converter**, **History**, and **Settings → Capture** — works instantaneously even while the main window is closed/hidden in the tray:
  - **Multi-Monitor Capture & Global Hotkeys (`Windows.Graphics.Capture` + DWM/GDI fallback)**: Capture region (`Print Screen`), fullscreen (`Ctrl+Print Screen`), active window (`Alt+Print Screen` with shadowless DWM extended bounds), repeat last region (`Shift+Print Screen`, validated against monitor layout & DPI), or delayed capture (`3s`/`5s`/`10s`) across mixed `PerMonitorV2` DPI scales, negative monitor coordinates, and HDR → SDR displays — with live hotkey conflict detection (never silently modifying Windows settings).
  - **Instant Editor, Irreversible Privacy Redaction, Floating Preview & Pin**: Floating contextual toolbar right around the selection with arrows, shapes, freehand, highlighter, text, step numbers (`1, 2, 3...`), non-destructive session crop, Undo/Redo, and **irreversible flattened raster Blur, Pixelate, and Solid Redact** (`Magick.NET-Q8`, zero surviving pixels or metadata). Includes non-focus-stealing **Floating Preview** with native **Drag-Out** (`DataFormats.FileDrop` → Discord/WhatsApp/editors) and always-on-top **Pin Screenshot** with scroll zoom & opacity.
  - **Beautiful Screenshot, Color Picker, Instant OCR & Scrolling Capture**: Built-in & custom SQLite **Beautiful Screenshot** presets (*GitHub / README*, *Documentation*, *16:9 / 1:1 / 9:16*), pixel-loupe **Color Picker** (`Ctrl+Shift+C`, `HEX`/`RGB`/`HSL`), **Instant Screen OCR** (`Ctrl+Shift+X` reusing v2.4 offline `Tesseract 5.5`), and overlap-stitched **Scrolling Capture** with Review & Crop.
  - **Native Screen Recorder (MP4 / WebM / GIF) + Zero-Dependency WASAPI Audio (`Ctrl+Shift+R`)**: Pipes BGRA frames directly to `FFmpeg` under `WindowsJobObject` (zero orphan processes) with `NVENC`/`AMF`/`QSV` GPU acceleration + automatic CPU fallback, 2-pass palette-optimized GIFs, hardware-gated `120 FPS`, synchronized **System Audio (WASAPI Loopback)** & **Microphone** across unlimited pauses, optional cursor/click highlights, low-disk-space protection, mandatory visible REC HUD excluded from capture (`WDA_EXCLUDEFROMCAPTURE`), and 1-click **Send to Converter**.
- **100% Local & Optional AI Suite (`v2.4` — 0 MB Base Bloat)**: Privacy-first offline AI tools with **zero AI models or native runtimes bundled in the base installer/portable ZIP** — downloaded strictly on demand into `%LocalAppData%\down2u\models\` (or `./data/models/` in portable mode) from official allowlisted origins with constant-time **SHA-256 verification**, serialized 1-job-at-a-time execution, CPU/GPU selector with automatic CPU fallback, and 1-click clean removal in **Settings → Components & AI** (unified alongside `gallery-dl`):
  - **Automatic Subtitles & Transcription (`Whisper.cpp`, MIT)**: Offline 16 kHz FFmpeg + `whisper-cli.exe` batch transcription (`Tiny`, `Base`, `Small`, `Medium`), auto language detection or *Translate to English*, exports `.srt`, `.vtt`, and clean `.txt`, plus optional lossless video subtitle embedding — accessible in **Tools**, Home **Quick access** (*Subtitles (AI)*), and **Converter**.
  - **Background Removal (`ONNX Runtime DirectML/CPU` + `U²-Netp` / `BiRefNet Lite FP16`)**: Permissive open-license models (`Apache-2.0` / `MIT`, zero `CC-BY-NC` weights) running on NVIDIA/AMD/Intel DirectML GPUs with automatic CPU fallback, transparent PNG/WebP output, batch processing, and **Before / After** checkerboard transparency preview.
  - **Image OCR (`Tesseract 5.5` + `tessdata_fast`, Apache-2.0)**: Multi-language offline text extraction (`por`, `eng`, `spa`, `fra`, `deu`, `ita`) with editable preview, 1-click copy, and `.txt` export.
  - **Image Upscale (`Real-ESRGAN ncnn-vulkan`, BSD-3-Clause / MIT)**: Offline **2×** & **4×** upscaling (general photo & illustration/anime models) with output resolution safety guard (`16,384 px` / `128 MP`), Vulkan availability check, VRAM tile-size fallback, and Before/After comparison.
  - **Audio Noise Reduction (`DeepFilterNet3`, MIT / Apache-2.0)**: Standalone native Rust binary (zero Python, approved via v2.4 technical spike) cleaning voice/podcast noise at 48 kHz while preserving the original file, with Before/After audio playback preview.
- **32 Priority Platforms + RSS Podcasts & 1,700+ Sites (Video, Audio & Image Galleries)**: Powered by `yt-dlp`, hardened **`RssPodcastExtractor`** (RSS 2.0 & Atom 1.0), on-demand SHA-256 verified **`gallery-dl`**, `DirectImageExtractor`, plus dedicated public modular extractors for **Threads**, **Kwai**, Vimeo public embed fallback, and Bluesky/Reddit/OpenGraph fallback — now including **SoundCloud**, **Bandcamp**, **Mixcloud**, **Pixiv**, **Flickr**, and **DeviantArt**. See [docs/PLATFORM_COMPATIBILITY.md](docs/PLATFORM_COMPATIBILITY.md) for live-verified details.
- **Universal Video Converter, Custom Profiles, Size Estimator & Enhanced HLS `.m3u8` (`v2.3`)**: Free-form video conversion across **`MP4`, `MKV`, `MOV`, `AVI`, `WebM`, `M4V`, `TS`, `WMV`, and `GIF`** with codec (`Auto`/`H.264`/`H.265`/`VP9`/`AV1`), CRF/CQ quality, resolution/FPS, audio codec, and GPU-with-CPU-fallback controls; live approximate **output size estimation** before converting; 1-click **Custom Profiles** (stored in SQLite `MediaProfiles` and optionally included in versioned JSON settings backups) across both **Home** and **Converter**; and enhanced **HLS (`.m3u8` → MP4)** support with `HLS (.m3u8)` badge, concurrent fragment downloads (`--concurrent-fragments 4`, `--fragment-retries 8`), optional validated **Source page (`Referer`)** for public non-DRM streams, and transparent DRM detection.
- **Offline Media Tools Hub & Native Media Viewer (`v2.3`)**: Single searchable, categorized **Tools** (`Ctrl+T`) hub with zero new heavy dependencies — **Batch Frame Extractor** (every N sec / FPS / In-Out → `PNG`/`JPG`/`WebP`), **Animated GIF / WebP Maker** from image sequences (`Magick.NET`), **Visual Metadata & Privacy Editor** (audio tags + cover art via `TagLibSharp`, lossless video tags via `FFmpeg -c copy`, image EXIF/IPTC/XMP inspector + 1-click batch privacy strip), **Batch Renamer** (dynamic tokens, safe timeout-protected Regex, live Before→After preview with collision detection, 2-phase atomic rename + Undo), **Duplicate Finder** (3-stage SHA-256 exact duplicates + 64-bit `dHash` visually similar images, safe Recycle Bin removal only), a **100% Native WPF Media Viewer** (`Space` lightbox for images/video/audio), and expanded opt-in Windows Explorer shortcuts (**Convert** & **Compress with down2u**).
- **Dedicated Audio, Albums & Podcasts (`v2.2`)**: 10 audio formats (`MP3`, `M4A`, `AAC`, `WAV`, `FLAC`, `OGG`, `Opus`, `AIFF`, `WMA`, `ALAC`), explicit **"Original (no re-encoding)"** preservation with discreet false-lossless warnings, collapsible **Bitrate/VBR, Channels & Sample Rate** controls, configurable **EBU R128 loudness normalization** (`-14` / `-16` / `-23 LUFS`) in both Converter and optional post-download audio processing, structured offline tags & cover art via **`TagLibSharp`** (ID3v2/Vorbis/FLAC/MP4-ALAC/WAV/AIFF/WMA), automatic album sequencing (`01 - Title`, `{album}` subfolder, `Track`/`TrackCount`), ethical public `.lrc`/`.txt` lyrics, **pre-download audio preview**, **visual waveform with In/Out trim** in the Converter, and local SQLite **RSS Podcast subscriptions** (zero automatic background traffic by default).
- **Universal Image & Gallery Downloads (`v2.1`)**: Discreet `Auto | Video | Audio | Image` mode selector on Home, virtualized **Thumbnail Grid / List** gallery viewer (with resolution, format badges, search, skip duplicates, and pagination), mixed photo/GIF/video carousel support, post-download image format conversion (`Original`, `JPG`, `PNG`, `WebP`, `AVIF`) & EXIF control, safe `Author / Album / Date` subfolders (`{album}` token), optional **Export gallery as `.zip`**, and one-click optional `gallery-dl` install banner.
- **Quick Compatible Mode (MP4)**: One-click `H.264 + AAC` MP4 output optimized for immediate playback and video editors.
- **Full Format, Audio Track & Quality Control**: `240p` up to `8K` (preserving original FPS with zero artificial upscaling), `MP4`, `MKV`, `WebM`, `MOV`, `AVI`, codecs `H.264`, `H.265`, `AV1`, `VP9`, all 10 audio formats with **Audio Track / Language selector** (anti auto-dubbing) and optional **embedded cover art**.
- **Lossless Remux & Verified GPU Acceleration**: Prioritizes direct stream copy / lossless remux; when transcoding is needed, live-probes and uses **NVIDIA NVENC**, **AMD AMF**, or **Intel QSV** with automatic CPU fallback.
- **Resilient Download Manager**: Real-time progress telemetry, expanded batch links (quality/format, custom folder, skip duplicates), searchable playlists/carousels with optional playlist subfolders & `{playlist}`/`{index}` tokens, quick speed-limit selector, **Retry all failed**, **Move to top of queue**, one-click **`yt-dlp` auto-recovery**, pause & resume (`.part` + `--continue` / HTTP `Range`), clean cancellation via Windows Job Objects (zero orphan processes), duplicate policies, and automatic SQLite queue recovery on restart.
- **Unified SQLite History & JSON/CSV/TXT Export**: Tracks both downloads and local conversions with category filters (`All | Video | Audio | Image | Conversions`), instant search, platform & format filters, sorting, multi-selection with batch actions & **multi-file Drag-Out**, **Clean missing files**, **Export to `.csv`, `.json`, or `.txt` URL list**, native File Explorer reveal (`SHOpenFolderAndSelectItems`), and one-click re-download.
- **Clip / Trim & Chapters**: Pick exact start/end timestamps (`HH:MM:SS`) or click detected video chapters to download only the exact segment via `yt-dlp --download-sections` + keyframe-accurate FFmpeg cuts without downloading the entire video.
- **Native Drag-Out & Clipboard File Copy (`Ctrl+C`)**: Drag single or multiple completed files — or press `Ctrl+C` (`Clipboard.SetFileDropList`) — from **Downloads**, **Recent downloads**, **History**, or **Converter** straight into Premiere Pro, DaVinci Resolve, After Effects, CapCut, Discord, WhatsApp, or File Explorer.
- **Thumbnail-Only, Subtitles-Only & Unified Media Inspector**: Save full-resolution thumbnails (`JPG`/`PNG`) or clean subtitles (`.srt`, `.vtt`, or timestamp-free `.txt`) in one click, and inspect technical media specs via the built-in **Media details** modal — using `FFprobe` for video/audio (resolution, FPS, CFR/VFR, codecs, bitrate, SDR/HDR) and offline `Magick.NET` for images (dimensions, format, bit depth, color space, alpha channel, animation frames, EXIF presence).
- **Offline Local Video, Audio & Image Converter (`FFmpeg` + `Magick.NET`)**: Drop local video, audio, or image files onto the window, jump straight in from the Home **Quick access** bar (*Convert · Compress · Resize*), send completed downloads with one click (**Send to Converter**), or use the opt-in **Windows Explorer context menu** (*Convert with down2u*) to:
  - **Images (100% Offline via `Magick.NET-Q8`)**: Batch **Convert** (`JPG`, `PNG`, `WebP`, `AVIF`, `HEIC`, `BMP`, `TIFF`, `ICO`, `GIF`), **Compress** by quality or target KB/MB, **Resize** by fit/width/height/percentage (with *Do not upscale smaller images*), and optionally strip EXIF/IPTC/XMP metadata — preserving originals with atomic writes and image-bomb safety limits
  - **Video & Audio (100% Offline via `FFmpeg`)**: Compress for Discord (`< 10 MB`), WhatsApp (`< 25 MB`), or custom MB targets; **Lossless Trim** or combine **Trim In/Out** with any preset using a native offline WPF mini-preview, **visual audio waveform** (`WaveformControl`), & clean **PNG/JPG frame capture**; **Prepare for Editors (`HDR → SDR BT.709 + CFR`)**, **Normalize Audio (`-14` / `-16` / `-23 LUFS`)**, **Resize (`1080p`/`720p`/`480p`)**, **Join/Concatenate clips**, remux lossless to `.mp4`, extract audio (Original stream-copy or 10 formats with VBR/channels/sample rate), strip audio (mute), or convert to animated GIF / WebP.
- **SQLite Duplicate Detection, Folder Shortcuts & Maintenance**: Automatically flags links already present in SQLite history (*Open file* / *Download again* / *Skip duplicates in playlists & batch*), quick recent/favorite output folders, drive free-space indicator, 1-click local cache cleanup, **Export/Import `.json` settings**, and optional post-queue actions (*Open folder*, *Sleep PC*, *Shut down PC* with a cancellable 30-second countdown modal).
- **Native Windows 11 Polish**: Dark / Light / System themes, customizable accent colors, Windows 11 **Snap Layouts** on the custom rounded Maximize button (`HTMAXBUTTON`), System Tray, Taskbar progress, Toast notifications, optional privacy-first clipboard monitor, keyboard shortcuts (`Ctrl+V`, `Ctrl+N`, `Ctrl+J`, `Ctrl+H`, `Ctrl+K`, `Ctrl+T`, `Ctrl+F`, `Ctrl+,`, `Space`), and live localization (`pt-BR`, `en-US`, `es-ES`).
- **Built-In GitHub Self-Updater & `winget` Support**: SHA-256 verified updates for Installed & Portable builds, plus official `winget` manifests (`winget install heart2gabs.down2u`).
- **Browser Companion Extension v2.0 (Chromium, Edge & Firefox)**: Included Manifest V3 extensions for **Chrome, Edge, Brave, Opera, Vivaldi, Arc** (`extension/down2u-companion`) and [**Mozilla Firefox**](https://addons.mozilla.org/en-US/firefox/addon/down2u-companion/versions/) (`extension/down2u-companion-firefox`) — activates **strictly on compatible video sites** with In/Out player clipping, live popup queue progress & toolbar badge, customizable shortcuts (`Alt+I`/`Alt+O`/`Alt+D`), `"✓ Baixado"` history badge, thumbnail/subtitle-only extras, draggable floating button with per-site disable, and smart playlist/carousel detection — all with minimal store permissions and zero telemetry.

---

## Project Structure

```text
.
├── .github/                  # GitHub Actions CI & Release workflows, Issue/PR templates
├── assets/                   # Brand icons (app.ico, 256px/512px PNG, frameless logo mark)
├── docs/                     # Architecture, Platform Matrix, Third-Party Licenses & screenshots
├── extension/
│   ├── down2u-companion/          # Manifest V3 Chromium extension (Chrome, Edge, Brave, Opera, Vivaldi)
│   └── down2u-companion-firefox/  # Manifest V3 Mozilla Firefox extension (Firefox 140+)
├── installer/                # Release build script, Inno Setup script (down2u.iss) & icon generator
├── src/
│   ├── UniversalVideoDownloader.Core/            # Domain models, validation, format selection, error classifier
│   ├── UniversalVideoDownloader.Infrastructure/  # Modular extractors, DownloadManager, SQLite, AppUpdateService, CompanionBridge
│   └── UniversalVideoDownloader.App/             # Native WPF shell, themes, Geist font, localization, ViewModels & Views
├── tests/
│   └── UniversalVideoDownloader.Tests/           # Unit, SQLite, security, updater, companion bridge & live E2E FFprobe tests
└── UniversalVideoDownloader.slnx
```

---

## Browser Companion Extension (Chromium & Firefox)

- **Mozilla Firefox (140+) / Zen / Floorp / LibreWolf**: install directly from **[Firefox Add-ons (AMO)](https://addons.mozilla.org/en-US/firefox/addon/down2u-companion/versions/)** — or load `extension/down2u-companion-firefox/manifest.json` locally via `about:debugging#/runtime/this-firefox` → **Load Temporary Add-on…**. See [extension/down2u-companion-firefox/README.md](extension/down2u-companion-firefox/README.md).
- **Chrome / Edge / Brave / Opera / Vivaldi / Arc**: inside **down2u → Settings → General**, click **Open extension folder** and load `extension/down2u-companion/` in `chrome://extensions` (or `edge://extensions`) with **Developer mode → Load unpacked**. See [extension/down2u-companion/README.md](extension/down2u-companion/README.md).

The floating download button only activates on compatible video platforms (26+ video sites plus major verified media hosts) and never injects into unrelated web pages.

---

## Quick Install (Windows)

```powershell
# Install via Windows Package Manager (winget)
winget install heart2gabs.down2u
```

Or download the latest Windows Setup (`.exe`) or Portable `.zip` (x64 / ARM64) directly from [GitHub Releases](https://github.com/heart2gabs/down2u/releases).

---

## Building from Source

### Prerequisites
- Windows 10 (2004+) or Windows 11
- [.NET 10 SDK (LTS)](https://dotnet.microsoft.com/download/dotnet/10.0)
- *(Optional, for building the Windows `.exe` installer)* [Inno Setup 6](https://jrsoftware.org/isinfo.php)

### Build, Test & Run

```powershell
# 1. Restore and build the entire solution
dotnet build UniversalVideoDownloader.slnx -c Release

# 2. Run fast offline unit & infrastructure tests
dotnet test UniversalVideoDownloader.slnx -c Release --filter "Category!=LiveE2E"

# 3. Run the complete test suite (includes live YouTube + FFprobe E2E verification)
dotnet test UniversalVideoDownloader.slnx -c Release

# 4. Run the application
dotnet run --project src/UniversalVideoDownloader.App/UniversalVideoDownloader.App.csproj
```

### Packaging Installer & Portable Releases (x64 & ARM64)

The portable build script [installer/build-release.ps1](installer/build-release.ps1) automates self-contained .NET 10 publishing, SHA-256 verified bundling of `yt-dlp` / `FFmpeg` / `FFprobe`, portable ZIP generation (`win-x64` & `win-arm64`), and Inno Setup installer compilation (`dist/down2u-Setup-<version>-win-x64.exe`):

```powershell
powershell -ExecutionPolicy Bypass -File .\installer\build-release.ps1
```

To regenerate the vector app icons (`app.ico`, `logo.png`, `logo-mark.png`):

```powershell
powershell -ExecutionPolicy Bypass -File .\installer\generate-icon.ps1
```

---

## Documentation & Community

- [Architecture Overview](docs/ARCHITECTURE.md)
- [Platform Compatibility Matrix](docs/PLATFORM_COMPATIBILITY.md)
- [Third-Party Licenses](docs/THIRD_PARTY_LICENSES.md)
- [Contributing Guide](CONTRIBUTING.md)
- [Security Policy](SECURITY.md)
- [Changelog](CHANGELOG.md)
- [Code of Conduct](CODE_OF_CONDUCT.md)

## License

Released under the [MIT License](LICENSE). Bundled/optional third-party binaries (`yt-dlp`, `FFmpeg`/`FFprobe`, on-demand `gallery-dl`, and on-demand local AI runtimes/models: `Whisper.cpp`, `ONNX Runtime DirectML`, `U²-Netp`, `BiRefNet Lite`, `Tesseract 5.5`, `Real-ESRGAN`, `DeepFilterNet3`), media libraries (`Magick.NET-Q8`, dynamically linked `TagLibSharp`, `Microsoft.ML.OnnxRuntime.Managed`), and embedded fonts (`Geist`) retain their respective open-source licenses; see [docs/THIRD_PARTY_LICENSES.md](docs/THIRD_PARTY_LICENSES.md).

---

<p align="center">
  <sub>Built by <strong>heart2gabs</strong> with the assistance of <strong>Antigravity</strong> (Google DeepMind).</sub>
</p>

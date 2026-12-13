# Changelog

All notable changes to **down2u** will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [2.4.0] - 2026-12-12

### Added — Optional Components & Local AI Manager (Pillar 1 — 0 MB Base Bloat)
- **`OptionalComponentManager`, `SqliteOptionalComponentRepository` & `AiExecutionGate` (`Infrastructure/AI/`, `SqliteRepositories`, `AppPaths`, `AppSettings`, `SettingsService`)**: Added an on-demand component & model manager storing modules in `%LocalAppData%\down2u\models\` (or `./data/models/` in portable mode) with **0 MB of AI weights or native AI runtimes bundled in the base installer or portable ZIP**. Enforces a strict HTTPS official origin allowlist (`github.com`, `huggingface.co`, `raw.githubusercontent.com`, `api.nuget.org`, `codeberg.org`), pinned real **SHA-256 hashes verified in constant time (`CryptographicOperations.FixedTimeEquals`)**, zip-slip/zip-bomb extraction limits, idempotent SQLite `InstalledComponents` catalog persistence, disk usage calculation, single-job concurrency serialization (`AiExecutionGate`), strict permissive open-license enforcement (zero `CC-BY-NC` weights), and 1-click complete removal.
- **Unified `Settings → Components & AI` Panel (`SettingsView`, `SettingsViewModel`)**: Added a dedicated 4th Settings tab listing `gallery-dl` alongside all optional local AI runtimes, models, and OCR language packs with status (*Not installed / Installed / Update available*), disk space occupied, clickable open-source license badges, hardware requirements, global **CPU / GPU** execution preference (`AiExecutionPreference`), default Whisper & background removal preferences, live download progress with cancel, and *Install / Update / Remove* controls.

### Added — Offline Automatic Subtitles & Transcription via `Whisper.cpp` (Pillar 2)
- **`LocalTranscriptionService` (`ILocalTranscriptionService`)**: Full offline speech-to-text pipeline converting video or audio to temporary 16 kHz mono PCM WAV via hardened local `FFmpeg` (`-protocol_whitelist file,pipe`), running verified `whisper-cli.exe` (`ggml-org/whisper.cpp` `b5907`, MIT) under `WindowsJobObject` with real-time progress parsing and automatic CPU (`-ng`) fallback on GPU/VRAM failure, exporting **`.srt`**, **`.vtt`**, and clean **`.txt`** (via `SubtitleCleaner`), optionally muxing soft subtitles losslessly into MP4/MKV (`-c copy`), and cleaning up all temporary files in `finally`.
- **UI Integration (`ToolsView`, `AiTranscriptionViewModel`, `HomeView`, `ConverterView`)**: Added **Generate Subtitles (AI)** in the **Tools** hub (with batch queue, model selector `Tiny`/`Base`/`Small`/`Medium`, language selector + *Translate to English*, inline 1-click model installation, editable transcript preview, and copy/open actions), added **Subtitles (AI)** to the Home **Quick access** bar, and added **Generate subtitles (Local AI)...** to the Converter item context menu.

### Added — Local Computer Vision: Background Removal, OCR & Upscale (Pillar 3)
- **Background Removal (`LocalBackgroundRemovalService`, `AiBackgroundRemovalViewModel`)**: Loads on-demand SHA-256-verified `onnxruntime.dll` (DirectML GPU + automatic CPU fallback) dynamically via `NativeLibrary.SetDllImportResolver` using only pure-IL `Microsoft.ML.OnnxRuntime.Managed` (~250 KB, zero native DLLs in base app), supporting permissive **`U²-Netp`** (`Apache-2.0`, ~4.4 MB) and **`BiRefNet Lite FP16`** (`MIT`, ~109 MB), batch processing, transparent **PNG / WebP** output, and a native WPF **Before / After** checkerboard transparency comparison preview.
- **Image OCR (`LocalOcrService`, `AiOcrViewModel`)**: Runs on-demand SHA-256-verified **`Tesseract 5.5` + `Leptonica 1.87`** (`Apache-2.0`) via `ProcessRunner` + `WindowsJobObject` with on-demand `tessdata_fast` language packs (`por`, `eng`, `spa`, `fra`, `deu`, `ita`), automatic `Magick.NET` temp PNG bridge for HEIC/AVIF/ICO inputs, editable text output, word/character metrics, 1-click copy, and `.txt` export.
- **Image Upscale (`LocalImageUpscaleService`, `AiUpscaleViewModel`)**: Integrates on-demand SHA-256-verified **`Real-ESRGAN` (`realesrgan-ncnn-vulkan` v0.2.5.0, BSD-3-Clause / MIT)** for **2×** and **4×** upscaling (*General / Photography* and *Illustration / Anime* models), with live projected output resolution preview, `16,384 px` / `128 MP` safety ceiling, Vulkan runtime check, automatic reduced tile-size (`-t 128` → `-t 64`) VRAM fallback, and Before/After comparison.

### Added — AI Audio Technical Spike & Noise Reduction (Pillar 4)
- **Technical Spike Validation (Go / No-Go)**:
  - **`DeepFilterNet3` (`Rikorose/DeepFilterNet` v0.5.6) — Approved (GO)**: Verified standalone native Windows Rust binary (25.7 MB, `MIT / Apache-2.0`, zero Python, embedded DeepFilterNet3 weights, deterministic SHA-256).
  - **`Demucs` — Deferred (NO-GO for v2.4)**: Official upstream requires Python + PyTorch (~2 GB+); native C++ ports ship no Windows binaries; community ONNX exports lack declared license metadata (`NOASSERTION`) and official provenance.
- **Offline Audio Noise Reduction (`LocalAudioEnhanceService`, `AiAudioEnhanceViewModel`)**: 48 kHz FFmpeg + `deep-filter.exe` voice/podcast denoising preserving the original file, with adjustable attenuation limit (12–100 dB), post-filter toggle (`--pf`), output format selector (`WAV`/`FLAC`/`MP3`/`M4A`/`Opus`), and built-in **Before / After** audio playback preview.

### Localization, Tests, Documentation & Packaging (Pillar 5)
- **Complete 3-Language Localization**: Translated 100% of new v2.4 strings across `Strings.pt-BR.xaml`, `Strings.en-US.xaml`, and `Strings.es-ES.xaml` with verified **848/848** exact key parity, zero duplicates, and zero missing referenced keys.
- **Expanded Automated Test Suite (`V24IntelligenceTests`, 261/261 tests passing)**: Added comprehensive tests covering official catalog URL/SHA-256/open-license audits (blocking `CC-BY-NC`), offline `OptionalComponentManager` install/SHA-256 tamper refusal/untrusted origin refusal/cancellation/disk accounting/1-click removal, SQLite `InstalledComponents` CRUD, v2.4 `AppSettings` normalization, Whisper/ONNX/Tesseract/Real-ESRGAN/DeepFilterNet argument builders, progress parsers, dimension & VRAM guards, `AiExecutionGate` serialization, **zero-base-bloat verification**, 3-language localization parity, and opt-in `[Trait("Category", "AiE2E")]` checks alongside 100% non-regression of all v2.0.x–v2.3 tests.
- **Documentation & Version Bump (`2.4.0`)**: Updated `docs/THIRD_PARTY_LICENSES.md`, `docs/ARCHITECTURE.md`, `docs/ROADMAP_2.4.md`, `README.md`, `CHANGELOG.md`, `Directory.Build.props`, `installer/build-release.ps1`, and `installer/down2u.iss`.

## [2.3.0] - 2026-12-12

### Added — Universal Video Converter, Profiles, Size Estimator & Enhanced HLS (Pillar 1)
- **Universal Free Video Conversion Mode (`LocalMediaConverterService`, `ConverterView`)**: Added `LocalConversionPreset.CustomVideo` supporting **`MP4`**, **`MKV`**, **`MOV`**, **`AVI`**, **`WebM`**, **`M4V`**, **`TS`**, **`WMV`**, and **`GIF`** with selectable video codec (`Auto`, `H.264`, `H.265`, `VP9`, `AV1`), CRF/CQ quality presets, optional max resolution & FPS, audio codec (`Auto`, `Copy`, `AAC`, `Opus`, `MP3`, `FLAC`, `None`), and verified GPU encoding with automatic CPU fallback.
- **Approximate Output Size Estimation (`LocalMediaConverterService`, `LocalImageProcessingService`, `ConverterView`)**: Displays a live approximate estimated output size (`~MB`/`~KB`) before starting video, audio, or image conversions based on duration, target size, bitrate, CRF/codec scaling, dimensions, and trim range.
- **Custom Profiles & Versioned Settings Backup (`SqliteMediaProfileRepository`, `ProfileService`, `SettingsService`, `HomeView`, `ConverterView`, `SettingsView`)**: Added idempotent SQLite `MediaProfiles` table (`Download` & `Converter` scopes) allowing users to save, update, apply in 1 click, and delete custom conversion/download profiles, plus optional inclusion of profiles in versioned JSON settings backups (`SchemaVersion = 2`, 100% backward compatible with `v2.0.5` flat backups).
- **Enhanced HLS (`.m3u8` → MP4) Pipeline & Validated Referer (`HlsStreamHelper`, `UrlValidator`, `YtDlpExtractor`, `YtDlpArgumentBuilder`, `DownloadManager`, `ProcessRunner`, `DiagnosticsLogger`, `ErrorClassifier`, `HomeView`)**: Detects HLS playlists with query strings/tokens and `Content-Type` (`application/vnd.apple.mpegurl` / `application/x-mpegurl`), shows an `HLS (.m3u8)` badge, optimizes fragment downloads (`--concurrent-fragments 4`, `--fragment-retries 8`) with MP4 remux/transcode verification, adds a discreet collapsible **"Source page (Referer)"** section on `.m3u8` URLs or `403`/`AccessRestricted` errors validated via `UrlValidator.ValidateReferer` (strict public HTTP/HTTPS, no credentials, no CRLF, DNS SSRF pre-check in `ProcessRunner`, redacted in `DiagnosticsLogger`), and transparently detects Widevine/FairPlay/PlayReady/SAMPLE-AES DRM without ever bypassing DRM.

### Added — Unified Offline Media Tools Hub (Pillar 2)
- **Single Sidebar `Tools` Hub (`MainWindow`, `ToolsView`, `ToolsViewModel`)**: Added a single new sidebar entry **Tools** (`Ctrl+T`) below **Converter** featuring instant search, category filters (*All*, *Video*, *Audio*, *Image*, *Organization*), direct shortcut routing to Converter presets without duplication, and zero new heavy dependencies.
- **Batch Frame Extractor (`LocalMediaConverterService.ExtractFramesBatchAsync`)**: Extracts frames by time interval (every N seconds), fixed FPS, or In/Out time range into a dedicated subfolder (`PNG`, `JPG`, or `WebP`) with a safety frame cap (`1..1000`) and real progress reporting.
- **Animated GIF / WebP Maker (`LocalImageProcessingService.CreateAnimationFromImagesAsync`)**: Creates animated GIF or WebP files from a reorderable sequence of local images with configurable FPS, max width, loop count, and Floyd-Steinberg palette optimization via `Magick.NET`.
- **Visual Metadata & Privacy Editor (`MetadataEditorViewModel`, `AudioMetadataService.UpdateTags`, `VideoMetadataService`, `LocalImageProcessingService`)**: Inspect and edit audio tags & embedded cover art (`TagLibSharp`), update video container metadata losslessly (`FFmpeg -c copy -metadata`, preserving originals by default), and inspect EXIF/IPTC/XMP image tags with sensitive GPS/camera highlighting + 1-click batch privacy stripping (opt-in overwrite requires explicit confirmation).
- **Batch Renamer (`BatchRenameEngine`, `BatchRenameService`, `BatchRenameViewModel`)**: Dynamic tokens (`{name}`, `{ext}`, `{index}`, `{date}`, `{width}x{height}`, `{artist}`, `{album}`), prefix/suffix, literal or timeout-protected Regex (250 ms anti-ReDoS guard) find/replace, case transformations, `FilenameSanitizer` enforcement, live Before → After preview with collision blocking, collision-free two-phase atomic moves (supporting chained/cyclic renames), and **Undo last batch**.
- **Duplicate Finder (`DuplicateFinderService`, `DuplicateFinderViewModel`, `WindowsRecycleBinService`)**: Scans folders with progress and cancellation in two modes — **Exact duplicates** (size pre-filter → 64 KB head+tail partial hash → full streaming SHA-256, zero false positives) and **Similar images** (64-bit perceptual `dHash` via `Magick.NET` with configurable similarity slider and side-by-side preview) — with assisted selection (*Keep newest*, *Keep highest resolution*) and safe removal **strictly to the Windows Recycle Bin** (`SHFileOperationW` `FO_DELETE | FOF_ALLOWUNDO`) after explicit confirmation.

### Added — Native Media Viewer & Expanded Explorer Context Menu (Pillar 3)
- **100% Native WPF Integrated Media Viewer (`MediaViewerOverlay`, `MediaViewerViewModel`)**: Zero-WebView lightbox accessible via quick preview button or `Space` in **Downloads**, **History**, **Converter**, and **Duplicate Finder** — image zoom/fit/prev-next navigation, native `MediaElement` video/audio player (play/pause, seek bar, volume/mute), and quick actions (*Open in Explorer*, *Copy file*, *Send to Converter*, *Media details*).
- **Expanded Opt-In HKCU Explorer Context Menu (`WindowsStartupService`, `LaunchArgumentsParser`, `App`, `down2u.iss`)**: Added **Compress with down2u** (`--compress "<path>"`) alongside **Convert with down2u** (`--convert "<path>"`) over per-user `HKCU` registry keys and Named Pipe single-instance IPC, with complete uninstall cleanup in `installer/down2u.iss`.

### Localization, Tests, Documentation & Packaging (Pillar 4)
- **Complete 3-Language Localization**: Translated 100% of new v2.3 strings across `Strings.pt-BR.xaml`, `Strings.en-US.xaml`, and `Strings.es-ES.xaml` with verified **701/701** exact key parity, zero duplicates, and zero missing referenced keys.
- **Expanded Automated Test Suite (`V23MediaToolsTests`, 225/225 tests passing)**: Added comprehensive unit and real FFmpeg/Magick.NET/TagLibSharp/SQLite integration tests covering Universal Video Converter (`MP4`/`MKV`/`MOV`/`AVI`/`WebM`/`M4V`/`TS`/`WMV`/`GIF`, codecs, CRF, NVENC/CPU fallback), video & image size estimation, `MediaProfiles` CRUD + versioned JSON backup + v2.0.5 backward compatibility, HLS `.m3u8` detection + `Referer` SSRF/CRLF security + DRM/redaction, batch frame extraction, image sequence GIF/WebP animation, audio/video/EXIF metadata editing & stripping, `BatchRenameService` tokens/regex/collision/atomic swap/undo, `DuplicateFinderService` SHA-256 + `dHash`, and `--compress` CLI/IPC roundtrip alongside 100% non-regression of all v2.0.x–v2.2 tests.
- **Documentation & Version Bump (`2.3.0`)**: Updated `docs/ARCHITECTURE.md`, `docs/PLATFORM_COMPATIBILITY.md`, `README.md`, `CHANGELOG.md`, `docs/ROADMAP_2.3.md`, `Directory.Build.props`, `installer/build-release.ps1`, and `installer/down2u.iss`.

## [2.2.0] - 2026-12-12

### Added — Dedicated Audio Sources & RSS Podcasts (Pillar 1)
- **32 Priority Platforms (`PlatformRegistry`)**: Promoted **SoundCloud**, **Bandcamp**, and **Mixcloud** to the priority registry alongside YouTube Music and Internet Archive, with honest DRM/paywall boundaries documented in `docs/PLATFORM_COMPATIBILITY.md`.
- **Hardened RSS 2.0 & Atom 1.0 Podcast Extractor (`RssPodcastExtractor`)**: Added Priority 8 extractor detecting podcast feeds by extension (`.rss`, `.xml`, `.atom`), known feed hosts, or HTTP `HEAD` `Content-Type` (`application/rss+xml`, `application/atom+xml`) using strict XXE/DTD protection (`DtdProcessing.Prohibit`, `XmlResolver = null`, 10 MB document cap) and SSRF validation (`UrlValidator.Validate`) on every `<enclosure>` and artwork URL.
- **Local Podcast Subscriptions (`RssSubscriptionService`, `SqliteRssRepository`, `HomeView`)**: Added idempotent SQLite `RssFeeds` and `RssEpisodes` tables (`FOREIGN KEY ... ON DELETE CASCADE`, `UNIQUE(FeedId, Guid)`), a collapsible **Podcasts** panel on Home to follow/unfollow feeds, check new episodes on demand (or via an optional configurable interval disabled by default — `RssAutoCheckIntervalMinutes = 0` for zero background network traffic), and track downloaded episodes automatically.

### Added — Original Audio Preservation, 10 Formats, Fine Codec Params & Configurable LUFS (Pillar 2)
- **10 Audio Formats (`DomainEnums`, `FormatSelectionEngine`, `YtDlpArgumentBuilder`, `LocalMediaConverterService`)**: Expanded `AudioFormat` with **`AIFF`**, **`WMA`**, and **`ALAC`** (`MP3`, `M4A`, `AAC`, `WAV`, `FLAC`, `OGG`, `Opus`, `AIFF`, `WMA`, `ALAC`) across both download and local conversion pipelines (with local FFmpeg lossless post-transcode for `AIFF`/`WMA` and Explorer/drag-drop support for `.aiff`/`.aif`/`.alac`).
- **Explicit "Original (no re-encoding)" Mode & False-Lossless Guard (`FormatSelectionEngine`, `HomeView`, `ConverterView`)**: Preserves the original audio stream (`--audio-format best` / `-c:a copy`) by default (`AudioPreserveOriginalQuality = true`) without lossy re-encoding, and displays a discreet transparency warning whenever a lossless target (`FLAC`/`WAV`/`ALAC`/`AIFF`) is chosen from a lossy source (e.g., Opus/AAC).
- **Advanced Codec Parameters & Configurable EBU R128 Loudness (`AppSettings`, `SettingsView`, `HomeView`, `ConverterView`, `DownloadManager`)**: Added collapsible **Bitrate / VBR**, **Channels** (*Original / Stereo / Mono*), and **Sample Rate** (*Original / 44.1 kHz / 48 kHz*) controls, expanded `NormalizeAudioLufs` to support **`-14 LUFS`** (Streaming/YouTube), **`-16 LUFS`** (Podcasts), and **`-23 LUFS`** (Broadcast EBU R128), and added optional post-download loudness normalization in `AudioOnly` mode.

### Added — Structured Audio Metadata, Album Organization & Public Lyrics (Pillar 3)
- **Offline `TagLibSharp` Metadata Service (`AudioMetadataService`, `MainWindow`)**: Integrated dynamically linked **`TagLibSharp` v2.3.0** (`LGPL-2.1-only`) to read and write ID3v2 / Vorbis / FLAC / MP4-ALAC / WAV / AIFF / WMA tags (**Title**, **Artist**, **Album**, **Year**, **Track/TrackCount**, **Genre**, **Comment**) and embedded cover art (with WebP/AVIF → JPEG normalization via `Magick.NET` and safe capability handling on WAV), including ALAC files and direct-HTTP RSS podcast episodes, plus audio tag inspection in the **Media details** modal.
- **Album Detection & Public Lyrics Export (`YtDlpExtractor`, `HomeViewModel`, `DownloadManager`, `SubtitleCleaner`)**: Automatically detects album collections (Bandcamp, SoundCloud sets, YouTube Music albums) to organize tracks sequentially (`01 - Title`, `{album}` subfolder, `Track`/`TrackCount` tags) and optionally saves publicly available lyrics/timed captions as synchronized **`.lrc`** (`SubtitleCleaner.ConvertToLrc`) or clean **`.txt`** sidecars without third-party scraping.

### Added — Visual Audio Waveform & Pre-Download Audio Preview (Pillar 4)
- **Streaming O(1) Waveform Extractor & Native WPF Control (`AudioWaveformService`, `WaveformControl`, `ConverterView`)**: Decodes mono 4 kHz PCM peaks on demand via verified local `FFmpeg` (`-protocol_whitelist file,pipe -vn -ac 1 -ar 4000 -f s16le pipe:1`) with adaptive bounded-memory chunking (safe for 2h+ podcasts), LRU cache, and fast cancellation. Integrated the lightweight native WPF `DrawingContext` **`WaveformControl`** into the Converter mini-preview with click/drag scrubbing, playhead cursor, hover timestamps, visual **In / Out** trim range overlay, and fixed audio-only playback inside `MediaElement`.
- **Pre-Download Audio Preview (`HomeView`, `HomeViewModel`, `MainWindow`, `App`)**: Added a discreet **Listen preview** bar (Play/Pause, seek slider, per-episode preview button) on the Home analysis card whenever a podcast enclosure or public audio stream exposes a playable preview URL, releasing `MediaPlayer` resources cleanly on URL change, tab switch, tray minimize, or exit.

### Localization, Tests, Documentation & Packaging (Pillar 5)
- **Complete 3-Language Localization**: Translated 100% of new v2.2 strings across `Strings.pt-BR.xaml`, `Strings.en-US.xaml`, and `Strings.es-ES.xaml` with verified **544/544** exact key parity and zero missing resource keys.
- **Expanded Automated Test Suite (`V22AudioUpdateTests`, 179/179 tests passing)**: Added comprehensive tests for RSS 2.0 & Atom 1.0 parsing, XXE/DTD and SSRF enclosure blocking, SQLite `RssFeeds`/`RssEpisodes` cascade persistence, v2.2 `AppSettings` normalization, all 10 audio formats, Original preservation, false-lossless warnings, VBR/Channels/SampleRate, `-14`/`-16`/`-23 LUFS`, `.lrc` conversion, real FFmpeg + `TagLibSharp` round-trip tagging/cover art across 7 audio formats, and real FFmpeg streaming waveform extraction/caching/cancellation alongside 100% non-regression of all v2.0.x & v2.1 tests.
- **Documentation & Version Bump (`2.2.0`)**: Updated `docs/THIRD_PARTY_LICENSES.md` (`TagLibSharp` v2.3.0 LGPL-2.1 dynamic link notice), `docs/PLATFORM_COMPATIBILITY.md`, `docs/ARCHITECTURE.md`, `README.md`, `docs/ROADMAP_2.2.md`, `Directory.Build.props`, `installer/build-release.ps1`, and `installer/down2u.iss`.

## [2.1.0] - 2026-12-11

### Added — Domain Generalization & Unified Persistence (Pillar 1)
- **Generalized Media Domain (`DomainEnums`, `DomainModels`, `AppSettings`, `SettingsService`)**: Added `MediaCategory` (`Auto`, `Video`, `Audio`, `Image`), `ImageFormat` (`Original`, `Jpg`, `Png`, `WebP`, `Avif`, `Heic`, `Bmp`, `Tiff`, `Ico`, `Gif`), `HistoryOperationType` (`Download`, `Conversion`, `Tool`), `ImageResizeMode` (`FitWithin`, `ExactWidth`, `ExactHeight`, `Percentage`), and `ImageConversionOperation`. Extended `MediaItemInfo` (dimensions, album, track number, MIME type, original extension, byte size, live thumbnail event), `DownloadRequest`, `DownloadJob`, `HistoryEntry`, `LocalMediaProbeResult` (color depth, alpha, frame count, EXIF flag, format name), `DependencyStatus` (`gallery-dl` fields), and `AppSettings` image & gallery defaults.
- **Advanced Folder & Filename Organization (`FilenameSanitizer`)**: Added the `{album}` token and extended `ResolveTargetDirectory` to compose optional `Platform / Author / Album / Date` subfolders with strict `IsSubPathOf` anti-traversal enforcement and `MAX_PATH` length capping.
- **Idempotent SQLite v2.1 Migrations & Unified History (`SqliteRepositories`, `HistoryExporter`, `HistoryViewModel`, `HistoryView`)**: Added idempotent `PRAGMA table_info` migrations adding `MediaKind`, `OperationType`, and `CollectionGroupId` (with automatic legacy backfill and indexes) to `DownloadHistory`, plus `MediaKind` and `CollectionGroupId` to `DownloadQueue`. Added category filter pills (`All | Video | Audio | Image | Conversions`), automatic recording of completed local conversions to History (`OperationType = Conversion`), and **`HistoryExporter.ExportToJson`** alongside `.csv` and `.txt`.

### Added — Universal Image & Gallery Downloads (Pillar 2)
- **On-Demand `gallery-dl` Integration & Hardening (`DependencyManager`, `ProcessRunner`, `SettingsView`)**: Added on-demand installation, SHA-256 verification (`SHA256SUMS` + `.sha256` sidecar from official `mikf/gallery-dl` Codeberg primary / GitHub fallback releases), update checking, and removal of `gallery-dl.exe` in **Settings → Advanced** (0 MB added to the base installer). Hardened `ProcessRunner` to always inject `--ignore-config` for `gallery-dl.exe` and enforce DNS anti-SSRF validation on URLs after `--`.
- **New Modular Extractors & Smart Routing (`DirectImageExtractor`, `GalleryDlExtractor`, `MediaAnalysisService`, `PlatformRegistry`)**:
  - Added **`DirectImageExtractor`** (Priority 8) to detect direct image/GIF URLs via safe HTTP `HEAD` (`Content-Type` + `Content-Length`) without invoking external tools.
  - Added **`GalleryDlExtractor`** (Priority 15; prioritized when hint is `Image`) using `gallery-dl --dump-json --range` with pagination (*Load more*), clean cancellation, and mixed `Image`/`Gif`/`Video` carousel extraction.
  - Added **Pixiv**, **Flickr**, and **DeviantArt** to `PlatformRegistry` (29 priority platforms total) and enabled `SupportsImageGalleries` across Instagram, Pinterest, X, Reddit, Tumblr, Bluesky, Threads, Pixiv, Flickr, and DeviantArt.
  - Extended `IMediaAnalysisService.AnalyzeAsync` with optional `MediaCategory hint` routing, bounded background thumbnail prefetching (`SemaphoreSlim(4)`), and actionable `GalleryDlRecommended` / `Error_MissingGalleryDl` signaling.
- **Mixed Carousels, Post-Download Image Processing & Gallery ZIP Export (`DownloadManager`)**: Enabled heterogeneous photo/GIF/video queuing per item `MediaKind`, atomic post-download image format conversion & EXIF stripping via `ILocalImageProcessingService`, and optional `.zip` packaging grouped by `CollectionGroupId` (`ExportGalleryAsZip`, `KeepFilesAfterZip`, collision-safe naming, completion toast).

### Added — Gallery Grid UI & Home Quick Access (Pillar 3)
- **Intention Selector & Virtualized Thumbnail Grid (`HomeView`, `HomeViewModel`, `VirtualizingTilePanel`)**: Added a discreet `Auto | Video | Audio | Image` selector near the URL input, a custom `VirtualizingTilePanel` Grid/List toggle for galleries displaying resolution (`1920×1080`), format badges, individual/total selection, search, *Skip already downloaded*, and *Load more* pagination, contextual Image mode options (format, quality, EXIF preservation, author/album/date subfolders, ZIP export), and a one-click `gallery-dl` install banner when needed.
- **Home Quick Access Bar (`HomeView`, `MainViewModel`)**: Added a subtle **Quick access** bar (*Convert · Compress · Resize*) below the main Home card navigating straight to the Converter with the corresponding category/mode pre-selected.

### Added — Offline Image Converter (`Magick.NET`), Media Inspector & Explorer (Pillar 4)
- **100% Offline Image Processing (`LocalImageProcessingService`)**: Integrated RID-specific `Magick.NET-Q8` (`Magick.NET-Q8-x64` / `Magick.NET-Q8-arm64` v15.1.2) using `FileStream`-only loading (blocking remote URI/coder protocols), strict `MagickNET.ResourceLimits` + dimension/area caps against image bombs, format-hint stream fallback (supporting `.ico` and misnamed files cleanly), and atomic temporary writes for `ProbeImageAsync`, `ConvertImageAsync` (`JPG`, `PNG`, `WebP`, `AVIF`, `HEIC`, `BMP`, `TIFF`, `ICO`, `GIF`), `CompressImageAsync` (quality or target KB), and `ResizeImageAsync` (*Do not upscale smaller images*).
- **Unified Converter Category Switcher, Media Inspector & Windows Integration (`ConverterView`, `MainWindow`, `ShellService`, `WindowsStartupService`, `down2u.iss`)**: Added `Video | Audio | Image` tabs in **Converter** with automatic category detection on dropped files, extended the **Media details** modal to inspect local images via `ProbeImageAsync`, and expanded global drag-and-drop, file pickers, opt-in HKCU Windows Explorer context menu (`Convert with down2u`), and Inno Setup uninstaller cleanup to all supported image extensions.

### Localization, Tests, Documentation & Packaging (Pillar 5)
- **Complete 3-Language Localization**: Translated 100% of new v2.1 strings across `Strings.pt-BR.xaml`, `Strings.en-US.xaml`, and `Strings.es-ES.xaml` with verified **482/482** exact key parity.
- **Expanded Automated Test Suite (`V21ImageUpdateTests`, 150/150 tests passing)**: Added comprehensive unit, SQLite migration, `DirectImageExtractor`, `GalleryDlExtractor` JSON parsing, `ProcessRunner` hardening, `DependencyManager` SHA-256, `MediaAnalysisService` routing, offline `Magick.NET` (probe, PNG/JPG/WebP/AVIF/ICO conversion, EXIF stripping, target-KB compression, resize with no-upscale, corrupt & dimension-bomb guards), gallery `.zip` packaging, and localization parity tests alongside 100% non-regression of all v2.0.x & `CompanionBridgeServer` v2 tests.
- **Packaging Validation (`win-x64` & `win-arm64`)**: Verified clean RID-specific publishing — `win-x64` includes only `Magick.Native-Q8-x64.dll` (24.01 MB native / 26.45 MB total uncompressed Magick.NET impact) and `win-arm64` includes only `Magick.Native-Q8-arm64.dll` (20.90 MB native / 23.34 MB total uncompressed), with `0 MB` added for on-demand `gallery-dl.exe`.

## [2.0.5] - 2026-12-11

### Added — Smart Downloads (Core)
- **Audio Track / Language Selector (Anti Auto-Dubbing) (`YtDlpExtractor`, `FormatSelectionEngine`, `HomeView`, `SettingsView`)**: Extracts available audio languages/tracks from `yt-dlp` formats (`language`, `audio_ext`, `language_preference`, original track detection) and displays a discreet **Audio track** selector on the Home analysis card whenever a video exposes multiple languages, plus a default preference in **Settings → Downloads** (*Prefer original audio* or a preferred language) with safe fallback in `FormatSelectionEngine` and `YtDlpArgumentBuilder`.
- **Embedded Audio Cover Art (`YtDlpArgumentBuilder`, `HomeView`, `SettingsView`)**: Added opt-in `--embed-thumbnail --convert-thumbnails jpg` support in `AudioOnly` mode for compatible formats (`MP3`, `M4A`, `AAC`, `FLAC`, `Opus`; safely skipped for `WAV`), configurable as a default in **Settings → Downloads** and toggleable directly on the Home card separately from saving a standalone thumbnail file.
- **Smarter Playlists & Collections (`HomeView`, `FilenameSanitizer`, `DownloadManager`, `SettingsView`)**: Added instant in-list search/filtering for playlists and carousels, a **"Create playlist subfolder"** toggle (with traversal-safe folder creation), and new `{playlist}` and auto-padded `{index}` filename tokens in `FilenameSanitizer`.
- **`yt-dlp` Outdated Auto-Recovery (`HomeView`, `DownloadsView`, `DependencyManager`)**: Added a one-click **"Update yt-dlp & retry"** action directly on `OutdatedDependencies` error banners in both **Home** and **Downloads**, updating `yt-dlp` via SHA-256 verified `EnsureYtDlpAsync(forceUpdate: true)` and automatically re-analyzing or retrying the failed job.
- **Expanded Batch Panel (`HomeView`)**: Added quality / audio format selection, optional batch-specific output folder, and **"Skip links already in history"** deduplication powered by `SqliteHistoryRepository.FindDuplicatesBatchAsync`.

### Added — Offline Local Converter & Cross-Tab Bridge
- **One-Click "Send to Converter" Bridge (`HomeView`, `DownloadsView`, `HistoryView`, `MainViewModel`)**: Added **"Send to Converter"** quick actions and context menu items on completed files existing on disk across **Downloads**, **Recent downloads**, and **History**, queuing the files without duplicates and switching straight to the **Converter** tab.
- **Trim In/Out, Native Offline Preview & Clean Frame Capture (`LocalMediaConverterService`, `ConverterView`)**: Added `TrimStartSeconds` / `TrimEndSeconds` support across all conversion presets plus a new **Lossless Trim** (`-c copy`) preset, paired with a collapsible 100% native offline WPF `MediaElement` mini-preview with scrub slider, **Mark In / Mark Out** buttons, and **"Save current frame (PNG/JPG)"** clean native-resolution FFmpeg frame capture.
- **High-Value Offline Presets (`LocalMediaConverterService`, `ConverterView`)**:
  - **Prepare for Editors (`HDR → SDR BT.709 + CFR`)**: Converts iPhone/HDR/HLG/Dolby Vision and VFR footage to constant-framerate `H.264 yuv420p BT.709` ready for Premiere Pro, DaVinci Resolve, and CapCut.
  - **Normalize Audio (`-14 LUFS`)**: Applies EBU R128 `loudnorm=I=-14:TP=-1.5:LRA=11` loudness normalization to video or audio files.
  - **Resize Resolution (`1080p` / `720p` / `480p`)**: Fast downscale with zero artificial upscaling and GPU-with-CPU-fallback encoding.
  - **Join / Concatenate Clips**: Combines 2+ queued clips in order (with Up/Down clip reordering), attempting lossless concat demuxer first and falling back automatically to normalized `filter_complex` concatenation when codecs/resolutions differ.
- **Opt-In Windows Explorer Context Menu & `--convert` IPC (`WindowsStartupService`, `LaunchArgumentsParser`, `App`, `down2u.iss`)**: Added an opt-in per-user (`HKCU\Software\Classes\SystemFileAssociations`, zero admin rights required) **"Add 'Convert with down2u' to Windows context menu"** setting in **Settings → General**, plus `down2u.exe --convert "<path>"` CLI & single-instance Named Pipe IPC forwarding straight into the **Converter** tab (with clean uninstaller registry cleanup in `down2u.iss`).

### Added — Queue, History & Quality of Life (QoL)
- **Downloads Quick Controls (`DownloadsView`, `DownloadManager`, `SqliteDownloadQueueRepository`)**: Added a quick speed-limit selector (`Unlimited`, `1`, `2`, `5`, `10 MB/s`) synced live with `AppSettings.SpeedLimitKbps`, a **"Retry all failed"** button when `FailedCount > 0`, and **"Move to top of queue"** priority ordering (persisted via idempotent SQLite `Priority` column migration).
- **Power-User History (`HistoryView`, `HistoryViewModel`, `SqliteHistoryRepository`, `HistoryExporter`, `FileDragOutHelper`)**: Added multi-selection with contextual batch bar (**Copy files**, **Send to Converter**, **Remove selected**), **multi-file Drag-Out** (`DataFormats.FileDrop`), **"Clean missing files"** with confirmation, a live summary bar (item count + on-disk size), and **History Export** to RFC 4180 `.csv` (with spreadsheet formula sanitization) or deduplicated `.txt` URL lists ready for Batch re-import.
- **Copy Physical File to Clipboard (`Ctrl+C`) (`ShellService`)**: Added `Ctrl+C` and **"Copy file"** (`Clipboard.SetFileDropList`) on completed items in **Home Recents**, **Downloads**, **History**, and **Converter** for instant `Ctrl+V` pasting into Discord, WhatsApp, Slack, File Explorer, or video editors.
- **Quick FFprobe Technical Media Inspector (`MainWindow`, `LocalMediaConverterService`, `MediaInspectorFormatter`)**: Added **"Media details"** context menu actions opening a clean modal card with resolution, FPS, CFR/VFR, bitrate, video/audio codecs, sample rate/channels, SDR/HDR color space, size, and duration via `FFprobe` (`-protocol_whitelist file,pipe`), with one-click summary copy.
- **Recent & Favorite Output Folders (`SettingsService`, `HomeView`, `ConverterView`)**: Added a quick folder dropdown beside *Change* showing up to 5 recent folders and pinnable favorite folders.
- **Drive Free-Space Indicator, Cache Cleanup & Settings Backup (`StorageMaintenanceService`, `SettingsService`, `SettingsView`, `HomeView`)**: Added subtle destination drive free-space indicators in **Home** and **Settings**, local cache size measurement (`ThumbnailCache`, old logs, temp files) with 1-click **Clear cache** (preserving the active log file), and validated **Export / Import `.json` Settings** in **Settings → Advanced**.

### Localization, Tests & Packaging
- **Complete 3-Language Localization**: Translated 100% of new v2.0.5 strings across `Strings.pt-BR.xaml`, `Strings.en-US.xaml`, and `Strings.es-ES.xaml` (exact parity across all 418 keys).
- **Expanded Automated Test Suite (`V205FeatureTests`, 134 tests passing)**: Added comprehensive unit, SQLite, security, CLI/IPC, settings backup, `CompanionBridgeServer` v2.0.x non-regression, and real local FFmpeg/FFprobe E2E tests (Trim, Resize, Loudnorm, Concat, Frame Capture, and HDR/VFR probe parsing).
- **Desktop-Only Compatibility**: Zero changes to the Chromium/Firefox browser companion extensions (`extension/`); 100% backward compatible with `CompanionBridgeServer` `v2.0.x`.

## [2.0.4] - 2026-12-09

### Fixed — Downloads, Conversion & Extractors
- **`QuickMp4` Container & Embedded Subtitles (`HomeViewModel`, `YtDlpArgumentBuilder`)**: Forced `VideoContainer.Mp4` in `QuickMp4` mode (including quick-analysis fallbacks, while keeping `CodecPreference` and `NeedsPreAnalysis = true`) and ensured `--embed-subs` is passed in `QuickMp4` even when the default video container is non-MP4 (e.g., AVI/MOV).
- **Post-Download & Direct HTTP Transcoding Safety (`DownloadManager`)**: Added target-container verification in `EnsureRequestedCodecsAsync` and collision-safe path resolution when changing extensions; applied `RequiresConversion`, GPU hardware acceleration, codec preference, conversion preset, and even-dimension scaling to direct HTTP FFmpeg post-processing; appended clip range tags to pre-analyzed clip filenames; reset job telemetry on CPU fallback retries; made `_shuttingDown` `volatile`; protected thumbnail/subtitle status updates with `_jobStateLock` snapshots; preserved actual fallback extensions for thumbnails/subtitles with reserved-path collision guards.
- **Public Fallback & Extractor Hardening (`MediaAnalysisService`, `PublicMediaFallbackExtractor`, `KwaiExtractor`, `ThreadsExtractor`, `YtDlpExtractor`)**: Allowed public fallback extractors on non-DRM auth/empty-media failures while continuing to short-circuit immediately on DRM, disk-space, and network errors; rejected login-wall redirects and login page titles in `PublicMediaFallbackExtractor`; added reversed `<meta content="..." property="...">` parsing in `KwaiExtractor`; preferred `og:video:secure_url` and stopped appending `(1)` to single-video posts with thumbnail images in `ThreadsExtractor`; fixed `vbr`/`abr` bitrate assignment and single-dimension thumbnail scoring in `YtDlpExtractor`.

### Fixed — Persistence, Hardware Detection & Desktop UI
- **SQLite Queue Upsert, Settings Validation & GPU Cache (`SqliteRepositories`, `SettingsService`, `HardwareAccelerationDetector`)**: Updated `SqliteDownloadQueueRepository.UpsertAsync` to persist enriched `Url`, `PlatformId`, `PlatformName`, and `ThumbnailUrl` on conflict; validated `AccentColorHex`, `BrowserCompanionPort`, and `ConversionPreset` during settings normalization; keyed GPU encoder cache by normalized `ffmpeg.exe` path so updated binaries are re-probed.
- **Taskbar Progress, Tray Lifecycle & App Identity (`DownloadsViewModel`, `TrayIconService`, `DependencyManager`, `app.manifest`)**: Excluded indeterminate/negative-progress active jobs from Windows taskbar progress averaging and clamped paused progress values; unsubscribed `LanguageChanged` on `TrayIconService.Dispose()`; updated `app.manifest` identity (`down2u`) and HTTP `User-Agent` headers.
- **Regression Test Coverage (`InfrastructureTests`)**: Added automated regression tests covering `QuickMp4 --embed-subs`, SQLite queue conflict updates, settings normalization, DRM vs. non-DRM fallback routing, and `ThreadsExtractor` single-video title formatting.

### Documentation
- **Mozilla Firefox Add-ons (AMO) Link**: Added the official [Firefox Add-ons](https://addons.mozilla.org/en-US/firefox/addon/down2u-companion/versions/) installation link and badge to `README.md` and `extension/down2u-companion-firefox/README.md`.

## [2.0.3] - 2026-12-06

### Security
- **Real SHA-256 Binary Integrity Verification (`DependencyManager`)**: `HasRecordedIntegrity` now hashes binaries and verifies against `.sha256` sidecars in constant time (`CryptographicOperations.FixedTimeEquals`) with safe metadata caching, rejecting tampered executables or synthetic hashes.
- **DNS Rebinding & Probe Protection (`CompanionBridgeServer`)**: Strictly validates the `Host` header (`127.0.0.1:<port>`), blocks non-CORS `Sec-Fetch-Mode` / same-origin `Sec-Fetch-Site` / web `Referer` probes, requires allowed extension `Origin` on `OPTIONS`, `POST`, and `/api/queue`, and returns `400`/`413` cleanly for malformed or oversized JSON payloads.
- **yt-dlp Output Template Escaping (`YtDlpArgumentBuilder`)**: Escapes literal `%` characters (`%%`) in output paths so video titles or directories containing `%(...)s` can no longer trigger yt-dlp template expansion.
- **SSRF & URL Validation Hardening (`PublicNetworkAddress`, `UrlValidator`, `ProcessRunner`)**: Blocked IPv6 6to4 (`2002::/16`), NAT64 (`64:ff9b::/96`), Teredo (`2001::/32`), and Discard-Only (`100::/64`) prefixes; rejected embedded URL credentials (`user:pass@`) and schemeless local filenames/versions (`readme.txt`, `v2.0.2`); switched `ProcessRunner` DNS pre-check to `LastIndexOf("--")`; added `-protocol_whitelist file,pipe` to `ffprobe`.

### Fixed — Downloads & Extractors
- **Real Transcoding in `QuickMp4` & Custom Codec Modes (`YtDlpArgumentBuilder`, `DownloadManager`)**: Fixed the yt-dlp `--merge-output-format mp4` + `--recode-video mp4` no-op by merging into an intermediate container and adding post-download codec verification with deterministic atomic FFmpeg transcode + CPU fallback.
- **No Global 45s HTTP Transfer Timeout (`App`, `DownloadManager`, `DependencyManager`, `AppUpdateService`)**: Switched shared `HttpClient.Timeout` to `Timeout.InfiniteTimeSpan` with `ConnectTimeout = 15s` and per-request / per-chunk inactivity timeouts so FFmpeg (~170 MB), app self-updates, and long direct downloads never abort at 45s or silently pause.
- **Safe Partial Cleanup & Concurrency (`DownloadManager`)**: Restricted `CleanupPartialFiles` strictly to `<baseName>.*` (never deleting sibling `.part` files); eliminated SQLite job resurrection on `RemoveAsync`, `Cts.Dispose()` race, and `Pause`/`Cancel` scheduling TOCTOU; added atomic `_pathReservationLock` + immutable `DownloadJob` snapshots; added cancellation token to auto-retry backoff and 2x disk-space estimation.
- **Direct HTTP Safety & HTTP 416 Recovery (`DownloadManager`, `CompanionBridgeServer`)**: Stopped falling back to `File.Move` when FFmpeg is missing/fails (preventing `.mp4` renamed to `.mp3`); added container-aware codecs for direct trims; restarted cleanly from byte 0 on HTTP `416`; fixed `CompanionBridgeServer` `useDirect` so Kwai and Threads downloads work from the extension.
- **Batch Mode Pre-Analysis & 4K QuickMp4 Selection (`HomeViewModel`, `DownloadManager`, `FormatSelectionEngine`)**: Batch links now run asynchronous pre-analysis in the queue for real titles, thumbnails, formats, and custom extractors; `QuickMp4` honors explicit 1440p/4K/8K selections with honest transcoding; MP4/MOV video selectors prefer AAC audio; `AudioFormat.Aac` aligns expected extension to `.m4a`.
- **Deterministic Media IDs & Error Classification (`ThreadsExtractor`, `KwaiExtractor`, `PublicMediaFallbackExtractor`, `ErrorClassifier`, `MediaIdentityHelper`)**: Replaced colliding static IDs (`threads_v_1`, `bsky_img_1`, `reddit_1`) and non-deterministic `GetHashCode()` with unique post/SHA-256 IDs; preserved cancellation and network errors in secondary extractors; fixed YouTube `"This video is unavailable"`, HTTP `401`/`451`, all-drive log redaction, and `ProcessRunner` `TimeoutException`.
- **Monotonic Split-Stream Progress (`DownloadManager`)**: Fixed 100% → 0% progress jumps across video+audio streams, cleared stale speed/ETA on `NA`, restored progress callbacks during CPU fallback, and enabled indeterminate progress for `--download-sections` trims.

### Fixed — Local FFmpeg Converter & GPU Detection
- **Atomic Output Writes (`LocalMediaConverterService`)**: Encodes to an isolated temporary file before moving atomically on success, eliminating permanent loss of pre-existing files when cancelling or failing under `DuplicatePolicy.Overwrite`.
- **Odd Dimensions, VP8 WebM & Original Audio Quality (`LocalMediaConverterService`)**: Enforced even dimensions for H.264/HEVC `yuv420p`; preserved source container in `RemoveAudioMute` and auto-transcoded MP4-incompatible codecs (VP8/WMV/OGV/FLV/AVI) in `RemuxToMp4`; enabled lossless `-c:a copy` / `-q:a 0` for `ExtractAudio (Original)`; improved target bitrate calculation for long Discord/WhatsApp videos; stopped upscaling in GIF/WebP; returned honest `IsValid = false` on corrupt probes and caught invalid/unwritable output directory errors gracefully.
- **Cancel-Safe GPU & HEVC Probing (`HardwareAccelerationDetector`, `YtDlpArgumentBuilder`)**: Prevented cancelled probes from poisoning the session cache as `CpuOnly`, added `SemaphoreSlim` concurrency guard, probed `hevc_nvenc`/`hevc_amf`/`hevc_qsv` independently, and restricted `-tag:v hvc1` to MP4/MOV containers.

### Fixed — Desktop UI, Performance, Windows & Companion Extension
- **Broken Controls & Thread Safety**: Fixed `HistoryView` right-click `ContextMenu` bindings; added `IsTransitioning` safety recovery in `DownloadsViewModel`; fixed `HomeViewModel.IsAnalyzing` race; prevented `SettingsChanged` from wiping active Home choices and decoupled silent window-placement saves; fixed `App.OnExit` UI-thread deadlock during conversion; fixed `FileDragOutHelper`/`MainWindow` `VisualTreeHelper` crash on `Run`/`Inline` elements; added horizontal `ScrollBar` template; fixed `AnimatedFps`/`AnimatedMaxWidth` string bindings and preset-change reconversion in Converter; prevented `PostQueueAction` from triggering while downloads are paused; added `HistoryViewModel` search debounce/cancellation and off-UI `File.Exists`.
- **Idle CPU/GPU & Memory Optimizations**: Bound `HomeView` `ProgressBar.IsIndeterminate` to `IsAnalyzing` (stopping continuous 60 FPS idle animation); switched Home Recents to in-place updates + LRU `BitmapImage` cache in `FilePathToImageConverter`; cached `ClassifyDropData` on `DragEnter` instead of enumerating files on `DragOver`; fixed `ThumbnailCache._inFlight` memory leak + enforced 10 MB chunked ceiling; switched SQLite to `SqliteCacheMode.Default`, single WAL init, `COLLATE NOCASE` indexes, and escaped `LIKE` queries.
- **Windows Integration, Auto-Updater & Single-Instance IPC**: Fixed PowerShell 5.1 portable updater directory nesting (`bin\bin`, `extension\extension`); prevented installed x64 builds from falling back to portable ZIPs; added Named Pipe single-instance IPC so `down2u://?url=...` forwards links to an already-running instance; fixed `FilenameSanitizer` for `CON.*`, UTF-16 emoji surrogate pairs, dirty extensions, and `MAX_PATH`; fixed `down2u.iss` (`Root: HKA` + `Run` key cleanup on uninstall), `SettingsService` 740px `MinWidth` clamp, tray exit confirmation owner visibility, multi-monitor DPI restore, and `TrayIconService` resource disposal.
- **Companion Extension (`v2.0.3` Chromium & Firefox)**: Added `alarms` fallback for MV3 Service Worker badge reliability, `.catch()` on `sendResponse`, automatic closing of temporary `down2u://open` tabs, honest queued feedback instead of premature `✓ Baixado`, and throttled `MutationObserver` in `content.js`.

## [2.0.2] - 2026-12-06

### Fixed — Companion Extension (`down2u Companion` v2.0.2 — Chromium & Firefox)
- **Floating Button Click Regression**: Delayed `setPointerCapture` until the pointer actually moves ≥ 6 px (drag threshold), fixing the v2.0.0 regression where `pointerdown` capture swallowed `click` events on the floating **Baixar** pill and prevented the popover from opening. Added click-outside and `Escape` dismissal, plus safe `sendMessage` error handling so the loading spinner never hangs.

### Fixed — Desktop App (`down2u` v2.0.2)
- **Animated Indeterminate ProgressBar**: Fixed the custom WPF `ProgressBar` template so `IsIndeterminate="True"` renders a smooth sweeping animation instead of appearing frozen at 100% during link analysis, FFmpeg merging, and conversion.
- **Drag & Drop Reliability (`Preview*` Events)**: Switched `MainWindow` drag-and-drop handlers to tunneling `Preview*` events so dropping links onto the URL input box never leaves `DropOverlay` stuck on screen. Added strict file validation (rejecting unsupported files like `.pdf`/`.png`/`.zip`), folder media expansion for the Converter, and clear transient toast feedback when dropped files/text contain no valid links.
- **Safe Window Closing & FFmpeg Cleanup**: Clicking `X` while the 30-second Sleep/Shut down countdown is active now always cancels the timer instead of hiding it to the tray; closing with `MinimizeToTray` enabled shows a discreet first-time tray notification; exiting with active downloads or conversions prompts for confirmation; and cancelling or exiting mid-conversion cleanly deletes partial/corrupted FFmpeg output files.
- **Keyboard Navigation, Modals & Multi-Monitor DPI**: Added global `Escape` support (cancels power countdown, dismisses modals, clears search, collapses panels), contextual `Enter` submission (starts download after analysis without re-analyzing the same URL; confirms Clip & Converter inputs; `Ctrl+Enter` for Batch), modal backdrop click & keyboard focus trapping, `Alt+Space` / titlebar right-click system menu, `MinWidth="740"` for 50/50 Windows 11 Snap Layouts on 1080p@125% displays, dynamic DPI-aware maximize padding (`OnDpiChanged`), and multi-monitor placement validation via `Screen.AllScreens`.
- **Responsive Layout & Compact Sidebar**: Raised compact sidebar breakpoint to `< 1040 px`, centered compact sidebar icons with active indicator dots (eliminating icon clipping), and eliminated header overlaps, clipped filter tabs, crushed search bars, clipped *"Change"* buttons, and truncated descriptions across **Home**, **Downloads**, **History**, **Converter**, and **Settings**.
- **Workflow Guards, Converter Parity & Desktop Polish**: Added cancel button during analysis, non-blocking thumbnail prefetch when queueing playlists, `"Download selected (N)"` button state, automatic Clip panel reopen on hidden validation error, double-click debounce on file/folder launch, confirmations on *Clear history* and *Clear recent* (preserving paused downloads), taskbar progress + sidebar badge + Windows completion notification for **Local Converter** (skipping already-converted files), corrected the `"..."` overflow tooltip on Home recents, conditional Drag-Out tooltips, direct **Open file** / **Open folder** actions + double-click to open completed files, global **Open downloads folder** buttons, recognizable YouTube/Reddit platform tiles, and complete `pt-BR`/`en-US`/`es-ES` localization (including percentage progress on initial dependency downloads).

## [2.0.1] - 2026-12-06

### Changed
- **Sidebar Navigation Grouping**: Added a subtle hairline divider in the sidebar between the core download views (**Home**, **Downloads**, **History**) and the local tools section (**Converter** and future tools).

## [2.0.0] - 2026-12-06

### Added — Desktop App (`down2u` v2.0)
- **Clip / Trim & Chapters**: Added start/end timestamp selectors (`HH:MM:SS` / `MM:SS`) and clickable chapter chips on the analysis preview card, powered by `yt-dlp --download-sections` + `--force-keyframes-at-cuts` (plus local FFmpeg trim support for direct HTTP streams).
- **Native Drag-Out to Video Editors & Explorer (`FileDragOutHelper`)**: Drag any completed file from **Downloads**, **Recent downloads**, **History**, or **Converter** directly into Premiere Pro, DaVinci Resolve, After Effects, CapCut, File Explorer, or WhatsApp via `DragDrop.DoDragDrop` (`DataFormats.FileDrop`).
- **Thumbnail-Only & Subtitles-Only Quick Actions**: One-click actions in the preview card to save only the full-resolution thumbnail (`JPG`/`PNG`) or only subtitles (`.srt`, `.vtt`, or timestamp-free clean `.txt` via `SubtitleCleaner`).
- **Offline Local FFmpeg Converter & Compressor (`ConverterView` / `LocalMediaConverterService`)**: New dedicated **Converter** tab (`Ctrl+K`) and global window drag-and-drop for local video/audio files: compress to Discord (`< 10 MB`), WhatsApp (`< 25 MB`), or custom MB target size, lossless remux to `.mp4`, extract audio, strip audio (mute), or convert to animated GIF / WebP — strictly offline with `-protocol_whitelist file,pipe` and GPU-with-CPU-fallback encoding.
- **SQLite Duplicate Detection (`MediaIdentityHelper` + `SqliteHistoryRepository`)**: Automatically normalizes URLs & extracts canonical platform media IDs (safe idempotent `MediaId`/`NormalizedUrl` column migration), showing a discreet *"Já baixado em DD/MM/YYYY"* banner with **Open file** / **Open folder** actions on single links and a **Skip already downloaded** filter + per-item badges on playlists/carousels.
- **Post-Queue Completion Actions**: Added optional selector in **Downloads** (*Do nothing*, *Open folder*, *Sleep PC*, *Shut down PC*) with a cancellable 30-second countdown modal before putting the PC to sleep (`powrprof.dll`) or shutting down (`shutdown.exe`).
- **Official `winget` Package Manifests & Release Automation**: Added WinGet 1.6 manifests (`installer/winget/manifests/h/heart2gabs/down2u/2.0.0/`) for `winget install heart2gabs.down2u` and automated PR submission via `winget-releaser` in `.github/workflows/release.yml`.
- **Windows 11 Snap Layouts on Custom Maximize Button**: Added pre-WindowChrome `WndProc` hook in `MainWindow` returning `HTMAXBUTTON` (9) over the custom rounded Maximize button with synchronized pill hover/press animations (`CaptionButtonState`).

### Added — Companion Extension (`down2u Companion` v2.0 — Edge, Chromium & Firefox)
- **Live Player In / Out Clipping**: Capture start/end timestamps from the active `<video>` element (or pick chapters) inside the floating popover and send only that clip to `down2u`.
- **Live Queue Progress in Popup + Toolbar Badge**: Real-time download progress bars inside the popup with **Pause**, **Resume**, and **Open folder** actions, plus a live active-downloads badge counter on the extension icon (`GET /api/queue`, `POST /api/job/*`).
- **Customizable Browser Keyboard Shortcuts**: `Alt+I` (mark start), `Alt+O` (mark end), and `Alt+D` (download clip), configurable in the popup and strictly ignored inside text inputs/editable fields.
- **"✓ Baixado" Duplicate Badge on Page**: Queries local SQLite history via `POST /api/history/check` and displays a discreet `✓ Baixado` badge on the floating button and popover when already saved.
- **Thumbnail-Only & Subtitles-Only Extras**: New **Extras** tab (`JPG`, `PNG`, `SRT`, `VTT`, clean `TXT`) in both the floating popover and toolbar popup, plus right-click context menu shortcuts.
- **Draggable Floating Button + Disable Per Site**: Drag the floating pill anywhere on screen (position persisted locally) and disable on specific domains via popup toggle or popover footer.
- **Smart Playlist / Carousel Detection**: Detects playlists and multi-media posts, offering **Baixar só este** or **Abrir seleção no down2u** (`POST /api/open-analyze`).
- **Zero Extra Permissions**: Preserves lean store permissions (`activeTab`, `storage`, `contextMenus`, `http://127.0.0.1:47291/*`).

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

# down2u Companion (Chromium Extension)

Official Manifest V3 browser companion extension for **down2u** — compatible with **Google Chrome, Microsoft Edge, Brave, Opera, Vivaldi, and Arc**.

## What it does

- **Automatic Video Detection**: Shows a clean, discreet floating **down2u** button on websites with playable videos (YouTube, TikTok, Instagram, X/Twitter, Vimeo, Twitch, Reddit, Facebook, Dailymotion, Bilibili, Threads, Kwai, PeerTube, and 1,700+ sites).
- **Real Resolutions & Formats**: Click the floating button (or toolbar icon) to inspect the **actual available resolutions** (`8K`, `4K`, `1440p`, `1080p 60fps`, `720p`, `480p`, `360p`) and **audio formats** (`MP3 320/192 kbps`, `M4A`, `FLAC`, `WAV`, `Opus`) directly from your local `down2u` engine.
- **Instant One-Click Send**: Selecting any format sends the download straight to `down2u` via its hardened localhost loopback bridge (`127.0.0.1:47291`) — zero cloud servers, zero tracking.
- **Right-Click Context Menu**: Right-click any video, link, or page to send directly as **Quick MP4** or **MP3 320 kbps**.

## How to Install (30 seconds)

1. Open your Chromium browser extensions page:
   - **Chrome / Brave / Arc / Vivaldi**: `chrome://extensions`
   - **Microsoft Edge**: `edge://extensions`
   - **Opera**: `opera://extensions`
2. Enable **Developer mode** (toggle in the top-right or left sidebar).
3. Click **Load unpacked** (*Carregar sem compactação*) and select this folder (`extension/down2u-companion`).
   - Tip: Inside **down2u → Configurações → Geral → Extensão do navegador**, click **Abrir pasta da extensão** to jump straight to this folder.

## Privacy & Security

- Communicates **exclusively** with your local `down2u` desktop app on `127.0.0.1:47291`.
- Protected against cross-site browser attacks (strict `chrome-extension://` origin validation + `X-Down2u-Client` header).
- No analytics, no external requests, no cookie or credential harvesting.

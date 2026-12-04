# down2u Companion (Chromium Extension)

Official Manifest V3 browser companion extension for **down2u** — compatible with **Google Chrome, Microsoft Edge, Brave, Opera, Vivaldi, and Arc**. *(For Mozilla Firefox, use `extension/down2u-companion-firefox`.)*

## What it does

- **Compatible Video Sites Only**: Content scripts are scoped strictly to **down2u's verified video & media platforms** (YouTube, Instagram, TikTok, Facebook, X/Twitter, Bluesky, Pinterest, Reddit, Vimeo, Dailymotion, Bilibili, Internet Archive, Streamable, Tumblr, VK Video, Threads, Rumble, Odysee, Kwai, Twitch, Kick, Snapchat Spotlight, PeerTube, BitChute, Medal.tv, Niconico, SoundCloud, Bandcamp, Loom, TED, Imgur, Coub) — and on mixed text/photo feeds, only activates when a playable video is actually present.
- **Real Resolutions & Formats**: Click the floating **Baixar** button (or toolbar icon) to pick **Quick MP4**, any real detected video resolution (`8K`, `4K`, `1440p`, `1080p 60fps`, `720p`, `480p`, `360p` in `MP4`, `MKV`, or `WebM`), or audio (`MP3 320/192 kbps`, `M4A`, `FLAC`, `WAV`, `Opus`).
- **Instant One-Click Send**: Sends the chosen format directly to your local `down2u` app over its hardened loopback bridge (`127.0.0.1:47291`).

## How to Install (Chromium)

1. Open `chrome://extensions` (Chrome/Brave/Opera/Vivaldi/Arc) or `edge://extensions` (Edge).
2. Enable **Developer mode**.
3. Click **Load unpacked** (*Carregar sem compactação*) and select this folder (`extension/down2u-companion`).

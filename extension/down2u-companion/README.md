# down2u Companion v2.0 (Chromium Extension)

Official Manifest V3 browser companion extension for **down2u** — compatible with **Google Chrome, Microsoft Edge, Brave, Opera, Vivaldi, and Arc**. *(For Mozilla Firefox, use `extension/down2u-companion-firefox`.)*

## What's New in v2.0

- **In / Out Player Clipping**: Click **[ Início** and **Fim ]** directly in the floating popover (or tap any detected chapter chip) to capture the live `<video>` timestamp and download only the exact clip.
- **Live Queue Progress + Toolbar Badge**: Watch active download progress directly inside the popup with **Pause**, **Resume**, and **Open folder** actions, plus a live active-downloads badge counter on the extension icon.
- **Customizable Keyboard Shortcuts**: Use `Alt+I` (mark start), `Alt+O` (mark end), and `Alt+D` (download clip) — customizable in the popup and strictly inactive while typing inside inputs.
- **"✓ Baixado" Duplicate Badge**: Checks your local `down2u` SQLite history via the loopback bridge and displays a discreet `✓ Baixado` badge on videos you already saved.
- **Thumbnail-Only & Subtitles-Only Quick Actions**: Save full-resolution cover art (`JPG` / `PNG`) or clean subtitles (`.SRT`, `.VTT`, or timestamp-free `.TXT`) directly from the **Extras** tab or right-click menu.
- **Draggable Floating Button + Disable Per Site**: Drag the floating pill to any corner (position saved locally) and silence specific domains with one toggle.
- **Smart Playlist / Carousel Detection**: Choose between **Baixar só este** or **Abrir seleção no down2u** when viewing playlists or multi-media posts.
- **Zero Extra Permissions**: Keeps store-minimal permissions (`activeTab`, `storage`, `contextMenus`, `http://127.0.0.1:47291/*`). 100% local, zero telemetry.

## How to Install (Chromium / Edge)

1. Open `chrome://extensions` (Chrome/Brave/Opera/Vivaldi/Arc) or `edge://extensions` (Edge).
2. Enable **Developer mode**.
3. Click **Load unpacked** (*Carregar sem compactação*) and select this folder (`extension/down2u-companion`).

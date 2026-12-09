# down2u Companion v2.0 (Mozilla Firefox Extension)

Official Manifest V3 companion extension for **down2u** ported natively for **Mozilla Firefox (140+)**, **Zen Browser**, **LibreWolf**, and **Floorp**.

## What's New in v2.0

- **In / Out Player Clipping**: Mark start/end timestamps straight from the active `<video>` player or pick chapters in one click to send only that segment to `down2u`.
- **Live Queue Progress + Toolbar Badge**: Real-time download bars in the popup (**Pause**, **Resume**, **Open folder**) and live active count badge on the toolbar icon.
- **Customizable Keyboard Shortcuts**: `Alt+I` (start), `Alt+O` (end), `Alt+D` (download clip) — configurable in the popup and automatically ignored inside text fields.
- **"✓ Baixado" Duplicate Badge**: Checks your local SQLite history via `127.0.0.1:47291` and shows `✓ Baixado` when already downloaded.
- **Thumbnail-Only & Subtitles-Only Quick Actions**: Save maximum-resolution covers (`JPG`/`PNG`) or clean subtitles (`.SRT`/`.VTT`/`.TXT`) from the **Extras** tab or context menu.
- **Draggable Floating Button + Disable Per Site**: Reposition the floating button anywhere on screen (persisted locally) and toggle off per domain.
- **Smart Playlist / Carousel Detection**: Instant choice between **Baixar só este** or **Abrir seleção no down2u**.
- **Lean Store Permissions**: Only `activeTab`, `storage`, `contextMenus`, and `http://127.0.0.1:47291/*`, with `data_collection_permissions: ["none"]`.

## How to Install in Firefox

### Official Store (Recommended)
Install directly from **[Firefox Add-ons (AMO)](https://addons.mozilla.org/en-US/firefox/addon/down2u-companion/versions/)**.

### Quick Load (Developer / Manual)
1. Open `about:debugging#/runtime/this-firefox` in Firefox.
2. Click **Load Temporary Add-on...** (*Carregar extensão temporária...*).
3. Select `manifest.json` inside `extension/down2u-companion-firefox`.
4. Open **Add-ons and Themes (`about:addons`) → down2u Companion → Permissions** and ensure access to `http://127.0.0.1:47291/*` is enabled if prompted.

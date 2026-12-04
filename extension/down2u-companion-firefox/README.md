# down2u Companion (Mozilla Firefox Extension)

Official Manifest V3 companion extension for **down2u** ported natively for **Mozilla Firefox (109+)**, **Zen Browser**, **LibreWolf**, and **Floorp**.

## Features

- **Compatible Video Sites Only**: Activates strictly on down2u's verified video/media platforms (YouTube, TikTok, Instagram, X/Twitter, Vimeo, Twitch, Reddit, Facebook, Dailymotion, Bilibili, Bluesky, Threads, Kwai, PeerTube, Rumble, Odysee, Kick, Niconico, SoundCloud, Bandcamp, Loom, TED, etc.) — never injects on unrelated websites.
- **Real Resolutions & Formats**: Floating button + toolbar popup + right-click menu to send Video (Quick MP4 or any detected resolution in `MP4`/`MKV`/`WebM`) or Audio (`MP3`, `M4A`, `FLAC`, `WAV`, `Opus`) directly to your local `down2u` desktop app (`127.0.0.1:47291`).

## How to Install in Firefox

### Quick Load (Firefox / Zen / Floorp / LibreWolf)
1. Open `about:debugging#/runtime/this-firefox` in Firefox.
2. Click **Load Temporary Add-on...** (*Carregar extensão temporária...*).
3. Select the file `manifest.json` inside `extension/down2u-companion-firefox`.
4. *(Important in Firefox MV3)* Open **Add-ons and Themes (`about:addons`) → down2u Companion → Permissions** and ensure access to `http://127.0.0.1:47291/*` is enabled if prompted.

### Permanent Unsigned Install (Firefox Developer Edition / Nightly / LibreWolf / Zen)
1. Open `about:config` and set `xpinstall.signatures.required` to `false`.
2. Zip the contents inside `extension/down2u-companion-firefox/` (`manifest.json`, `background.js`, `content.js`, `popup.*`, `icons/`) and rename the `.zip` to `down2u-companion-firefox.xpi`.
3. Drag and drop the `.xpi` file into Firefox.

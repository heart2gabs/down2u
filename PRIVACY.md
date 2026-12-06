# Privacy Policy — down2u & down2u Companion

**Last updated:** December 6, 2026

**down2u** (the Windows desktop application) and **down2u Companion** (the browser extension for Microsoft Edge, Chromium browsers, and Mozilla Firefox) are built to be 100% local and private.

## Data Collection

- **Zero personal data collected:** Neither the desktop app nor the browser extension collects, logs, sells, or transmits personal information, browsing history, analytics, crash reports, or usage telemetry to any developer or third-party server.
- **No accounts or tracking:** No sign-in, cookies, advertising SDKs, or remote scripts are used.

## How the Browser Extension Works

- **Compatible sites only:** The floating download picker only activates on explicitly supported video sites declared in `manifest.json`.
- **Local-only communication:** When you interact with the floating button, toolbar popup, keyboard shortcuts, or context menu, the extension communicates exclusively with your own local `down2u` desktop app over the loopback address (`http://127.0.0.1:47291`) to analyze formats, check local download history, display live local queue progress, or enqueue downloads. Nothing is sent to external servers by the extension.
- **Local preference storage:** The extension uses `browser.storage.local` / `chrome.storage.local` solely to store local UI preferences on your device (`showFloatingButton`, `disabledDomains`, `fabPosition`, and `shortcuts`).

## Open Source Verification

All source code for both the desktop application and browser extensions is publicly auditable under the MIT License at:
https://github.com/heart2gabs/down2u

## Contact

For privacy questions or security reports, please open an issue or private Security Advisory on the repository above.

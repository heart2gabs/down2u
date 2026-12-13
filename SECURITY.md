# Security Policy

## Supported Versions

Security fixes are applied to the latest release line on the `main` branch.

*Last reviewed: 2026-12-13 (current release: `2.5.1`, aligned with `Directory.Build.props`).*

| Version | Supported | Notes |
| ------- | --------- | ----- |
| 2.5.x   | Yes       | Active supported release line |
| 2.0.x – 2.4.x | No  | Upgrade to `2.5.x` for all security & integrity fixes |
| 1.x     | No        | End of life; upgrade to `2.5.x` |

## Security & Privacy Guarantees

- **Zero Telemetry & Privacy-First Defaults**: down2u does not collect analytics, crash dumps, browsing history, or user identifiers. Clipboard monitoring (`EnableClipboardMonitor`) and automatic dependency update checks (`AutoCheckDependencyUpdates`) are disabled by default. Optional GitHub release checks (`AutoCheckAppUpdates`) query only the public `heart2gabs/down2u` GitHub Releases endpoint with no identifying tokens and can be turned off in Settings.
- **SSRF & DNS Rebinding Protection**: `PublicNetworkAddress` blocks loopback, link-local, RFC 1918 private, CGNAT, multicast, reserved IPv4/IPv6 ranges (including IPv6 6to4, NAT64, and Teredo prefixes), embedded URL credentials, and internal TLDs (`.local`, `.internal`, `.localhost`, `.home.arpa`). Outbound HTTP connections use a hardened `SocketsHttpHandler` (`UseProxy = false`, `UseCookies = false`, capped redirects) with a `ConnectCallback` that validates every DNS-resolved IP before opening a socket, and `ProcessRunner` pre-validates resolved DNS destinations before launching `yt-dlp` or `gallery-dl`.
- **Hardened Process Execution & Verifiable Supervision**: External tools (`yt-dlp`, `gallery-dl`, `ffmpeg`, `ffprobe`) require explicit, fully qualified executable paths verified by `.sha256` sidecars (preventing `PATH` hijacking), use `ProcessStartInfo.ArgumentList` exclusively with `--` argument separation, escape literal `%` characters in `yt-dlp` output templates, inject `--ignore-config --no-plugin-dirs` into `yt-dlp` and `--ignore-config` into `gallery-dl`, restrict local `ffmpeg` and `ffprobe` operations to `-protocol_whitelist file,pipe`, and bind child processes to a Windows Job Object (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`) with explicit Win32 return-value checks, sanitized degraded-state diagnostics, and managed fallback process-tree termination.
- **Strict SHA-256 Integrity & Reversible Updates (App & Dependencies)**: Both dependency updates (`yt-dlp`, `FFmpeg`, `gallery-dl`) and app self-updates (`AppUpdateService` from `heart2gabs/down2u`) validate official release URLs, verify SHA-256 hashes against official manifests (`SHA2-256SUMS`, `checksums.sha256`, `CHECKSUMS.txt`) in constant time, stage verified sets before atomic swap with rollback recovery, and preserve distribution channel separation (installed vs. portable).
- **Hardened Loopback Browser Companion Bridge**: `CompanionBridgeServer` binds exclusively to `127.0.0.1` (rejecting non-loopback remotes), strictly validates the `Host` header (`127.0.0.1:<port>`) and `Sec-Fetch-*`/`Referer` headers against DNS Rebinding and browser probes, restricts CORS strictly to `chrome-extension://`, `edge-extension://`, and `moz-extension://` origins (blocking web pages), requires the `X-Down2u-Client: extension` header and an origin-bound local pairing session token (`X-Down2u-Token`) for queue, history, analysis, and mutations, enforces a 16 KB body limit, validates every submitted URL with `UrlValidator` + `PublicNetworkAddress`, and validates strict JSON/API-version contracts (`apiVersion >= 2`).
- **Redacted Diagnostic Logs**: Local diagnostic logs scrub full URLs (`[url redacted]`), sensitive headers (`Authorization`, `Cookie`, `Set-Cookie`, `Referer`), query-parameter secrets (`token`, `sig`, `signature`, `key`, `auth`, `secret`, `hdnts`, etc.), Windows drive paths (including spaces and Unicode), user profile directories, and UNC paths both on write and on log export (`ReadRecentLogsAsync`), avoid logging personal media filenames/titles, cap daily file sizes at 10 MB, and automatically rotate after 14 days.

## Reporting a Vulnerability

If you discover a security vulnerability, please **do not** open a public issue with exploit details.

Instead, report it privately via **GitHub Security Advisories** ("Security" → "Report a vulnerability" on the repository page) with:
1. Affected component and version.
2. Clear reproduction steps or proof of concept.
3. Potential impact and any suggested remediation.

We will acknowledge reports promptly and work on a verified fix before public disclosure.

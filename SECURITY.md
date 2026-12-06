# Security Policy

## Supported Versions

Security fixes are applied to the latest release on the `main` branch.

| Version | Supported |
| ------- | --------- |
| 2.0.x   | Yes       |
| 1.x     | Security fixes moved to 2.0.x |

## Security & Privacy Guarantees

- **Zero Telemetry & Privacy-First Defaults**: down2u does not collect analytics, crash dumps, browsing history, or user identifiers. Clipboard monitoring (`EnableClipboardMonitor`) and automatic dependency update checks (`AutoCheckDependencyUpdates`) are disabled by default. Optional GitHub release checks (`AutoCheckAppUpdates`) query only the public `heart2gabs/down2u` GitHub Releases endpoint with no identifying tokens and can be turned off in Settings.
- **SSRF & DNS Rebinding Protection**: `PublicNetworkAddress` blocks loopback, link-local, RFC 1918 private, CGNAT, multicast, reserved IPv4/IPv6 ranges (including IPv6 6to4, NAT64, and Teredo prefixes), embedded URL credentials, and internal TLDs (`.local`, `.internal`, `.localhost`, `.home.arpa`). Outbound HTTP connections use a hardened `SocketsHttpHandler` (`UseProxy = false`, `UseCookies = false`, capped redirects) with a `ConnectCallback` that validates every DNS-resolved IP before opening a socket, and `ProcessRunner` pre-validates resolved DNS destinations before launching `yt-dlp`.
- **Hardened Process Execution & Zero Command Injection**: External tools (`yt-dlp`, `ffmpeg`, `ffprobe`) require explicit, fully qualified executable paths (preventing `PATH` hijacking), use `ProcessStartInfo.ArgumentList` exclusively with `--` argument separation, escape literal `%` characters in `yt-dlp` output templates, inject `--ignore-config --no-plugin-dirs` into `yt-dlp`, restrict local `ffmpeg` and `ffprobe` operations to `-protocol_whitelist file,pipe`, and bind child processes to a Windows Job Object (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`).
- **Strict SHA-256 Integrity (App & Dependencies)**: Both dependency updates (`yt-dlp`, `FFmpeg`) and app self-updates (`AppUpdateService` from `heart2gabs/down2u`) validate official GitHub release download URLs and verify SHA-256 hashes against official manifests (`SHA2-256SUMS`, `checksums.sha256`, `CHECKSUMS.txt`) before execution. `DependencyManager` verifies the actual SHA-256 hash of every managed/bundled/custom binary against its `.sha256` sidecar in constant time with no implicit `PATH` fallback.
- **Hardened Loopback Browser Companion Bridge**: `CompanionBridgeServer` binds exclusively to `127.0.0.1` (rejecting non-loopback remotes), strictly validates the `Host` header (`127.0.0.1:<port>`) and `Sec-Fetch-*`/`Referer` headers against DNS Rebinding and browser probes, restricts CORS strictly to `chrome-extension://`, `edge-extension://`, and `moz-extension://` origins (blocking web pages), requires the `X-Down2u-Client: extension` header against CSRF, enforces a 16 KB body limit, and validates every submitted URL with `UrlValidator` + `PublicNetworkAddress`.
- **Redacted Diagnostic Logs**: Local diagnostic logs scrub user paths on all drives, full URLs (`[url redacted]`), sensitive query parameters (`token`, `sig`, `signature`, `key`, `auth`, `secret`), and HTTP headers (`Authorization`, `Cookie`, `Set-Cookie`), cap daily file sizes at 10 MB, and automatically rotate after 14 days.

## Reporting a Vulnerability

If you discover a security vulnerability, please **do not** open a public issue with exploit details.

Instead, report it privately via **GitHub Security Advisories** ("Security" → "Report a vulnerability" on the repository page) with:
1. Affected component and version.
2. Clear reproduction steps or proof of concept.
3. Potential impact and any suggested remediation.

We will acknowledge reports promptly and work on a verified fix before public disclosure.

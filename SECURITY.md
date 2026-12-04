# Security Policy

## Supported Versions

Security fixes are applied to the latest release on the `main` branch.

| Version | Supported |
| ------- | --------- |
| 1.0.x   | Yes       |

## Security & Privacy Guarantees

- **Zero Telemetry & Silent Startup**: down2u does not collect analytics, crash dumps, browsing history, or user identifiers. Automatic startup update checks (`AutoCheckDependencyUpdates`) are disabled by default so zero background network calls are made on launch unless opted in.
- **SSRF & DNS Rebinding Protection**: `PublicNetworkAddress` blocks loopback, link-local, RFC 1918 private, CGNAT, multicast, reserved IPv4/IPv6 ranges, and internal TLDs (`.local`, `.internal`, `.localhost`, `.home.arpa`). Outbound HTTP connections use a hardened `SocketsHttpHandler` (`UseProxy = false`, `UseCookies = false`, capped redirects) with a `ConnectCallback` that validates every DNS-resolved IP before opening a socket, and `ProcessRunner` pre-validates resolved DNS destinations before launching `yt-dlp`.
- **Hardened Process Execution & Zero Command Injection**: External tools (`yt-dlp`, `ffmpeg`, `ffprobe`) require explicit, fully qualified executable paths (preventing `PATH` hijacking), use `ProcessStartInfo.ArgumentList` exclusively with `--` argument separation, inject `--ignore-config --no-plugin-dirs` into `yt-dlp`, restrict local `ffmpeg` conversions to `-protocol_whitelist file,pipe`, and bind child processes to a Windows Job Object (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`).
- **Strict SHA-256 Dependency Integrity**: `DependencyManager` only resolves verified binaries with recorded `.sha256` sidecars (requiring a co-located `ffmpeg.exe` + `ffprobe.exe` pair, with no `PATH` fallback). Updates refuse missing manifests, validate official GitHub release origins (`yt-dlp/yt-dlp` and `yt-dlp/FFmpeg-Builds`), reject ambiguous/invalid checksums, enforce zip-bomb extraction limits, and write binaries + `.sha256` sidecars atomically.
- **Redacted Diagnostic Logs**: Local diagnostic logs scrub user paths, full URLs (`[url redacted]`), sensitive query parameters (`token`, `sig`, `key`, `auth`), and HTTP headers (`Authorization`, `Cookie`, `Set-Cookie`), and automatically rotate after 14 days.

## Reporting a Vulnerability

If you discover a security vulnerability, please **do not** open a public issue with exploit details.

Instead, report it privately via **GitHub Security Advisories** ("Security" → "Report a vulnerability" on the repository page) with:
1. Affected component and version.
2. Clear reproduction steps or proof of concept.
3. Potential impact and any suggested remediation.

We will acknowledge reports promptly and work on a verified fix before public disclosure.

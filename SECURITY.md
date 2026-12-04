# Security Policy

## Supported Versions

Security fixes are applied to the latest release on the `main` branch.

| Version | Supported |
| ------- | --------- |
| 1.0.x   | Yes       |

## Security & Privacy Guarantees

- **Zero Telemetry**: down2u does not collect analytics, crash dumps, browsing history, or user identifiers.
- **Zero Command Injection**: External tools (`yt-dlp`, `ffmpeg`, `ffprobe`) are always invoked using `ProcessStartInfo.ArgumentList` with explicit `--` argument separation and strict URL validation (`UrlValidator`).
- **SHA-256 Verified Updates**: Dependency updates downloaded through `DependencyManager` are fetched exclusively from official GitHub releases (`yt-dlp/yt-dlp` and `yt-dlp/FFmpeg-Builds`) and cryptographically verified via SHA-256 before atomic replacement.
- **Process Isolation**: Child processes are bound to a Windows Job Object (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`) to prevent orphaned background processes.
- **Sanitized Logs**: Local diagnostic logs scrub user paths and sensitive query parameters (`token`, `sig`, `key`, `auth`, etc.) and automatically rotate after 14 days.

## Reporting a Vulnerability

If you discover a security vulnerability, please **do not** open a public issue with exploit details.

Instead, report it privately via **GitHub Security Advisories** ("Security" → "Report a vulnerability" on the repository page) with:
1. Affected component and version.
2. Clear reproduction steps or proof of concept.
3. Potential impact and any suggested remediation.

We will acknowledge reports promptly and work on a verified fix before public disclosure.

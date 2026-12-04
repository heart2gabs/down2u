# Contributing to down2u

Thank you for your interest in contributing to **down2u**!

## Core Principles

- **Native & Lightweight**: Keep the app 100% native Windows WPF + .NET 10 (no Electron, WebView wrappers, or heavy external runtime dependencies).
- **Local & Private**: Never introduce analytics, telemetry, tracking, ads, or external backend servers.
- **Public & Authorized Media Only**: Never add DRM bypass, paywall circumvention, CAPTCHA solvers, or credential scraping.
- **Honest UX**: Never display fake speeds, upscaled resolutions, or misleading states.

## Local Development Setup

### Prerequisites
- Windows 10 (2004+) or Windows 11
- [.NET 10 SDK (LTS)](https://dotnet.microsoft.com/download/dotnet/10.0)
- Optional (for building the Windows `.exe` installer): [Inno Setup 6](https://jrsoftware.org/isinfo.php)

### Build & Run
```powershell
# Restore and build the full solution
dotnet build UniversalVideoDownloader.slnx -c Release

# Run unit & infrastructure tests (fast, offline-friendly)
dotnet test UniversalVideoDownloader.slnx -c Release --filter "Category!=LiveE2E"

# Run the complete test suite including live E2E YouTube + FFprobe verification
dotnet test UniversalVideoDownloader.slnx -c Release

# Launch the app
dotnet run --project src/UniversalVideoDownloader.App/UniversalVideoDownloader.App.csproj
```

## Project Layout

- `src/UniversalVideoDownloader.Core` — Pure domain models, enums, interfaces, validation, format selection, and error classification.
- `src/UniversalVideoDownloader.Infrastructure` — Modular media extractors, `DownloadManager`, SQLite repositories, process/job management, dependency SHA-256 verifier, and GPU probe.
- `src/UniversalVideoDownloader.App` — Native WPF UI, themes (`DarkTheme.xaml`, `LightTheme.xaml`), embedded Geist typography, localization (`pt-BR`, `en-US`, `es-ES`), ViewModels, and Windows shell services.
- `tests/UniversalVideoDownloader.Tests` — Automated unit, SQLite persistence, security, hardware probe, and live E2E tests.
- `installer/` — Portable PowerShell release packager, vector icon generator (`generate-icon.ps1`), and Inno Setup script (`down2u.iss`).

## Adding a New Public Extractor

1. Implement `IMediaExtractor` in `src/UniversalVideoDownloader.Infrastructure/Extractors/`.
2. Register the extractor in `App.xaml.cs` with an appropriate priority order.
3. Add platform metadata in `PlatformRegistry.cs`.
4. Add unit tests in `tests/UniversalVideoDownloader.Tests/` and update `docs/PLATFORM_COMPATIBILITY.md`.

## Submitting a Pull Request

1. Fork the repository and create a descriptive branch from `main`.
2. Ensure `dotnet build -c Release` succeeds with **0 warnings** and tests pass.
3. For UI changes, verify both **Dark** and **Light** themes and avoid hardcoded colors (`DynamicResource` brushes only).
4. Open a Pull Request describing the motivation and verification steps.

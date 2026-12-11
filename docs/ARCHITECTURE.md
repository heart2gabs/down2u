# down2u — Arquitetura Técnica

## 1. Visão Geral

O **down2u** (*From the internet, straight to you.*) é um aplicativo nativo para Windows 10 (2004+) e Windows 11 construído em **C# / .NET 10 LTS** com **WPF** e padrão **MVVM** (`CommunityToolkit.Mvvm`).

Não utiliza Electron, WebView2 ou wrappers HTML. Toda a interface é renderizada nativamente em WPF com efeitos **Mica** (DWM `DWMWA_SYSTEMBACKDROP_TYPE`), controles de janela customizados com suporte nativo a **Windows 11 Snap Layouts** (`HTMAXBUTTON`), tipografia **Geist** embarcada e integração direta com o sistema operacional.

## 2. Estrutura de Projetos

```text
UniversalVideoDownloader.slnx
├── src/
│   ├── UniversalVideoDownloader.Core/
│   │   ├── Enums/             # Qualidades, containers, codecs, presets de conversão, status, erros
│   │   ├── Interfaces/        # Contratos desacoplados (IMediaExtractor, IDownloadManager, ILocalMediaConverterService, etc.)
│   │   ├── Models/            # Entidades de domínio, AppSettings, MediaAnalysisResult, LocalConversionRequest
│   │   └── Services/          # PlatformRegistry, UrlValidator, FilenameSanitizer, FormatSelectionEngine, ErrorClassifier, LaunchArgumentsParser, HistoryExporter, MediaInspectorFormatter
│   ├── UniversalVideoDownloader.Infrastructure/
│   │   ├── Companion/         # CompanionBridgeServer (HTTP local 127.0.0.1 para extensão Chromium/Firefox)
│   │   ├── Dependencies/      # DependencyManager (GitHub releases + validação SHA-256 em tempo constante)
│   │   ├── Downloads/         # DownloadManager (prioridade, limite de velocidade ao vivo) + YtDlpArgumentBuilder (idiomas, cover art, remux/recode/HWAccel)
│   │   ├── Extractors/        # Cadeia modular: ThreadsExtractor, KwaiExtractor, YtDlpExtractor, PublicMediaFallbackExtractor
│   │   ├── Logging/           # DiagnosticsLogger (rotação 14 dias + sanitização de caminhos/segredos)
│   │   ├── Media/             # LocalMediaConverterService (offline FFmpeg/FFprobe), HardwareAccelerationDetector (probe real), ThumbnailCache
│   │   ├── ProcessManagement/ # ProcessRunner (ArgumentList seguro + PYTHONUNBUFFERED) + WindowsJobObject
│   │   ├── Updates/           # AppUpdateService (auto-atualizador GitHub Releases com verificação SHA-256)
│   │   └── Storage/           # AppPaths (portátil/instalado), SettingsService (export/import JSON + pastas recentes/favoritas), StorageMaintenanceService, SQLite (WAL)
│   └── UniversalVideoDownloader.App/
│       ├── Assets/            # app.ico (DIB 16–128px + PNG 256px), logo.png e logo-mark.png transparente
│       ├── Converters/        # Conversores WPF reutilizáveis (com cache LRU de thumbnails)
│       ├── Resources/         # Fontes Geist embarcada + Localização dinâmica (pt-BR, en-US, es-ES)
│       ├── Services/          # ThemeManager + Mica, TrayIcon, NotificationService, ClipboardMonitor, WindowsStartupService (Run + menu HKCU opt-in), FileDragOutHelper, ShellService (Explorer + FileDrop clipboard)
│       ├── Themes/            # DarkTheme.xaml, LightTheme.xaml, ControlStyles.xaml
│       ├── ViewModels/        # Main, Home, Downloads, History, Converter, Settings
│       └── Views/             # MainWindow (shell contínuo + modal FFprobe + overlays) + 5 views nativas
└── tests/
    └── UniversalVideoDownloader.Tests/ # Testes unitários, integração SQLite, segurança, IPC, conversão FFmpeg local e E2E real com FFprobe
```

## 3. Arquitetura Modular de Extratores

O `MediaAnalysisService` executa extratores ordenados por prioridade (`IMediaExtractor`):

1. **Prioridade 5 — Extratores públicos dedicados**:
   - `ThreadsExtractor`: analisa páginas públicas e embeds do Threads (`threads.net` / `threads.com`), suportando vídeos, imagens e carrosséis sem exigir login.
   - `KwaiExtractor`: resolve links curtos (`s.kw.ai`, `k.kwai.com`) e extrai fluxos MP4 públicos expostos na página.
2. **Prioridade 10 — `YtDlpExtractor`**:
   - Suporta mais de 1.750 extratores nativos do `yt-dlp`, playlists (`--flat-playlist`), legendas, miniaturas, múltiplos codecs e fluxos públicos sem marca-d'água quando oferecidos pela plataforma.
   - Inclui fallback automático para `player.vimeo.com/video/<id>` em vídeos públicos do Vimeo cujo cliente web solicite login.
3. **Prioridade 20 — `PublicMediaFallbackExtractor`**:
   - Atua como fallback para posts sem vídeo ou galerias de imagem/GIF: API pública oficial do Bluesky (`public.api.bsky.app` para imagens e HLS), JSON público do Reddit e OpenGraph público.

Para adicionar uma nova plataforma no futuro, basta registrar uma nova classe implementando `IMediaExtractor` em `App.xaml.cs` e adicioná-la ao `PlatformRegistry`.

## 4. Pipeline de Downloads, Resiliência e Segurança

- **Controle de processos sem vazamentos**: Todos os processos filhos (`yt-dlp`, `ffmpeg`, `ffprobe`) são anexados a um **Windows Job Object** (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`). Mesmo em encerramento abrupto, nenhum processo órfão permanece ativo.
- **Proteção contra Command Injection**: `ProcessRunner` usa exclusivamente `ProcessStartInfo.ArgumentList` e separa argumentos de usuário com `--` antes de qualquer URL. `UrlValidator` bloqueia esquemas não-HTTP(S), caracteres de controle, opções CLI (`-`) e endereços loopback/link-local.
- **Telemetria de progresso em tempo real**: O `YtDlpArgumentBuilder` combina `--progress`, `--no-color`, `--progress-delta 0.25` e `PYTHONUNBUFFERED=1`, lendo progresso contínuo tanto de `stdout` quanto de `stderr` com cálculo preciso a partir de bytes transferidos.
- **Sem upscaling artificial**: `FormatSelectionEngine.GetAvailableQualityPresets` limita as opções exibidas à resolução real da mídia analisada e informa de forma transparente quando uma combinação exige recodificação via FFmpeg versus remux/cópia direta sem perda.
- **Aceleração por hardware validada**: `HardwareAccelerationDetector` executa um teste real de 1 frame sintético em `h264_nvenc`, `h264_amf` e `h264_qsv`, ativando apenas encoders realmente funcionais na GPU do usuário, com fallback automático para CPU (`libx264`/`libx265`).
- **Persistência SQLite WAL**: Histórico (`DownloadHistory`) e fila (`DownloadQueue`) são armazenados localmente em SQLite (`PRAGMA journal_mode=WAL`), recuperando downloads interrompidos em estado `Pausado` ao reiniciar o aplicativo, mantendo arquivos `.part` para retomada via `--continue` / HTTP `Range`.
- **Integridade das atualizações**: `DependencyManager` baixa binários apenas dos repositórios oficiais (`yt-dlp/yt-dlp` e `yt-dlp/FFmpeg-Builds`) e valida o hash **SHA-256** em tempo constante antes da substituição atômica.

## 5. Conversor Local Offline, IPC de Instância Única e Integração Windows

- **Conversor e Inspetor 100% Offline (`LocalMediaConverterService`)**: Todas as invocações locais de `ffmpeg.exe` e `ffprobe.exe` aplicam `-protocol_whitelist file,pipe`, gravação atômica via arquivo temporário isolado e fallback automático de GPU para CPU. Suporta compressão por tamanho-alvo (Discord/WhatsApp/MB customizado), recorte In/Out (Lossless Trim ou combinado com qualquer preset), preparação para editores (`HDR → SDR BT.709 + CFR`), normalização `-14 LUFS` (EBU R128), redimensionamento sem upscaling, concatenação de clipes (demuxer lossless com fallback normalizado) e captura limpa de frame (PNG/JPG).
- **Instância Única via Named Pipe IPC (`LaunchArgumentsParser` + `App`)**: Um `NamedPipeServerStream` restrito a `PipeOptions.CurrentUserOnly` encaminha argumentos de protocolo (`down2u://?url=...`), URLs diretas e `--convert "<caminho>"` para a janela já aberta sem abrir instâncias duplicadas.
- **Integração Explorer Opt-In (`WindowsStartupService`)**: O item de menu de contexto *"Converter com down2u"* é opcional (desligado por padrão) e grava apenas chaves per-user em `HKCU\Software\Classes\SystemFileAssociations\<ext>\shell\down2uConvert` (sem privilégios administrativos), com remoção automática ao desativar o toggle ou desinstalar via `down2u.iss`.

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
│   │   ├── Dependencies/      # DependencyManager (GitHub/Codeberg releases + validação SHA-256 em tempo constante, incluindo gallery-dl sob demanda)
│   │   ├── Downloads/         # DownloadManager (prioridade, limite ao vivo, pós-processamento áudio/tags/LUFS/letras/imagens, ZIP e rastreamento RSS) + YtDlpArgumentBuilder
│   │   ├── Extractors/        # Cadeia modular: ThreadsExtractor, KwaiExtractor, DirectImageExtractor, RssPodcastExtractor (+ RssSubscriptionService), YtDlpExtractor, GalleryDlExtractor, PublicMediaFallbackExtractor
│   │   ├── Logging/           # DiagnosticsLogger (rotação 14 dias + sanitização de caminhos/segredos)
│   │   ├── Media/             # LocalMediaConverterService (offline FFmpeg/FFprobe), LocalImageProcessingService (offline Magick.NET-Q8), AudioMetadataService (offline TagLibSharp), AudioWaveformService (FFmpeg PCM pipe O(1)), HardwareAccelerationDetector, ThumbnailCache
│   │   ├── ProcessManagement/ # ProcessRunner (ArgumentList seguro, streaming binário stdout, --ignore-config para gallery-dl, pré-validação DNS SSRF, PYTHONUNBUFFERED) + WindowsJobObject
│   │   ├── Updates/           # AppUpdateService (auto-atualizador GitHub Releases com verificação SHA-256)
│   │   └── Storage/           # AppPaths (portátil/instalado), SettingsService (export/import JSON + pastas recentes/favoritas), StorageMaintenanceService, SQLite (WAL + migrações v2.1 + tabelas RssFeeds/RssEpisodes v2.2)
│   └── UniversalVideoDownloader.App/
│       ├── Assets/            # app.ico (DIB 16–128px + PNG 256px), logo.png e logo-mark.png transparente
│       ├── Controls/          # VirtualizingTilePanel (grade virtualizada de galerias) e WaveformControl (forma de onda nativa WPF com seek e faixa In/Out)
│       ├── Converters/        # Conversores WPF reutilizáveis (com cache LRU de thumbnails)
│       ├── Resources/         # Fontes Geist embarcada + Localização dinâmica (pt-BR, en-US, es-ES)
│       ├── Services/          # ThemeManager + Mica, TrayIcon, NotificationService, ClipboardMonitor, WindowsStartupService (Run + menu HKCU opt-in), FileDragOutHelper, ShellService (Explorer + FileDrop clipboard)
│       ├── Themes/            # DarkTheme.xaml, LightTheme.xaml, ControlStyles.xaml
│       ├── ViewModels/        # Main, Home, Downloads, History, Converter, Settings
│       └── Views/             # MainWindow (shell contínuo + modal FFprobe/Magick.NET + overlays) + 5 views nativas
└── tests/
    └── UniversalVideoDownloader.Tests/ # Testes unitários, integração SQLite, segurança, IPC, conversão FFmpeg local e E2E real com FFprobe
```

## 3. Arquitetura Modular de Extratores

O `MediaAnalysisService` executa extratores ordenados por prioridade (`IMediaExtractor`) e adapta o roteamento conforme a intenção opcional informada pelo usuário (`MediaCategory`: `Auto`, `Video`, `Audio`, `Image`):

1. **Prioridade 5 — Extratores públicos dedicados**:
   - `ThreadsExtractor`: analisa páginas públicas e embeds do Threads (`threads.net` / `threads.com`), suportando vídeos, imagens e carrosséis sem exigir login.
   - `KwaiExtractor`: resolve links curtos (`s.kw.ai`, `k.kwai.com`) e extrai fluxos MP4 públicos expostos na página.
2. **Prioridade 8 — `DirectImageExtractor` & `RssPodcastExtractor`**:
   - `DirectImageExtractor`: identifica URLs diretas de imagem/GIF (`.jpg`, `.jpeg`, `.png`, `.webp`, `.avif`, `.gif`, `.bmp`, `.tiff`, `.heic` e hosts CDN conhecidos) via `HEAD` HTTP seguro (`Content-Type` + `Content-Length`) sem acionar processos externos.
   - `RssPodcastExtractor` *(priorizado quando intenção = `Áudio`; ignorado quando intenção = `Vídeo`)*: detecta feeds RSS 2.0 e Atom 1.0 (extensão `.rss`/`.xml`/`.atom`, hosts conhecidos ou `HEAD Content-Type: application/rss+xml` / `application/atom+xml`) com `XmlReaderSettings` endurecido (`DtdProcessing.Prohibit`, `XmlResolver = null`, limite de 10 MB) e validação SSRF (`UrlValidator.Validate`) em cada `<enclosure>` e capa. Em conjunto com `RssSubscriptionService` e as tabelas SQLite `RssFeeds`/`RssEpisodes`, permite acompanhar podcasts localmente com verificação sob demanda (auto-check desativado por padrão).
3. **Prioridade 10 — `YtDlpExtractor`**:
   - Suporta mais de 1.750 extratores nativos do `yt-dlp`, playlists (`--flat-playlist`), legendas, miniaturas, múltiplos codecs e fluxos públicos sem marca-d'água quando oferecidos pela plataforma.
   - Inclui fallback automático para `player.vimeo.com/video/<id>` em vídeos públicos do Vimeo cujo cliente web solicite login.
4. **Prioridade 15 — `GalleryDlExtractor`** *(priorizado sobre `YtDlpExtractor` quando intenção = `Imagem`)*:
   - Executa o binário opcional `gallery-dl.exe --ignore-config --dump-json --range 1-(N+1)` sob `WindowsJobObject`, com paginação ("Carregar mais"), cancelamento limpo e suporte a galerias homogêneas ou carrosséis mistos (imagem/GIF/vídeo) em Pixiv, Flickr, DeviantArt, Instagram, Pinterest, X, Reddit, Tumblr, Bluesky e Threads.
   - Quando `gallery-dl.exe` ainda não está instalado, o `MediaAnalysisService` sinaliza uma recomendação discreta (`GalleryDlRecommended`) ou erro acionável (`Error_MissingGalleryDl`) para instalação sob demanda em 1 clique.
5. **Prioridade 20 — `PublicMediaFallbackExtractor`**:
   - Atua como fallback para posts sem vídeo ou galerias de imagem/GIF: API pública oficial do Bluesky (`public.api.bsky.app` para imagens e HLS), JSON público do Reddit e OpenGraph público.

Para adicionar uma nova plataforma no futuro, basta registrar uma nova classe implementando `IMediaExtractor` em `App.xaml.cs` e adicioná-la ao `PlatformRegistry`.

## 4. Pipeline de Downloads, Resiliência e Segurança

- **Controle de processos sem vazamentos**: Todos os processos filhos (`yt-dlp`, `gallery-dl`, `ffmpeg`, `ffprobe`) são anexados a um **Windows Job Object** (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`). Mesmo em encerramento abrupto, nenhum processo órfão permanece ativo.
- **Proteção contra Command Injection e SSRF**: `ProcessRunner` usa exclusivamente `ProcessStartInfo.ArgumentList`, separa argumentos de usuário com `--` antes de qualquer URL, injeta `--ignore-config` em toda execução do `gallery-dl.exe` e realiza pré-validação DNS SSRF contra endereços privados/loopback/link-local. `UrlValidator` bloqueia esquemas não-HTTP(S), credenciais embutidas, caracteres de controle e opções CLI (`-`).
- **Telemetria de progresso em tempo real**: O `YtDlpArgumentBuilder` combina `--progress`, `--no-color`, `--progress-delta 0.25` e `PYTHONUNBUFFERED=1`, lendo progresso contínuo tanto de `stdout` quanto de `stderr` com cálculo preciso a partir de bytes transferidos.
- **Pós-processamento de imagem e exportação `.zip` por coleção**: `DownloadManager` suporta carrosséis heterogêneos (respeitando `MediaKind` por item), organização segura em subpastas (`Plataforma/Autor/Álbum/Data` via `FilenameSanitizer` com `IsSubPathOf` e teto `MAX_PATH`), conversão/limpeza EXIF atômica pós-download via `ILocalImageProcessingService` e empacotamento opcional de galerias em `.zip` agrupadas por `CollectionGroupId`.
- **Sem upscaling artificial**: `FormatSelectionEngine.GetAvailableQualityPresets` limita as opções exibidas à resolução real da mídia analisada e informa de forma transparente quando uma combinação exige recodificação via FFmpeg versus remux/cópia direta sem perda.
- **Aceleração por hardware validada**: `HardwareAccelerationDetector` executa um teste real de 1 frame sintético em `h264_nvenc`, `h264_amf` e `h264_qsv`, ativando apenas encoders realmente funcionais na GPU do usuário, com fallback automático para CPU (`libx264`/`libx265`).
- **Persistência SQLite WAL (Schema v2.2)**: Histórico (`DownloadHistory`, com `MediaKind`, `OperationType` e `CollectionGroupId` + backfill automático e índices), fila (`DownloadQueue`, com `Priority`, `MediaKind` e `CollectionGroupId`) e podcasts (`RssFeeds` e `RssEpisodes` com `FOREIGN KEY ... ON DELETE CASCADE` e `UNIQUE(FeedId, Guid)`) são criados/migrados de forma idempotente, mantendo 100% de retrocompatibilidade com bancos anteriores.
- **Metadados de Áudio Estruturados, Álbuns & Letras (`AudioMetadataService`, `DownloadManager`, `SubtitleCleaner`)**: Integra `TagLibSharp` v2.3.0 (linkagem dinâmica LGPL-2.1-only) para leitura/gravação offline de tags ID3v2/Vorbis/FLAC/MP4-ALAC/WAV/AIFF/WMA e arte de capa (com normalização WebP/AVIF → JPEG via `Magick.NET` e matriz de capacidades por formato que evita falhas em WAV/WMA). Álbuns detectados (Bandcamp, SoundCloud sets, YouTube Music) são sequenciados automaticamente (`01 - Título`, subpasta `{album}`, `Track`/`TrackCount`), e legendas/letras públicas podem ser exportadas opcionalmente como `.lrc` sincronizado ou `.txt`.
- **Integridade das atualizações**: `DependencyManager` baixa binários apenas dos repositórios oficiais (`yt-dlp/yt-dlp`, `yt-dlp/FFmpeg-Builds` e `mikf/gallery-dl` via Codeberg/GitHub) e valida o hash **SHA-256** em tempo constante antes da substituição atômica + gravação de sidecar `.sha256`.

## 5. Conversores Locais Offline (FFmpeg, Magick.NET & TagLibSharp), Forma de Onda, IPC e Integração Windows

- **Conversor de Vídeo/Áudio 100% Offline (`LocalMediaConverterService`)**: Todas as invocações locais de `ffmpeg.exe` e `ffprobe.exe` aplicam `-protocol_whitelist file,pipe`, gravação atômica via arquivo temporário isolado e fallback automático de GPU para CPU. Suporta 10 formatos de áudio (`MP3`, `M4A`, `AAC`, `WAV`, `FLAC`, `OGG`, `Opus`, `AIFF`, `WMA`, `ALAC`), preservação explícita **Original (sem recodificação)** (`-c:a copy`), aviso discreto de falso lossless, parâmetros finos por codec (**Bitrate/VBR**, **Canais**, **Sample Rate**), normalização EBU R128 configurável (`-14`, `-16`, `-23 LUFS` — também disponível como pós-processamento opcional em downloads `AudioOnly`), compressão por tamanho-alvo (Discord/WhatsApp/MB customizado), recorte In/Out (Lossless Trim ou combinado com qualquer preset), preparação para editores (`HDR → SDR BT.709 + CFR`), redimensionamento sem upscaling, concatenação de clipes e captura limpa de frame (PNG/JPG).
- **Forma de Onda Visual & Prévia de Áudio (`AudioWaveformService`, `WaveformControl`, `HomeView`)**: `AudioWaveformService` decodifica picos de amplitude sob demanda via `FFmpeg` (`-protocol_whitelist file,pipe -vn -ac 1 -ar 4000 -f s16le pipe:1`) com streaming em chunks, bucketing adaptativo em memória **O(1)** (seguro para podcasts de 2h+), cache LRU em memória e cancelamento imediato. O controle WPF nativo `WaveformControl` desenha via `DrawingContext` no mini-preview da `ConverterView` com seek por clique/arraste e destaque visual do intervalo In/Out. Na `HomeView`, streams/enclosures públicos reproduzíveis exibem uma barra discreta **Ouvir prévia** baseada em `MediaPlayer` com liberação limpa de recursos ao trocar de URL, mudar de aba ou minimizar/fechar a janela.
- **Processador de Imagens 100% Offline (`LocalImageProcessingService`)**: Construído com `Magick.NET-Q8` condicional por RID (`Magick.NET-Q8-x64` / `Magick.NET-Q8-arm64`), operando exclusivamente via `FileStream` local (bloqueando esquemas remotos e sintaxe de coders externos), `MagickNET.ResourceLimits` (RAM, largura, altura e área máxima contra *image bombs*) e gravação atômica temporária. Implementa `ProbeImageAsync` (integrado ao modal **Detalhes da mídia**), `ConvertImageAsync` (`JPG`, `PNG`, `WebP`, `AVIF`, `HEIC`, `BMP`, `TIFF`, `ICO`, `GIF`), `CompressImageAsync` (qualidade ou alvo em KB com busca binária) e `ResizeImageAsync` (com proteção *"Não ampliar imagens menores"*).
- **Grade Virtualizada para Galerias (`VirtualizingTilePanel`)**: Painel `VirtualizingPanel` + `IScrollInfo` customizado na `HomeView` para renderizar galerias grandes em grade de miniaturas responsiva sem consumir memória proporcional ao número total de itens, com pré-carregamento limitado de thumbnails (`SemaphoreSlim(4)`).
- **Instância Única via Named Pipe IPC (`LaunchArgumentsParser` + `App`)**: Um `NamedPipeServerStream` restrito a `PipeOptions.CurrentUserOnly` encaminha argumentos de protocolo (`down2u://?url=...`), URLs diretas e `--convert "<caminho>"` para a janela já aberta sem abrir instâncias duplicadas.
- **Integração Explorer Opt-In (`WindowsStartupService`)**: O item de menu de contexto *"Converter com down2u"* é opcional (desligado por padrão) e grava apenas chaves per-user em `HKCU\Software\Classes\SystemFileAssociations\<ext>\shell\down2uConvert` para vídeo, áudio e imagem (sem privilégios administrativos), com remoção automática ao desativar o toggle ou desinstalar via `down2u.iss`.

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
│   │   ├── Services/          # PlatformRegistry, UrlValidator (+ ValidateReferer), HlsStreamHelper, FilenameSanitizer, FormatSelectionEngine, ErrorClassifier, LaunchArgumentsParser, HistoryExporter, MediaInspectorFormatter, BatchRenameEngine
│   ├── UniversalVideoDownloader.Infrastructure/
│   │   ├── Companion/         # CompanionBridgeServer (HTTP local 127.0.0.1 para extensão Chromium/Firefox)
│   │   ├── Dependencies/      # DependencyManager (GitHub/Codeberg releases + validação SHA-256 em tempo constante, incluindo gallery-dl sob demanda)
│   │   ├── Downloads/         # DownloadManager (prioridade, limite ao vivo, pós-processamento áudio/tags/LUFS/letras/imagens, ZIP e rastreamento RSS) + YtDlpArgumentBuilder
│   │   ├── Extractors/        # Cadeia modular: ThreadsExtractor, KwaiExtractor, DirectImageExtractor, RssPodcastExtractor (+ RssSubscriptionService), YtDlpExtractor, GalleryDlExtractor, PublicMediaFallbackExtractor
│   │   ├── Logging/           # DiagnosticsLogger (rotação 14 dias + sanitização de caminhos/segredos)
│   │   ├── Media/             # LocalMediaConverterService (offline FFmpeg/FFprobe + CustomVideo + Batch Frames + Estimativa), LocalImageProcessingService (offline Magick.NET-Q8 + GIF/WebP animado + EXIF), AudioMetadataService (TagLibSharp), VideoMetadataService (FFmpeg lossless copy), AudioWaveformService (FFmpeg PCM pipe O(1)), BatchRenameService, DuplicateFinderService (SHA-256 + dHash), WindowsRecycleBinService (SHFileOperationW), HardwareAccelerationDetector, ThumbnailCache
│   │   ├── ProcessManagement/ # ProcessRunner (ArgumentList seguro, streaming binário stdout, --ignore-config para gallery-dl, pré-validação DNS SSRF em URLs e --referer, PYTHONUNBUFFERED) + WindowsJobObject
│   │   ├── Updates/           # AppUpdateService (auto-atualizador GitHub Releases com verificação SHA-256)
│   │   └── Storage/           # AppPaths (portátil/instalado), SettingsService (export/import JSON v2 versionado + perfis), ProfileService, StorageMaintenanceService, SQLite (WAL + migrações v2.1 + RssFeeds/RssEpisodes v2.2 + MediaProfiles v2.3)
│   └── UniversalVideoDownloader.App/
│       ├── Assets/            # app.ico (DIB 16–128px + PNG 256px), logo.png e logo-mark.png transparente
│       ├── Controls/          # VirtualizingTilePanel (grade virtualizada de galerias) e WaveformControl (forma de onda nativa WPF com seek e faixa In/Out)
│       ├── Converters/        # Conversores WPF reutilizáveis (com cache LRU de thumbnails)
│       ├── Resources/         # Fontes Geist embarcada + Localização dinâmica (pt-BR, en-US, es-ES)
│       ├── Services/          # ThemeManager + Mica, TrayIcon, NotificationService, ClipboardMonitor, WindowsStartupService (Run + menu HKCU Converter/Comprimir opt-in), FileDragOutHelper, ShellService (Explorer + FileDrop clipboard)
│       ├── Themes/            # DarkTheme.xaml, LightTheme.xaml, ControlStyles.xaml
│       ├── ViewModels/        # Main, Home, Downloads, History, Converter, Tools (+ MetadataEditor, BatchRename, DuplicateFinder), MediaViewer, Settings
│       └── Views/             # MainWindow (shell contínuo + modal FFprobe/Magick.NET + MediaViewerOverlay nativo) + 6 views nativas (Home, Downloads, History, Converter, Tools, Settings)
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
- **Persistência SQLite WAL (Schema v2.3)**: Histórico (`DownloadHistory`, com `MediaKind`, `OperationType` e `CollectionGroupId` + backfill automático e índices), fila (`DownloadQueue`, com `Priority`, `MediaKind` e `CollectionGroupId`), podcasts (`RssFeeds` e `RssEpisodes` com `FOREIGN KEY ... ON DELETE CASCADE` e `UNIQUE(FeedId, Guid)`) e perfis personalizados (`MediaProfiles` para escopos `Download` e `Converter`, com backup JSON versionado v2 em `SettingsService` 100% retrocompatível com backups flat da v2.0.5) são criados/migrados de forma idempotente.
- **Streams HLS (`.m3u8` → MP4) & Segurança de `Referer` (`HlsStreamHelper`, `UrlValidator`, `YtDlpExtractor`, `YtDlpArgumentBuilder`, `DownloadManager`)**: Detecta streams HLS por URL (inclusive com *query strings*/tokens temporários) e `Content-Type: application/vnd.apple.mpegurl` / `application/x-mpegurl`, otimiza o download com `--concurrent-fragments 4` e `--fragment-retries 8`, e aplica remux lossless ou fallback de transcodificação para `.mp4`. A opção colapsável **Página de origem (Referer)** valida estritamente a URL via `UrlValidator.ValidateReferer` (bloqueando IPs privados, credenciais e CRLF), pré-valida DNS contra SSRF no `ProcessRunner` e redige `--referer` / `Referer:` no `DiagnosticsLogger`; streams DRM (Widevine/FairPlay/PlayReady/SAMPLE-AES) são recusados de forma transparente via `ErrorClassifier`.
- **Metadados de Áudio Estruturados, Álbuns & Letras (`AudioMetadataService`, `DownloadManager`, `SubtitleCleaner`)**: Integra `TagLibSharp` v2.3.0 (linkagem dinâmica LGPL-2.1-only) para leitura/gravação offline de tags ID3v2/Vorbis/FLAC/MP4-ALAC/WAV/AIFF/WMA e arte de capa (com normalização WebP/AVIF → JPEG via `Magick.NET` e matriz de capacidades por formato que evita falhas em WAV/WMA). Álbuns detectados (Bandcamp, SoundCloud sets, YouTube Music) são sequenciados automaticamente (`01 - Título`, subpasta `{album}`, `Track`/`TrackCount`), e legendas/letras públicas podem ser exportadas opcionalmente como `.lrc` sincronizado ou `.txt`.
- **Integridade das atualizações**: `DependencyManager` baixa binários apenas dos repositórios oficiais (`yt-dlp/yt-dlp`, `yt-dlp/FFmpeg-Builds` e `mikf/gallery-dl` via Codeberg/GitHub) e valida o hash **SHA-256** em tempo constante antes da substituição atômica + gravação de sidecar `.sha256`.

## 5. Conversores Locais Offline (FFmpeg, Magick.NET & TagLibSharp), Forma de Onda, IPC e Integração Windows

- **Conversor Universal & Perfis 100% Offline (`LocalMediaConverterService`, `ProfileService`)**: Todas as invocações locais de `ffmpeg.exe` e `ffprobe.exe` aplicam `-protocol_whitelist file,pipe`, gravação atômica via arquivo temporário isolado e fallback automático de GPU para CPU. Além dos presets rápidos, o modo **Conversão Livre de Vídeo (`CustomVideo`)** suporta saída em `MP4`, `MKV`, `MOV`, `AVI`, `WebM`, `M4V`, `TS`, `WMV` e `GIF` com controle de codec (`Auto`/`H.264`/`H.265`/`VP9`/`AV1`), CRF/CQ, resolução, FPS e codec de áudio; **Estimativa de Tamanho Final** em tempo real antes de converter (vídeo, áudio e imagem); e **Perfis Personalizados** aplicáveis em 1 clique tanto no Conversor quanto na Home. Também suporta 10 formatos de áudio (`MP3`, `M4A`, `AAC`, `WAV`, `FLAC`, `OGG`, `Opus`, `AIFF`, `WMA`, `ALAC`), preservação explícita **Original (sem recodificação)** (`-c:a copy`), aviso discreto de falso lossless, parâmetros finos por codec (**Bitrate/VBR**, **Canais**, **Sample Rate**), normalização EBU R128 configurável (`-14`, `-16`, `-23 LUFS`), compressão por tamanho-alvo, recorte In/Out, preparação para editores (`HDR → SDR BT.709 + CFR`), redimensionamento sem upscaling, concatenação de clipes, captura de frame único e **extração de frames em lote** (`ExtractFramesBatchAsync`).
- **Hub de Ferramentas Locais (`ToolsView`, `MetadataEditorViewModel`, `BatchRenameService`, `DuplicateFinderService`, `WindowsRecycleBinService`)**: Nova aba única `Ferramentas` (`Ctrl+T`) abaixo de `Conversor` com busca instantânea, filtros por categoria e atalhos diretos para o Conversor sem duplicação:
  - **Extrator de Frames em Lote**: intervalo em segundos, FPS ou intervalo In/Out → `PNG`/`JPG`/`WebP` em subpasta dedicada com teto de segurança.
  - **Criador de GIF / WebP Animado (`LocalImageProcessingService.CreateAnimationFromImagesAsync`)**: sequência reordenável de imagens com FPS, largura máxima, repetições e otimização de paleta via `Magick.NET`.
  - **Editor Visual de Metadados & Privacidade**: edição de tags/capa de áudio (`AudioMetadataService.UpdateTags`), tags de vídeo sem recodificar (`VideoMetadataService` com `FFmpeg -c copy -metadata`, preservando original por padrão) e inspeção/limpeza EXIF/IPTC/XMP em lote de imagens com destaque de campos sensíveis (GPS/câmera).
  - **Renomeador em Lote (`BatchRenameEngine` + `BatchRenameService`)**: tokens (`{name}`, `{ext}`, `{index}`, `{date}`, `{width}x{height}`, `{artist}`, `{album}`), localizar/substituir literal ou Regex com timeout anti-ReDoS (250 ms), prévia Antes → Depois com detecção de conflitos, renomeação atômica em 2 fases e **Desfazer último lote**.
  - **Localizador de Duplicatas (`DuplicateFinderService`)**: modo exato em 3 estágios (tamanho → hash parcial 64 KB início+fim → SHA-256 completo, zero falsos positivos) e modo visual de imagens similares via **dHash 64-bit** (`Magick.NET`) + Union-Find com slider de similaridade; remoção estritamente para a **Lixeira do Windows** via Win32 `SHFileOperationW` (`FO_DELETE | FOF_ALLOWUNDO`) com confirmação explícita.
- **Visualizador Integrado Nativo (`MediaViewerOverlay`, `MediaViewerViewModel`)**: Lightbox 100% nativo em WPF (zero WebView) acessível via botão rápido ou tecla `Espaço` em Downloads, Histórico, Conversor e Duplicatas — zoom/ajuste/navegação para imagens e player `MediaElement` (play/pause, seek, volume/mudo e ações rápidas) para vídeo e áudio.
- **Forma de Onda Visual & Prévia de Áudio (`AudioWaveformService`, `WaveformControl`, `HomeView`)**: `AudioWaveformService` decodifica picos de amplitude sob demanda via `FFmpeg` (`-protocol_whitelist file,pipe -vn -ac 1 -ar 4000 -f s16le pipe:1`) com streaming em chunks, bucketing adaptativo em memória **O(1)** (seguro para podcasts de 2h+), cache LRU em memória e cancelamento imediato. O controle WPF nativo `WaveformControl` desenha via `DrawingContext` no mini-preview da `ConverterView` com seek por clique/arraste e destaque visual do intervalo In/Out. Na `HomeView`, streams/enclosures públicos reproduzíveis exibem uma barra discreta **Ouvir prévia** baseada em `MediaPlayer` com liberação limpa de recursos ao trocar de URL, mudar de aba ou minimizar/fechar a janela.
- **Processador de Imagens 100% Offline (`LocalImageProcessingService`)**: Construído com `Magick.NET-Q8` condicional por RID (`Magick.NET-Q8-x64` / `Magick.NET-Q8-arm64`), operando exclusivamente via `FileStream` local (bloqueando esquemas remotos e sintaxe de coders externos), `MagickNET.ResourceLimits` (RAM, largura, altura e área máxima contra *image bombs*) e gravação atômica temporária. Implementa `ProbeImageAsync` (integrado ao modal **Detalhes da mídia**), `ConvertImageAsync` (`JPG`, `PNG`, `WebP`, `AVIF`, `HEIC`, `BMP`, `TIFF`, `ICO`, `GIF`), `CompressImageAsync` (qualidade ou alvo em KB com busca binária), `ResizeImageAsync` (com proteção *"Não ampliar imagens menores"*), `CreateAnimationFromImagesAsync`, `InspectImageMetadataAsync` e `StripImageMetadataAsync`.
- **Grade Virtualizada para Galerias (`VirtualizingTilePanel`)**: Painel `VirtualizingPanel` + `IScrollInfo` customizado na `HomeView` para renderizar galerias grandes em grade de miniaturas responsiva sem consumir memória proporcional ao número total de itens, com pré-carregamento limitado de thumbnails (`SemaphoreSlim(4)`).
- **Instância Única via Named Pipe IPC (`LaunchArgumentsParser` + `App`)**: Um `NamedPipeServerStream` restrito a `PipeOptions.CurrentUserOnly` encaminha argumentos de protocolo (`down2u://?url=...`), URLs diretas, `--convert "<caminho>"` e `--compress "<caminho>"` para a janela já aberta sem abrir instâncias duplicadas.
- **Integração Explorer Opt-In (`WindowsStartupService`)**: Os atalhos de menu de contexto *"Converter com down2u"* (`down2uConvert`) e *"Comprimir com down2u"* (`down2uCompress`) são opcionais (desligados por padrão) e gravam apenas chaves per-user em `HKCU\Software\Classes\SystemFileAssociations\<ext>\shell\` para vídeo, áudio e imagem (sem privilégios administrativos), com remoção automática ao desativar o toggle ou desinstalar via `down2u.iss`.

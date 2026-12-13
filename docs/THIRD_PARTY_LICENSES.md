# Licenças de Terceiros (Third-Party Licenses)

O **down2u** é distribuído sob a licença **MIT** (`LICENSE`) e utiliza ou integra os seguintes componentes open-source oficiais:

## 1. Ferramentas Externas de Mídia (Executadas como Processos Separados)

### yt-dlp
- **Fonte oficial**: https://github.com/yt-dlp/yt-dlp
- **Licença**: Unlicense (Domínio Público)
- **Uso**: Executado como binário externo separado para análise de metadados e download de mídias públicas. Atualizações oficiais verificadas por SHA-256 (`SHA2-256SUMS`).

### gallery-dl (Opcional — Instalado Sob Demanda)
- **Fonte oficial**: https://codeberg.org/mikf/gallery-dl (espelho oficial: https://github.com/mikf/gallery-dl)
- **Licença**: **GNU General Public License v2.0 (GPL-2.0-only)**
- **Uso**: Executado como binário externo separado (`gallery-dl.exe`), baixado **sob demanda** pelo usuário via `DependencyManager` apenas quando desejado para galerias de imagens, carrosséis e perfis públicos. Não é empacotado no instalador base nem vinculado em processo ao código MIT do down2u. Executado com `--ignore-config`, pré-validação DNS anti-SSRF e verificação obrigatória de integridade **SHA-256** (`SHA256SUMS` + sidecar `.sha256`).
- **Aviso GPL**: O binário `gallery-dl.exe` pertence ao projeto `mikf/gallery-dl` sob licença GPL-2.0-only. O código-fonte correspondente está disponível em https://codeberg.org/mikf/gallery-dl.

### FFmpeg e FFprobe (yt-dlp/FFmpeg-Builds)
- **Fonte oficial**: https://github.com/yt-dlp/FFmpeg-Builds / https://ffmpeg.org
- **Licença**: **GNU General Public License v3.0 (GPLv3)** (builds `-gpl` contendo `libx264`, `libx265`, etc.)
- **Uso**: Executados como binários externos separados para mesclagem (remux), extração de áudio, incorporação de legendas/metadados e transcodificação sob demanda.
- **Aviso GPL**: Os binários `ffmpeg.exe` e `ffprobe.exe` distribuídos nos pacotes prontos pertencem ao projeto FFmpeg sob licença GPLv3. O código-fonte correspondente está disponível em https://github.com/yt-dlp/FFmpeg-Builds e https://git.ffmpeg.org/ffmpeg.git.

## 2. Bibliotecas .NET (NuGet) & Tipografia

| Pacote | Versão | Licença | Finalidade |
|---|---|---|---|
| `.NET 10 Runtime / WPF` | 10.0 LTS | MIT | Plataforma e interface gráfica nativa Windows |
| `CommunityToolkit.Mvvm` | 8.4.0 | MIT | Arquitetura MVVM (`ObservableObject`, `RelayCommand`) |
| `Microsoft.Data.Sqlite` | 10.0.0 | MIT | Persistência local do histórico, fila, perfis e catálogo de componentes |
| `Microsoft.ML.OnnxRuntime.Managed` | 1.24.4 | MIT | Bindings gerenciados (.NET IL, ~250 KB, zero binários nativos embutidos) para carregar sob demanda o `onnxruntime.dll` verificado via SHA-256 |
| `SQLitePCLRaw.lib.e_sqlite3` | 2.1.14 | Apache-2.0 / Public Domain (SQLite) | Engine SQLite nativa embarcada (sem vulnerabilidades conhecidas) |
| `Microsoft.Extensions.DependencyInjection` | 10.0.0 | MIT | Injeção de dependências modular |
| `Microsoft.Toolkit.Uwp.Notifications` | 7.1.3 | MIT | Notificações nativas interativas (Toast) do Windows 10/11 |
| `Magick.NET-Q8-x64` / `Magick.NET-Q8-arm64` (`dlemstra/Magick.NET`) | 15.1.2 | Apache-2.0 + ImageMagick License | Processamento e inspeção 100% offline de imagens locais (conversão, compressão, redimensionamento e remoção de EXIF), empacotado por arquitetura alvo (`win-x64` / `win-arm64`) |
| `TagLibSharp` (`mono/taglib-sharp`) | 2.3.0 | **LGPL-2.1-only** | Leitura e gravação 100% offline de tags de áudio (ID3v2, Vorbis, FLAC, MP4/ALAC, WAV, AIFF, WMA) e arte de capa. Distribuído como assembly `.NET` vinculado dinamicamente (`TagLibSharp.dll` com `PublishSingleFile=false`), permitindo substituição livre pelo usuário conforme a LGPL-2.1; código-fonte oficial em https://github.com/mono/taglib-sharp |
| `Geist Font (Vercel)` | 1.9.2 | SIL Open Font License 1.1 (OFL-1.1) | Tipografia nativa embarcada (`Geist` Regular/Medium/SemiBold/Bold) |

## 3. Componentes & Modelos de IA 100% Locais (Opcionais — Instalados Sob Demanda, 0 MB no Instalador Base)

Nenhum dos binários nativos ou pesos de IA abaixo é empacotado no instalador base ou no ZIP portátil do **down2u**. Cada módulo é baixado exclusivamente sob demanda pelo usuário em `%LocalAppData%\down2u\models\` (ou `./data/models/` no modo portátil), validado por **SHA-256 em tempo constante** antes da gravação atômica, e pode ser removido completamente em 1 clique em **Configurações → Componentes & IA**. Modelos com licenças não-comerciais (como `CC-BY-NC`) são explicitamente excluídos.

| Componente / Modelo | Fonte Oficial | Versão / Revisão | Licença | Finalidade |
|---|---|---|---|---|
| **Whisper.cpp (`whisper-cli.exe`)** | https://github.com/ggml-org/whisper.cpp | `b5907` | **MIT** | Transcrição e legendagem offline (`.srt`, `.vtt`, `.txt`) sem Python |
| **Modelos Whisper GGML** (`tiny`, `base`, `small`, `medium`) | https://huggingface.co/ggerganov/whisper.cpp | `ggml-v1` | **MIT** | Pesos multilíngues de reconhecimento de fala (74 MB – 1,43 GB sob demanda) |
| **ONNX Runtime DirectML (`onnxruntime.dll`)** | https://www.nuget.org/packages/Microsoft.ML.OnnxRuntime.DirectML | `1.24.4` | **MIT** | Inferência local acelerada via GPU DirectML (NVIDIA/AMD/Intel) com fallback automático para CPU |
| **U²-Netp (`u2netp.onnx`)** | https://github.com/xuebinqin/U-2-Net / `danielgatis/rembg` `v0.0.0` | `1.0` | **Apache-2.0** | Remoção rápida de fundo em imagens (~4,4 MB) |
| **BiRefNet Lite FP16** (`onnx-community/BiRefNet_lite-ONNX`) | https://huggingface.co/onnx-community/BiRefNet_lite-ONNX | `de15b22b` | **MIT** | Remoção de fundo de alta precisão para cabelos e bordas complexas (~109 MB) |
| **Tesseract OCR 5.5 + Leptonica 1.87** (`TesseractOCR` NuGet) | https://github.com/tesseract-ocr/tesseract | `5.5.5` (`5.5.8`) | **Apache-2.0** + BSD-2-Clause (Leptonica) | Reconhecimento óptico de texto (OCR) offline em imagens |
| **Tesseract `tessdata_fast`** (`por`, `eng`, `spa`, `fra`, `deu`, `ita`) | https://github.com/tesseract-ocr/tessdata_fast | `87416418` | **Apache-2.0** | Pacotes rápidos de idioma para OCR offline (~1,1–4,1 MB/idioma) |
| **Real-ESRGAN (`realesrgan-ncnn-vulkan`)** | https://github.com/xinntao/Real-ESRGAN | `v0.2.5.0` | **BSD-3-Clause** / **MIT** | Upscale local 2× / 4× via GPU Vulkan (modelos geral e ilustração/anime) |
| **DeepFilterNet3 (`deep-filter.exe`)** | https://github.com/Rikorose/DeepFilterNet | `v0.5.6` | **MIT** / **Apache-2.0** | Binário nativo Rust sem Python para redução de ruído de voz em 48 kHz *(aprovado no Spike Técnico v2.4)* |

> **Nota do Spike Técnico (`Demucs`):** A separação de voz/instrumental (`Demucs`) foi avaliada e mantida fora da v2.4 (decisão *No-Go*) por exigir PyTorch/Python (~2 GB+) na distribuição oficial ou depender de exports comunitários não oficiais sem declaração clara de licença (`NOASSERTION`).

## 4. APIs Nativas do Windows (`v2.5` — 0 MB de Dependências Externas)

O módulo opcional de **Captura de Tela & Gravação Nativa (`v2.5`)** não adiciona nenhuma biblioteca NuGet ou binário externo ao instalador:
- **`Windows.Graphics.Capture` + Direct3D 11 + Win32 (`DWM`, `GDI`, `RegisterHotKey`, `SetWindowDisplayAffinity`)**: APIs embutidas no Windows 10 2004+ e Windows 11 (`net10.0-windows10.0.19041.0`) para captura multi-monitor com DPI misto, conversão HDR → SDR e exclusão das janelas HUD do próprio down2u (`WDA_EXCLUDEFROMCAPTURE`).
- **Windows Core Audio (`WASAPI` Loopback & Microfone)**: Interop COM nativo direto (`IMMDeviceEnumerator`, `IAudioClient`, `IAudioCaptureClient`) sem dependências de terceiros, ativado estritamente durante gravações ativas.
- **Composição, Anotações, Ocultação Irreversível & Beautiful Screenshot**: Processamento raster local reutilizando `Magick.NET-Q8` já embutido desde a `v2.1` + `LocalOcrService` (`Tesseract 5.5` sob demanda da `v2.4`).

## 5. Extensão `down2u Companion` v3.0 & Detector Universal de Streams (100% Clean-Room MIT)

- **Implementação própria sob licença MIT**: Toda a extensão `down2u Companion` v3.0 (`extension/down2u-companion` para Chromium/Edge e `extension/down2u-companion-firefox` para Firefox 140+), incluindo o motor de detecção universal de streams via rede (`stream-detector.js`), interface de popup/painel lateral (`popup.js`, `sidepanel.html`), página de opções (`options.html`/`options.js`), geradores de comandos CLI sanitizados e catálogo trilíngue (`i18n.js`), foi implementada de forma **100% clean-room sob licença MIT**, sem incorporação de código-fonte de terceiros ou código sob licença `MPL-2.0`.

## 6. Ferramenta de Empacotamento

### Inno Setup 6
- **Fonte oficial**: https://jrsoftware.org/isinfo.php
- **Licença**: Inno Setup License (uso livre comercial e não comercial)
- **Uso**: Geração do instalador nativo do Windows com suporte a desinstalação limpa e instalação por usuário (sem exigir privilégios administrativos).

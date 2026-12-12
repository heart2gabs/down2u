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
| `Microsoft.Data.Sqlite` | 10.0.0 | MIT | Persistência local do histórico e recuperação da fila |
| `SQLitePCLRaw.lib.e_sqlite3` | 2.1.14 | Apache-2.0 / Public Domain (SQLite) | Engine SQLite nativa embarcada (sem vulnerabilidades conhecidas) |
| `Microsoft.Extensions.DependencyInjection` | 10.0.0 | MIT | Injeção de dependências modular |
| `Microsoft.Toolkit.Uwp.Notifications` | 7.1.3 | MIT | Notificações nativas interativas (Toast) do Windows 10/11 |
| `Magick.NET-Q8-x64` / `Magick.NET-Q8-arm64` (`dlemstra/Magick.NET`) | 15.1.2 | Apache-2.0 + ImageMagick License | Processamento e inspeção 100% offline de imagens locais (conversão, compressão, redimensionamento e remoção de EXIF), empacotado por arquitetura alvo (`win-x64` / `win-arm64`) |
| `TagLibSharp` (`mono/taglib-sharp`) | 2.3.0 | **LGPL-2.1-only** | Leitura e gravação 100% offline de tags de áudio (ID3v2, Vorbis, FLAC, MP4/ALAC, WAV, AIFF, WMA) e arte de capa. Distribuído como assembly `.NET` vinculado dinamicamente (`TagLibSharp.dll` com `PublishSingleFile=false`), permitindo substituição livre pelo usuário conforme a LGPL-2.1; código-fonte oficial em https://github.com/mono/taglib-sharp |
| `Geist Font (Vercel)` | 1.9.2 | SIL Open Font License 1.1 (OFL-1.1) | Tipografia nativa embarcada (`Geist` Regular/Medium/SemiBold/Bold) |

## 3. Ferramenta de Empacotamento

### Inno Setup 6
- **Fonte oficial**: https://jrsoftware.org/isinfo.php
- **Licença**: Inno Setup License (uso livre comercial e não comercial)
- **Uso**: Geração do instalador nativo do Windows com suporte a desinstalação limpa e instalação por usuário (sem exigir privilégios administrativos).

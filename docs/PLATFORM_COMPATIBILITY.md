# Matriz de Compatibilidade de Plataformas (Verificação Real)

> **Princípio de Transparência e Legalidade**: Este software trabalha exclusivamente com **conteúdos públicos ou autorizados**, respeitando direitos autorais, termos de acesso e controles das plataformas. **Não** contorna DRM (Widevine/PlayReady/FairPlay), paywalls, CAPTCHAs ou conteúdos privados.

Verificado com `yt-dlp 2026.11.23`, `FFmpeg` (GPL win64/winarm64) e extratores públicos dedicados em **03/12/2026**.

| # | Plataforma | Domínios suportados | Motor | Status real verificado | Observações técnicas |
|---|---|---|---|---|---|
| 1 | **YouTube** | `youtube.com`, `youtu.be`, `music.youtube.com` | `yt-dlp` | **Verificado (E2E + FFprobe)** | Vídeos até 8K/4K 60fps, playlists, legendas, extração MP3/FLAC/Opus. Testado com download real MP4 e MP3. |
| 2 | **Dailymotion** | `dailymotion.com`, `dai.ly` | `yt-dlp` | **Verificado (Live)** | Extração direta de metadados, formatos e legendas públicas. |
| 3 | **Internet Archive** | `archive.org` | `yt-dlp` | **Verificado (Live)** | Vídeos, áudios e coleções públicas com preservação de metadados. |
| 4 | **Vimeo** | `vimeo.com`, `player.vimeo.com` | `yt-dlp` + Player fallback | **Verificado (Live)** | Vídeos públicos incorporáveis funcionam automaticamente via `player.vimeo.com/video/<id>`; vídeos privados/restritos requerem autorização da plataforma. |
| 5 | **TikTok** | `tiktok.com`, `vm.tiktok.com`, `vt.tiktok.com` | `yt-dlp` | **Verificado (Live)** | Suporta vídeos públicos e oferece preferência por fluxo público sem marca-d'água quando disponibilizado pela plataforma. |
| 6 | **Facebook** | `facebook.com`, `fb.watch`, `m.facebook.com` | `yt-dlp` | **Verificado (Live)** | Vídeos públicos e Reels suportados; grupos/posts privados não são acessíveis sem autenticação. |
| 7 | **Bilibili** | `bilibili.com`, `b23.tv`, `bilibili.tv` | `yt-dlp` | **Verificado (Live)** | Vídeos públicos não bloqueados por região funcionam; alguns conteúdos têm restrição geográfica da própria Bilibili e streams >480p/1080p podem exigir login. |
| 8 | **Streamable** | `streamable.com` | `yt-dlp` | **Verificado (Live)** | Vídeos públicos suportados diretamente. |
| 9 | **VK Video** | `vk.com`, `vkvideo.ru`, `vk.ru`, `vkplay.live` | `yt-dlp` | **Verificado (Live)** | Vídeos públicos suportados diretamente. |
| 10 | **PeerTube** | Instâncias federadas (`/videos/watch/`, `/w/`, `video.blender.org`, `framatube.org`, `tilvids.com`) | `yt-dlp` | **Verificado (Live)** | Verificado ao vivo na instância oficial `video.blender.org`. |
| 11 | **Niconico** | `nicovideo.jp`, `nico.ms` | `yt-dlp` | **Verificado (Live)** | Vídeos públicos suportados; conteúdos exclusivos para membros respeitam o controle da plataforma. |
| 12 | **Bluesky** | `bsky.app`, `bluesky.app` | `yt-dlp` + `PublicMediaFallback` (AppView API) | **Verificado com limites** | Imagens, carrosséis e vídeos HLS via API pública oficial `public.api.bsky.app` (fallback automático quando o extrator do `yt-dlp` retorna HTTP 400). |
| 13 | **X (Twitter)** | `x.com`, `twitter.com` | `yt-dlp` + `PublicMediaFallback` | **Verificado com limites** | Tweets públicos com vídeo/GIF funcionam via `yt-dlp`; conteúdos restritos por idade ou contas protegidas exigem login na plataforma. |
| 14 | **Instagram** | `instagram.com`, `instagr.am` | `yt-dlp` + `PublicMediaFallback` | **Verificado com limites** | Reels e posts públicos acessíveis sem login funcionam; o Instagram frequentemente limita acesso anônimo retornando resposta vazia ("login wall"), situação detectada e informada claramente ao usuário. |
| 15 | **Reddit** | `reddit.com`, `redd.it`, `v.redd.it`, `i.redd.it` | `yt-dlp` + `PublicMediaFallback` | **Verificado com limites** | Links diretos `i.redd.it` / `v.redd.it` e posts públicos acessíveis; o Reddit passou a exigir autenticação ou aplicar HTTP 403 em parte das consultas anônimas via API/web. |
| 16 | **Pinterest** | `pinterest.com`, `pin.it`, domínios regionais | `yt-dlp` + `PublicMediaFallback` | **Verificado com limites** | Vídeos via `yt-dlp`; pins somente de imagem via fallback OpenGraph público. |
| 17 | **Tumblr** | `*.tumblr.com`, `tumblr.com` | `yt-dlp` + `PublicMediaFallback` | **Verificado com limites** | Extrator `Tumblr` nativo no `yt-dlp` + fallback de imagens públicas. |
| 18 | **Twitch** | `twitch.tv`, `clips.twitch.tv` | `yt-dlp` | **Verificado com limites** | VODs e clipes públicos suportados pelo `yt-dlp`; VODs exclusivos para assinantes não são acessíveis sem autorização. |
| 19 | **Kick** | `kick.com` | `yt-dlp` | **Verificado com limites** | Extratores `kick:vod`, `kick:clips` e `kick:live` presentes no `yt-dlp`; sujeitos a proteções anti-bot (Cloudflare) impostas pela plataforma, que nunca são contornadas. |
| 20 | **Rumble** | `rumble.com` | `yt-dlp` | **Verificado com limites** | Extrator `Rumble` presente no `yt-dlp`; alguns endereços retornam HTTP 403 dependendo da política anti-bot/CDN vigente. |
| 21 | **Odysee** | `odysee.com`, `lbry.tv` | `yt-dlp` (`lbry`) | **Verificado com limites** | Extrator `lbry` presente no `yt-dlp` (requer URLs canônicas válidas com canal `@canal:id/video:id`); determinados claims de vídeo podem falhar se o nó LBRY não expuser formato direto. |
| 22 | **Snapchat** | `snapchat.com/spotlight/...` | `yt-dlp` (`SnapchatSpotlight`) | **Verificado com limites** | Suporta exclusivamente vídeos públicos do **Spotlight**; Stories privados e Snaps individuais não são suportados. |
| 23 | **BitChute** | `bitchute.com` | `yt-dlp` | **Verificado com limites** | Extrator `BitChute` e `BitChuteChannel` ativos no `yt-dlp` para vídeos públicos existentes. |
| 24 | **Medal.tv** | `medal.tv` | `yt-dlp` (`MedalTV`) | **Verificado com limites** | Extrator `MedalTV` presente no `yt-dlp` para clipes públicos válidos. |
| 25 | **Threads** | `threads.net`, `threads.com` | `ThreadsExtractor` (Público) | **Extrator público dedicado** | O `yt-dlp` não possui extrator para Threads. Implementado extrator modular próprio via HTML/embed/OpenGraph públicos para vídeos, imagens e carrosséis. Posts privados ou protegidos por login são recusados com mensagem clara. |
| 26 | **Kwai** | `kwai.com`, `s.kw.ai`, `k.kwai.com`, `m.kwai.com` | `KwaiExtractor` (Público) | **Extrator público dedicado** | O `yt-dlp` não possui extrator para Kwai. Implementado extrator modular próprio que resolve links curtos de compartilhamento e lê metadados/MP4 públicos expostos pela página (incluindo `srcNoMark` quando servido publicamente). |
| + | **Outros 1.700+ sites** | Qualquer URL suportada pelo `yt-dlp` | `yt-dlp` | **Genérico (yt-dlp)** | Compatibilidade automática com os 1.752+ extratores da versão instalada do `yt-dlp`. |

## Limitações Técnicas Documentadas

1. **Bloqueios anti-bot / login-wall sem autenticação**: Plataformas como Instagram, Reddit, Rumble e Kick podem retornar HTTP 403 ou exigir sessão autenticada dependendo do IP/região/post. Por diretriz de segurança e privacidade (sem armazenamento de senhas e sem contorno de controles de acesso), o aplicativo identifica o erro claramente e exibe detalhes técnicos expansíveis.
2. **DRM**: Serviços ou vídeos protegidos por DRM são recusados explicitamente (`Error_DrmProtected`).
3. **ARM64 em validação cruzada**: O pacote nativo `win-arm64` é compilado com `.NET 10 win-arm64` + binários oficiais `yt-dlp_arm64.exe` e `ffmpeg-master-latest-winarm64-gpl.zip` (validados via SHA-256), porém a execução em runtime foi testada neste host `win-x64` (Windows 11 x64 + RTX 3060); testes de runtime em hardware ARM64 físico devem ser realizados em dispositivo Windows ARM64.

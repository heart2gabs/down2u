using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Models;

namespace UniversalVideoDownloader.Core.Services;

public static class PlatformRegistry
{
    private static readonly IReadOnlyList<PlatformDescriptor> PriorityPlatformsList =
    [
        new("youtube", "YouTube", ["youtube.com", "youtu.be", "music.youtube.com", "m.youtube.com", "youtube-nocookie.com"],
            PlatformSupportLevel.Verified, "yt-dlp", SupportsPlaylists: true, SupportsSubtitles: true),

        new("instagram", "Instagram", ["instagram.com", "instagr.am"],
            PlatformSupportLevel.VerifiedWithLimits, "yt-dlp + gallery-dl + PublicMedia", SupportsCarousels: true,
            CompatibilityNote: "Public Reels, posts, carousels and images supported; private or login-gated stories/profiles require platform authorization.",
            SupportsImageGalleries: true),

        new("tiktok", "TikTok", ["tiktok.com", "vm.tiktok.com", "vt.tiktok.com", "m.tiktok.com"],
            PlatformSupportLevel.Verified, "yt-dlp", SupportsSubtitles: true, SupportsWatermarkFreeOption: true,
            CompatibilityNote: "Offers watermark-free source stream when provided publicly by TikTok."),

        new("facebook", "Facebook", ["facebook.com", "fb.watch", "fb.com", "m.facebook.com", "web.facebook.com"],
            PlatformSupportLevel.Verified, "yt-dlp",
            CompatibilityNote: "Public videos and Reels verified live; private groups/friends-only posts require platform authorization."),

        new("twitter", "X (Twitter)", ["x.com", "twitter.com", "mobile.twitter.com", "mobile.x.com", "fxtwitter.com", "vxtwitter.com"],
            PlatformSupportLevel.VerifiedWithLimits, "yt-dlp + gallery-dl + PublicMedia", SupportsCarousels: true, SupportsSubtitles: true,
            CompatibilityNote: "Public tweets with video, images and GIFs supported; age-restricted or protected accounts require platform sign-in.",
            SupportsImageGalleries: true),

        new("bluesky", "Bluesky", ["bsky.app", "bluesky.app"],
            PlatformSupportLevel.VerifiedWithLimits, "yt-dlp + gallery-dl + PublicMedia", SupportsCarousels: true, SupportsSubtitles: true,
            CompatibilityNote: "Supports public images, carousels, and HLS videos via official public.api.bsky.app fallback and gallery-dl.",
            SupportsImageGalleries: true),

        new("pinterest", "Pinterest", ["pinterest.com", "pin.it", "br.pinterest.com", "pinterest.co.uk", "pinterest.de", "pinterest.fr", "pinterest.es"],
            PlatformSupportLevel.VerifiedWithLimits, "yt-dlp + gallery-dl + PublicMedia", SupportsCarousels: true,
            CompatibilityNote: "Video pins via yt-dlp; image pins and boards via gallery-dl or public OpenGraph fallback.",
            SupportsImageGalleries: true),

        new("reddit", "Reddit", ["reddit.com", "redd.it", "old.reddit.com", "v.redd.it", "i.redd.it"],
            PlatformSupportLevel.VerifiedWithLimits, "yt-dlp + gallery-dl + PublicMedia", SupportsCarousels: true,
            CompatibilityNote: "Public media links and image galleries supported when not gated by Reddit anonymous authentication limits.",
            SupportsImageGalleries: true),

        new("vimeo", "Vimeo", ["vimeo.com", "player.vimeo.com"],
            PlatformSupportLevel.Verified, "yt-dlp + Player", SupportsPlaylists: true, SupportsSubtitles: true,
            CompatibilityNote: "Verified live via official public player endpoint (player.vimeo.com); private/password videos are not bypassed."),

        new("dailymotion", "Dailymotion", ["dailymotion.com", "dai.ly"],
            PlatformSupportLevel.Verified, "yt-dlp", SupportsPlaylists: true, SupportsSubtitles: true),

        new("bilibili", "Bilibili", ["bilibili.com", "b23.tv", "bilibili.tv"],
            PlatformSupportLevel.Verified, "yt-dlp", SupportsPlaylists: true, SupportsSubtitles: true,
            CompatibilityNote: "Verified live on public videos; geo-restricted or high-bitrate (>480p/1080p+) streams depend on platform rules."),

        new("archive", "Internet Archive", ["archive.org"],
            PlatformSupportLevel.Verified, "yt-dlp", SupportsPlaylists: true, SupportsSubtitles: true),

        new("streamable", "Streamable", ["streamable.com"],
            PlatformSupportLevel.Verified, "yt-dlp"),

        new("tumblr", "Tumblr", ["tumblr.com"],
            PlatformSupportLevel.VerifiedWithLimits, "yt-dlp + gallery-dl + PublicMedia", SupportsCarousels: true,
            SupportsImageGalleries: true),

        new("vk", "VK Video", ["vk.com", "vkvideo.ru", "vk.ru", "m.vk.com", "vkplay.live"],
            PlatformSupportLevel.Verified, "yt-dlp", SupportsPlaylists: true),

        new("threads", "Threads", ["threads.net", "threads.com"],
            PlatformSupportLevel.PublicExtractor, "ThreadsExtractor + gallery-dl", SupportsCarousels: true,
            CompatibilityNote: "Dedicated public extractor for public Threads posts, videos, images and carousels; private posts are not accessible.",
            SupportsImageGalleries: true),

        new("rumble", "Rumble", ["rumble.com"],
            PlatformSupportLevel.VerifiedWithLimits, "yt-dlp", SupportsPlaylists: true,
            CompatibilityNote: "Supported via yt-dlp when not blocked by platform CDN anti-bot checks."),

        new("odysee", "Odysee", ["odysee.com", "lbry.tv"],
            PlatformSupportLevel.VerifiedWithLimits, "yt-dlp (lbry)", SupportsPlaylists: true,
            CompatibilityNote: "Requires canonical Odysee channel/claim URLs; availability depends on LBRY claim stream metadata."),

        new("kwai", "Kwai", ["kwai.com", "k.kwai.com", "s.kw.ai", "m.kwai.com", "kwai-video.com"],
            PlatformSupportLevel.PublicExtractor, "KwaiExtractor (Public)", SupportsWatermarkFreeOption: true,
            CompatibilityNote: "Dedicated public extractor for Kwai share links and public video pages."),

        new("twitch", "Twitch", ["twitch.tv", "clips.twitch.tv", "m.twitch.tv"],
            PlatformSupportLevel.VerifiedWithLimits, "yt-dlp", SupportsPlaylists: true, SupportsSubtitles: true,
            CompatibilityNote: "Public VODs and clips supported; subscriber-only VODs require platform authorization."),

        new("kick", "Kick", ["kick.com"],
            PlatformSupportLevel.VerifiedWithLimits, "yt-dlp",
            CompatibilityNote: "Public VODs and clips supported when not restricted by platform bot checks."),

        new("snapchat", "Snapchat", ["snapchat.com", "t.snapchat.com", "story.snapchat.com"],
            PlatformSupportLevel.VerifiedWithLimits, "yt-dlp (SnapchatSpotlight)",
            CompatibilityNote: "Public Spotlight videos supported; private stories and snaps are not accessible."),

        new("peertube", "PeerTube", ["peertube.tv", "tilvids.com", "framatube.org", "makertube.net", "spectra.video", "tube.tchncs.de", "peertube.social", "video.blender.org"],
            PlatformSupportLevel.Verified, "yt-dlp (PeerTube)", SupportsPlaylists: true, SupportsSubtitles: true,
            CompatibilityNote: "Verified live on federated PeerTube instances (including video.blender.org)."),

        new("bitchute", "BitChute", ["bitchute.com"],
            PlatformSupportLevel.VerifiedWithLimits, "yt-dlp"),

        new("medal", "Medal.tv", ["medal.tv"],
            PlatformSupportLevel.VerifiedWithLimits, "yt-dlp (MedalTV)"),

        new("niconico", "Niconico", ["nicovideo.jp", "nico.ms", "sp.nicovideo.jp", "live.nicovideo.jp"],
            PlatformSupportLevel.Verified, "yt-dlp", SupportsPlaylists: true,
            CompatibilityNote: "Verified live on public videos; member-only or region-locked videos respect platform restrictions."),

        new("pixiv", "Pixiv", ["pixiv.net", "i.pximg.net"],
            PlatformSupportLevel.VerifiedWithLimits, "gallery-dl", SupportsCarousels: true,
            CompatibilityNote: "Public illustrations and multi-page works via optional gallery-dl component; R-18 or member-gated works require platform authentication.",
            SupportsImageGalleries: true),

        new("flickr", "Flickr", ["flickr.com", "flic.kr", "live.staticflickr.com"],
            PlatformSupportLevel.VerifiedWithLimits, "gallery-dl", SupportsCarousels: true,
            CompatibilityNote: "Public photos and albums via optional gallery-dl component; private or restricted photos respect platform permissions.",
            SupportsImageGalleries: true),

        new("deviantart", "DeviantArt", ["deviantart.com", "fav.me", "sta.sh", "wixmp.com"],
            PlatformSupportLevel.VerifiedWithLimits, "gallery-dl", SupportsCarousels: true,
            CompatibilityNote: "Public deviations and galleries via optional gallery-dl component; mature or subscriber-only content respects platform limits.",
            SupportsImageGalleries: true),

        new("soundcloud", "SoundCloud", ["soundcloud.com", "m.soundcloud.com", "on.soundcloud.com", "snd.sc"],
            PlatformSupportLevel.VerifiedWithLimits, "yt-dlp", SupportsPlaylists: true,
            CompatibilityNote: "Public tracks, sets and albums with cover art & metadata; SoundCloud Go+ / preview-only or private tracks respect platform DRM and access rules."),

        new("bandcamp", "Bandcamp", ["bandcamp.com"],
            PlatformSupportLevel.Verified, "yt-dlp", SupportsPlaylists: true,
            CompatibilityNote: "Public tracks and full albums (*.bandcamp.com) with structured album/track metadata, cover art and public lyrics when provided by the artist."),

        new("mixcloud", "Mixcloud", ["mixcloud.com", "m.mixcloud.com"],
            PlatformSupportLevel.VerifiedWithLimits, "yt-dlp", SupportsPlaylists: true,
            CompatibilityNote: "Public mixes and radio shows supported; Select subscriber-only or region-restricted streams respect platform restrictions.")
    ];

    public static readonly PlatformDescriptor GenericYtDlpPlatform = new(
        "generic",
        "yt-dlp (Universal)",
        [],
        PlatformSupportLevel.YtDlpGeneric,
        "yt-dlp",
        SupportsPlaylists: true,
        SupportsSubtitles: true,
        CompatibilityNote: "Any additional site supported by the installed version of yt-dlp (1,700+ sites).");

    public static IReadOnlyList<PlatformDescriptor> PriorityPlatforms => PriorityPlatformsList;

    public static PlatformDescriptor Detect(Uri uri)
    {
        var host = uri.Host.Trim().ToLowerInvariant();
        if (host.StartsWith("www.", StringComparison.Ordinal))
        {
            host = host[4..];
        }

        foreach (var platform in PriorityPlatformsList)
        {
            foreach (var domain in platform.Domains)
            {
                if (host.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
                    host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase))
                {
                    return platform;
                }
            }
        }

        // PeerTube federated instances commonly expose /w/<id> or /videos/watch/<uuid>
        var path = uri.AbsolutePath.ToLowerInvariant();
        if (path.StartsWith("/videos/watch/", StringComparison.Ordinal) ||
            (host.Contains("peertube", StringComparison.Ordinal) && path.StartsWith("/w/", StringComparison.Ordinal)))
        {
            return PriorityPlatformsList.First(p => p.Id == "peertube");
        }

        // Pinterest country TLDs (pinterest.com.br, pinterest.jp, pinterest.ca, etc.)
        if (host.StartsWith("pinterest.", StringComparison.Ordinal) || host.Contains(".pinterest.", StringComparison.Ordinal))
        {
            return PriorityPlatformsList.First(p => p.Id == "pinterest");
        }

        return GenericYtDlpPlatform with { DisplayName = FormatHostDisplayName(host) };
    }

    public static PlatformDescriptor? GetById(string id) =>
        PriorityPlatformsList.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    private static string FormatHostDisplayName(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return "Web";

        var parts = host.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var core = parts.Length >= 2 ? parts[^2] : parts[0];
        if (core.Length == 0) return host;
        return char.ToUpperInvariant(core[0]) + core[1..];
    }
}

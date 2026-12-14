using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;

namespace KMHServerAddon.Maintenance
{
    // A client-influenced outbound request is the shape of a Server-Side Request Forgery, so the address checks matter most.
    internal static class KmhMediaSelfTest
    {
        // A slow-header peer: one byte now and then, never a blank line, and a write that never completes.
        private sealed class TrickleStream : Stream
        {
            private int _left = 200;
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => 0;
            public override long Position { get => 0; set { } }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => 0;
            public override void SetLength(long value) { }
            public override void Write(byte[] buffer, int offset, int count) { }
            public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count).GetAwaiter().GetResult();
            public override System.Threading.Tasks.Task<int> ReadAsync(byte[] buffer, int offset, int count, System.Threading.CancellationToken ct)
                => System.Threading.Tasks.Task.Delay(20).ContinueWith(_ => { if (--_left < 0) return 0; buffer[offset] = (byte)'a'; return 1; });
            public override System.Threading.Tasks.Task WriteAsync(byte[] buffer, int offset, int count, System.Threading.CancellationToken ct)
                => new System.Threading.Tasks.TaskCompletionSource<bool>().Task;
        }

        private sealed class Closer : IDisposable { public bool Closed; public void Dispose() => Closed = true; }

        public static List<(string, bool, string)> Run()
        {
            var r = new List<(string, bool, string)>();

            // Deny-by-default: an address not provably public fails closed.
            void Refuses(string label, string address)
            {
                bool ok = !Features.Media.KmhMediaGuard.IsPublicAddress(IPAddress.Parse(address), out string why);
                r.Add(($"media: refuses {label} ({address})", ok, ok ? why : "ACCEPTED"));
            }
            Refuses("loopback",              "127.0.0.1");
            Refuses("loopback, high in /8",  "127.255.255.254");
            Refuses("private 10/8",          "10.0.0.1");
            Refuses("private 172.16/12",     "172.16.5.4");
            Refuses("private 172.31 edge",   "172.31.255.255");
            Refuses("private 192.168/16",    "192.168.1.1");
            Refuses("cloud metadata",        "169.254.169.254");
            Refuses("carrier-grade NAT",     "100.64.0.1");
            Refuses("this-network 0/8",      "0.0.0.0");
            Refuses("multicast",             "239.255.255.250");
            Refuses("broadcast",             "255.255.255.255");
            Refuses("IPv6 loopback",         "::1");
            Refuses("IPv6 link-local",       "fe80::1");
            Refuses("IPv6 unique-local",     "fd00::1");
            Refuses("IPv4-mapped loopback",  "::ffff:127.0.0.1");
            Refuses("IPv4-mapped private",   "::ffff:10.1.2.3");
            Refuses("6to4 wrapping private", "2002:0a00:0001::1");     // 10.0.0.1 inside 2002::/16
            Refuses("NAT64 wrapping private","64:ff9b::c0a8:0101");    // 192.168.1.1 inside 64:ff9b::/96
            // I-116d: the other ways an IPv6 literal carries a private IPv4 address.
            Refuses("IPv4-compatible loopback",   "::127.0.0.1");
            Refuses("IPv4-compatible private",    "::10.1.2.3");
            Refuses("IPv4-translated metadata",   "::ffff:0:169.254.169.254");
            Refuses("local-use NAT64",            "64:ff9b:1::5db8:d822");  // even wrapping a public address

            // ...and the ones it must still allow, or the resolver could never fetch anything at all.
            void Allows(string label, string address)
            {
                bool ok = Features.Media.KmhMediaGuard.IsPublicAddress(IPAddress.Parse(address), out string why);
                r.Add(($"media: allows {label} ({address})", ok, ok ? "" : "refused: " + why));
            }
            Allows("a public v4", "93.184.216.34");
            Allows("a public v6", "2606:2800:220:1:248:1893:25c8:1946");
            Allows("172.15 just below the private block", "172.15.0.1");
            Allows("172.32 just above the private block", "172.32.0.1");

            // I-115b: an ffmpeg that cannot run is named as that, not as a build without an H.264 encoder.
            try
            {
                Features.Media.KmhVideoTools.ResetForTest();
                Features.Media.KmhVideoTools.ReadCapabilities("ffmpeg", args => ("", "cannot execute binary file: Exec format error"));
                string kept = Features.Media.KmhVideoTools.RunErrorForTest;
                r.Add(("video: an ffmpeg that cannot run keeps its error for the owner's log",
                       kept.Contains("Exec format error"), $"kept '{kept}'"));
            }
            finally { Features.Media.KmhVideoTools.ResetForTest(); }

            // A literal address in the url skips DNS entirely, which is the most direct way to aim at 127.0.0.1.
            r.Add(("media: a literal private address in a url is refused before any connection",
                   !Features.Media.KmhMediaGuard.ResolveAndCheck("127.0.0.1", out _, out string litWhy), litWhy));
            // A name, not a literal: checking one returned address and connecting to another is how a rebind bypass works.
            r.Add(("media: a hostname that resolves into private space is refused",
                   !Features.Media.KmhMediaGuard.ResolveAndCheck("localhost", out _, out string dnsWhy), dnsWhy));
            r.Add(("media: a literal public address resolves to itself",
                   Features.Media.KmhMediaGuard.ResolveAndCheck("93.184.216.34", out List<IPAddress> lit, out _)
                   && lit.Count == 1, ""));

            // Policy and decoder have to agree, or the server converts what the client could already draw.
            var cfg = new Features.Chat.ChatConfig
            {
                AllowImagePreviews = true, AllowTypedImageUrls = true,
                ImageHostAllowList = Features.Chat.ChatConfig.DefaultImageHosts(),
            };
            r.Add(("media: png, jpeg and gif stay on the direct client path",
                   !Features.Chat.ChatMediaUrl.NeedsResolver(cfg, "https://cdn.discordapp.com/a/b.png")
                   && !Features.Chat.ChatMediaUrl.NeedsResolver(cfg, "https://cdn.discordapp.com/a/b.jpg")
                   && !Features.Chat.ChatMediaUrl.NeedsResolver(cfg, "https://media.tenor.com/a/b.gif"), ""));
            r.Add(("media: webp needs the resolver",
                   Features.Chat.ChatMediaUrl.NeedsResolver(cfg, "https://cdn.discordapp.com/a/b.webp"), ""));
            // The extension allow-list carries .bmp, which nothing on the client can draw.
            r.Add(("media: bmp is allowed by policy and therefore must take the resolver path",
                   Features.Chat.ChatImagePolicy.LooksLikeImage(cfg, "/a/b.bmp")
                   && Features.Chat.ChatMediaUrl.NeedsResolver(cfg, "https://cdn.discordapp.com/a/b.bmp"), ""));
            r.Add(("media: a video never takes the resolver path",
                   !Features.Chat.ChatMediaUrl.NeedsResolver(cfg, "https://cdn.discordapp.com/a/b.mp4"), ""));

            // Reading the ?format=png hint here would answer "no conversion needed" for the media that needs it most.
            const string wrappedWebp = "https://images-ext-1.discordapp.net/external/h/https/"
                                     + "static.klipy.com/ii/a/b/c.webp?format=png";
            r.Add(("media: a ?format=png fallback does not hide that the source still needs converting",
                   Features.Chat.ChatMediaUrl.NeedsResolver(cfg, wrappedWebp), ""));
            r.Add(("media: the format hint is stripped without disturbing the rest of the query",
                   Features.Chat.ChatMediaUrl.StripFormatParam("https://h/a?width=1&format=png&x=2")
                       == "https://h/a?width=1&x=2"
                   && Features.Chat.ChatMediaUrl.StripFormatParam("https://h/a?format=png") == "https://h/a"
                   && Features.Chat.ChatMediaUrl.StripFormatParam("https://h/a") == "https://h/a",
                   Features.Chat.ChatMediaUrl.StripFormatParam("https://h/a?width=1&format=png&x=2")));

            // The proxy serves a flattened copy, so converting it would produce a correct and useless one-frame gif.
            var withKlipy = new Features.Chat.ChatConfig
            {
                AllowImagePreviews = true,
                ImageHostAllowList = new[] { "discordapp.net", "static.klipy.com" },
            };
            r.Add(("media: the resolver fetches the unflattened original when its host is allow-listed",
                   Features.Chat.ChatMediaUrl.ResolverSourceFor(withKlipy, wrappedWebp)
                       == "https://static.klipy.com/ii/a/b/c.webp",
                   Features.Chat.ChatMediaUrl.ResolverSourceFor(withKlipy, wrappedWebp)));
            // The hint is what makes Discord return the flattened still, so the fetch url must never carry it.
            r.Add(("media: the resolver never fetches the flattened ?format= copy",
                   !Features.Chat.ChatMediaUrl.ResolverSourceFor(withKlipy, wrappedWebp).Contains("format=")
                   && !Features.Chat.ChatMediaUrl.ResolverSourceFor(cfg, wrappedWebp).Contains("format="),
                   Features.Chat.ChatMediaUrl.ResolverSourceFor(cfg, wrappedWebp)));
            r.Add(("media: the original is fetched even off the player-facing allow-list, because no player fetches it",
                   Features.Chat.ChatMediaUrl.ResolverSourceFor(cfg, wrappedWebp)
                       == "https://static.klipy.com/ii/a/b/c.webp",
                   Features.Chat.ChatMediaUrl.ResolverSourceFor(cfg, wrappedWebp)));

            // The owner must still be able to shut that door; a shipped default and a deliberately emptied list differ.
            var openMedia = new Features.Media.MediaConfig
            { Fetch = new Features.Media.MediaFetchSettings { SourceHostAllowList = new string[0] } };
            openMedia.Clamp();
            var shippedMedia = new Features.Media.MediaConfig(); shippedMedia.Clamp();
            var lockedMedia = new Features.Media.MediaConfig
            { Fetch = new Features.Media.MediaFetchSettings { SourceHostAllowList = new[] { "cdn.discordapp.com" } } };
            lockedMedia.Clamp();
            r.Add(("media: an explicitly emptied source list still means any https host",
                   Features.Media.KmhMediaFetch.AllowedForTest("https://static.klipy.com/x.webp", openMedia, out _),
                   ""));
            bool shippedAllowsCdn = Features.Media.KmhMediaFetch.AllowedForTest("https://cdn.discordapp.com/x.webp", shippedMedia, out _);
            bool shippedRefusesOther = !Features.Media.KmhMediaFetch.AllowedForTest("https://static.klipy.com/x.webp", shippedMedia, out string shippedWhy);
            r.Add(("media: the shipped default allows Discord's CDN and refuses an unlisted host",
                   shippedAllowsCdn && shippedRefusesOther, shippedWhy));
            r.Add(("media: an owner-set source list refuses a host outside it",
                   !Features.Media.KmhMediaFetch.AllowedForTest("https://static.klipy.com/x.webp", lockedMedia, out string lockedWhy)
                   && Features.Media.KmhMediaFetch.AllowedForTest("https://cdn.discordapp.com/x.webp", lockedMedia, out _),
                   lockedWhy));
            r.Add(("media: plain http is refused whatever the list says",
                   !Features.Media.KmhMediaFetch.AllowedForTest("http://static.klipy.com/x.webp", openMedia, out string schemeWhy),
                   schemeWhy));

            // Fixtures are built by ImageSharp itself, so no network is involved.
            var mcfg = new Features.Media.MediaConfig();
            mcfg.Clamp();

            byte[] stillWebp = MakeWebp(frames: 1, w: 40, h: 30);
            var still = Features.Media.KmhMediaTranscode.Convert(stillWebp, mcfg);
            r.Add(("media: a static webp becomes a png",
                   still.Ok && still.Mime == "image/png" && !still.Animated && still.Frames == 1,
                   still.Ok ? still.Mime : still.Error));

            byte[] animWebp = MakeWebp(frames: 5, w: 40, h: 30);
            var anim = Features.Media.KmhMediaTranscode.Convert(animWebp, mcfg);
            r.Add(("media: an animated webp becomes an animated gif",
                   anim.Ok && anim.Mime == "image/gif" && anim.Animated && anim.Frames == 5,
                   anim.Ok ? $"{anim.Mime}, {anim.Frames} frame(s)" : anim.Error));

            // A one-frame result would be a silent flattening, the exact failure the resolver exists to fix.
            if (anim.Ok)
            {
                int reread = 0;
                try { using (Image img = Image.Load(Features.Media.KmhMediaTranscode.Decoding(), anim.Bytes)) reread = img.Frames.Count; } catch { }
                r.Add(("media: the converted gif really holds every frame", reread == 5, reread + " frame(s)"));
                r.Add(("media: dimensions survive the conversion", anim.Width == 40 && anim.Height == 30,
                       $"{anim.Width}x{anim.Height}"));
            }

            // The id -> url registration must outlive the byte cache, or an older gif falls back to a flattened still.
            const long old = 100L, fresh = 900L, cut = 500L;
            r.Add(("media: the cache TTL releases bytes and never a registration",
                   Features.Media.KmhMediaCache.ExpiresOnTtl(true, old, cut)
                   && !Features.Media.KmhMediaCache.ExpiresOnTtl(false, old, cut)
                   && !Features.Media.KmhMediaCache.ExpiresOnTtl(true, fresh, cut)
                   && !Features.Media.KmhMediaCache.ExpiresOnTtl(false, fresh, cut), ""));
            r.Add(("media: registrations are still bounded, far above anything a chat ring can hold",
                   Features.Media.KmhMediaCache.MaxRegistrations >= 10_000, ""));

            {
                // The real eviction, not just its rule: bytes over the cap go, the id still names its url.
                string evictUrl = "https://selftest.invalid/evict/" + System.Guid.NewGuid().ToString("N") + ".gif";
                string evictId = Features.Media.KmhMediaCache.Register(evictUrl);
                var capCfg = new Features.Media.MediaConfig();
                capCfg.Cache.MaxMegabytes = 1;
                var oversized = new Features.Media.KmhMediaTranscode.Result { Ok = true, Bytes = new byte[2 * 1024 * 1024], Mime = "image/webp", Animated = true };
                oversized.Bytes[0] = (byte)System.DateTime.UtcNow.Ticks;
                Features.Media.KmhMediaCache.Store(evictId, evictUrl, oversized, capCfg);
                bool bytesGone = Features.Media.KmhMediaCache.Get(evictId) == null;
                bool stillNamed = Features.Media.KmhMediaCache.SourceUrlFor(evictId) == evictUrl;
                r.Add(("media: evicting a cached image keeps its id, so a later viewer can ask for the animation again",
                       bytesGone && stillNamed, $"bytes released={bytesGone} id still names its url={stillNamed}"));
                Features.Media.KmhMediaCache.DropRegistrationsForTest("https://selftest.invalid/evict/");
            }

            const string regPrefix = "https://selftest.invalid/reg/";
            try
            {
                int cap = Features.Media.KmhMediaCache.MaxRegistrations;
                for (int i = 0; i < cap + cap / 5; i++) Features.Media.KmhMediaCache.Register(regPrefix + i + ".webp");
                int held = Features.Media.KmhMediaCache.Stats().entries;
                r.Add(("media: registrations stay bounded even when no resolve ever succeeds",
                       held <= cap + cap / 10, $"{held} held, cap {cap}"));
            }
            finally { Features.Media.KmhMediaCache.DropRegistrationsForTest(regPrefix); }

            string videoDir = System.IO.Path.Combine(KMHServerAddon.Persistence.KmhDataPaths.MediaCacheDir, "Video");
            string keptVideo = System.IO.Path.Combine(videoDir, "selftest-keep.mp4");
            string staleBin = System.IO.Path.Combine(KMHServerAddon.Persistence.KmhDataPaths.MediaCacheDir, "selftest-drop.bin");
            try
            {
                System.IO.Directory.CreateDirectory(videoDir);
                System.IO.File.WriteAllBytes(keptVideo, new byte[] { 1 });
                System.IO.File.WriteAllBytes(staleBin, new byte[] { 1 });
                Features.Media.KmhMediaCache.ResetOnBoot();
                r.Add(("media: the boot reset clears converted images and keeps the video cache",
                       System.IO.File.Exists(keptVideo) && !System.IO.File.Exists(staleBin), ""));
            }
            finally { try { System.IO.File.Delete(keptVideo); System.IO.File.Delete(staleBin); } catch (System.Exception) { } }

            // Measured on a real 498x498 klipy source: 5.4MB of gif became 2.5MB at 320px, with all 42 frames intact.
            var capped = Img(i => i.AnimationMaxHeight = 64); capped.Clamp();
            byte[] tallAnim = MakeWebp(frames: 4, w: 200, h: 200);
            var shrunk = Features.Media.KmhMediaTranscode.Convert(tallAnim, capped);
            r.Add(("media: a tall animation is sent at chat size, keeping every frame",
                   shrunk.Ok && shrunk.Animated && shrunk.Frames == 4 && shrunk.Height == 64 && shrunk.Width == 64,
                   shrunk.Ok ? $"{shrunk.Width}x{shrunk.Height}, {shrunk.Frames} frame(s), {shrunk.Bytes.Length} bytes" : shrunk.Error));
            // Only downwards, and only animations: a still and a short animation must come back untouched.
            var shortAnim = Features.Media.KmhMediaTranscode.Convert(MakeWebp(frames: 4, w: 40, h: 30), capped);
            var stillTall = Features.Media.KmhMediaTranscode.Convert(MakeWebp(frames: 1, w: 200, h: 200), capped);
            r.Add(("media: an animation already small enough, and any still, are left at their own size",
                   shortAnim.Ok && shortAnim.Width == 40 && shortAnim.Height == 30
                   && stillTall.Ok && stillTall.Width == 200 && stillTall.Height == 200,
                   $"short={shortAnim.Width}x{shortAnim.Height} still={stillTall.Width}x{stillTall.Height}"));
            r.Add(("media: the size cap is owner-editable and can be turned off",
                   new Features.Media.MediaConfig().Images.AnimationMaxHeight > 0
                   && Features.Media.KmhMediaTranscode.Convert(
                          tallAnim, Clamped(Img(i => i.AnimationMaxHeight = 0))).Height == 200, ""));

            byte[] png = Features.Media.KmhMediaTranscode.Convert(stillWebp, mcfg).Bytes;
            var passed = Features.Media.KmhMediaTranscode.Convert(png, mcfg);
            r.Add(("media: an already-decodable format passes through without re-encoding",
                   passed.Ok && passed.PassedThrough && ReferenceEquals(passed.Bytes, png), ""));

            // Each limit is the only thing between a hostile file and the server.
            var tiny = Img(i => i.MaxFrames = 2); tiny.Clamp();
            var tooMany = Features.Media.KmhMediaTranscode.Convert(animWebp, tiny);
            r.Add(("media: too many frames is refused", !tooMany.Ok && tooMany.Error.Contains("frames"), tooMany.Error));

            // Bigger than the config's clamp floors, or Clamp raises the limit past the fixture and the check proves nothing.
            byte[] bigWebp  = MakeWebp(frames: 1, w: 300, h: 300);
            byte[] bigAnim  = MakeWebp(frames: 8, w: 300, h: 300);

            var narrow = Img(i => i.MaxDimension = 64); narrow.Clamp();
            var tooWide = Features.Media.KmhMediaTranscode.Convert(bigWebp, narrow);
            r.Add(("media: an over-sized image is refused on its header, before decoding",
                   !tooWide.Ok && tooWide.Error.Contains("side limit"), tooWide.Error));

            var fewPixels = Img(i => { i.MaxPixels = 4096; i.MaxDimension = 4096; }); fewPixels.Clamp();
            var tooBig = Features.Media.KmhMediaTranscode.Convert(bigWebp, fewPixels);
            r.Add(("media: a pixel-count bomb is refused", !tooBig.Ok && tooBig.Error.Contains("pixels"), tooBig.Error));

            // ImageSharp materialises every frame in one Load, so the fixture must exceed the clamp floor to fire the bound.
            byte[] memBomb = MakeWebp(frames: 12, w: 400, h: 400);
            var tightMem = Img(i => { i.MaxDecodedMegabytes = 4; i.MaxFrames = 500; }); tightMem.Clamp();
            var bomb = Features.Media.KmhMediaTranscode.Convert(memBomb, tightMem);
            r.Add(("media: total decoded animation cost is bounded, not just per-frame pixels",
                   !bomb.Ok && bomb.Error.Contains("decoding would need"),
                   bomb.Ok ? $"NOT REFUSED: {bomb.Width}x{bomb.Height} {bomb.Frames}f, cap {tightMem.Images.MaxDecodedBytes}B, src {memBomb.Length}B"
                           : bomb.Error));
            r.Add(("media: the decoded-memory bound is its own number, not derived from the others",
                   new Features.Media.MediaConfig().Images.MaxDecodedBytes > 0
                   && Clamped(Img(i => i.MaxDecodedMegabytes = 1)).Images.MaxDecodedMegabytes >= 1, ""));

            var smallOut = Img(i => i.MaxOutputBytes = 16 * 1024); smallOut.Clamp();
            var tooFat = Features.Media.KmhMediaTranscode.Convert(bigAnim, smallOut);
            r.Add(("media: output has its own cap, separate from the source cap",
                   !tooFat.Ok && tooFat.Error.Contains("output limit"), tooFat.Error));
            r.Add(("media: source and output caps are genuinely separate numbers",
                   new Features.Media.MediaConfig().Images.MaxSourceBytes != new Features.Media.MediaConfig().Images.MaxOutputBytes, ""));

            bool threw = false;
            Features.Media.KmhMediaTranscode.Result junk = null, empty = null, html = null;
            try
            {
                junk  = Features.Media.KmhMediaTranscode.Convert(new byte[] { 0x52, 0x49, 0x46, 0x46, 1, 2, 3, 4, 0x57, 0x45, 0x42, 0x50, 9, 9 }, mcfg);
                empty = Features.Media.KmhMediaTranscode.Convert(new byte[0], mcfg);
                html  = Features.Media.KmhMediaTranscode.Convert(System.Text.Encoding.ASCII.GetBytes("<!DOCTYPE html><html>no</html>"), mcfg);
                Features.Media.KmhMediaTranscode.Convert(null, mcfg);
            }
            catch { threw = true; }
            r.Add(("media: corrupt, empty and html input fail closed and never throw",
                   !threw && junk != null && !junk.Ok && !empty.Ok && !html.Ok, ""));

            r.Add(("media: an id is stable for a url and differs between urls",
                   Features.Media.KmhMediaCache.IdFor("https://a/b.webp") == Features.Media.KmhMediaCache.IdFor("https://a/b.webp")
                   && Features.Media.KmhMediaCache.IdFor("https://a/b.webp") != Features.Media.KmhMediaCache.IdFor("https://a/c.webp"), ""));
            r.Add(("media: an id carries no url in it",
                   !Features.Media.KmhMediaCache.IdFor("https://secret.example/x.webp").Contains("secret"), ""));
            r.Add(("media: the content hash is a full sha-256 and changes with the bytes",
                   Features.Media.KmhMediaCache.HashOf(new byte[] { 1 }).Length == 64
                   && Features.Media.KmhMediaCache.HashOf(new byte[] { 1 }) != Features.Media.KmhMediaCache.HashOf(new byte[] { 2 }), ""));
            r.Add(("media: an unknown id resolves to nothing, which is what 'expired' is made of",
                   Features.Media.KmhMediaCache.SourceUrlFor("nosuchid") == ""
                   && Features.Media.KmhMediaCache.Get("nosuchid") == null, ""));

            string regId = Features.Media.KmhMediaCache.Register("https://cdn.discordapp.com/a/registered.webp");
            r.Add(("media: registering an id records what it refers to without fetching anything",
                   Features.Media.KmhMediaCache.SourceUrlFor(regId) == "https://cdn.discordapp.com/a/registered.webp"
                   && Features.Media.KmhMediaCache.Get(regId) == null, ""));

            // The client rejects a stream whose shape disagrees with its meta.
            int chunk = Features.Media.KmhMediaHandler.ChunkBytes;
            r.Add(("media: chunk size stays well inside the transport frame limit",
                   chunk > 0 && chunk <= 32 * 1024, chunk + " bytes"));
            r.Add(("media: chunk counts cover the last partial chunk",
                   (chunk + chunk - 1 + chunk - 1) / chunk == 2
                   && (1 + chunk - 1) / chunk == 1
                   && (chunk * 3 + chunk - 1) / chunk == 3, ""));

            r.Add(("media: the resolver ships on, and can be turned off",
                   new Features.Media.MediaConfig().Images.ResolverEnabled, ""));
            var wild = new Features.Media.MediaConfig
            {
                Images = new Features.Media.MediaImageSettings
                { MaxSourceBytes = -5, MaxOutputBytes = int.MaxValue, MaxPixels = 0, MaxFrames = -1 },
                Fetch  = new Features.Media.MediaFetchSettings { TimeoutSeconds = 0, MaxRedirects = 99 },
                Cache  = new Features.Media.MediaCacheSettings { TtlMinutes = 0 },
                Video  = new Features.Media.MediaVideoSettings { MaxSeconds = 1 },
            };
            wild.Clamp();
            r.Add(("media: a hand-edited config cannot disable a guard",
                   wild.Images.MaxSourceBytes >= 16 * 1024 && wild.Images.MaxOutputBytes <= 64 * 1024 * 1024
                   && wild.Images.MaxPixels > 0 && wild.Images.MaxFrames >= 1 && wild.Fetch.TimeoutSeconds >= 2
                   && wild.Fetch.MaxRedirects <= 10 && wild.Cache.TtlMinutes >= 1 && wild.Video.MaxSeconds >= 5, ""));
            r.Add(("media: a zero video limit means no limit, not a limit of zero",
                   Clamped(Vid(v => v.MaxSeconds = 0)).Video.MaxSeconds == 0, ""));

            var watch = new Features.Media.MediaConfig
            {
                Watch = new Features.Media.MediaWatchSettings { MaxHeight = 4000, MaxSeconds = 2 },
                Video = new Features.Media.MediaVideoSettings { CacheMaxMegabytes = 1 },
            };
            watch.Clamp();
            r.Add(("media: a hand-edited watch config keeps a usable height, length and cache size",
                   watch.Watch.MaxHeight <= 1080 && watch.Watch.MaxSeconds >= 5
                   && watch.Video.CacheMaxMegabytes >= 64, ""));
            r.Add(("media: watch playback ships on, with no length limit of its own",
                   new Features.Media.MediaConfig().Watch.PagePlayback
                   && new Features.Media.MediaConfig().Watch.MaxSeconds == 0, ""));

            // It listens publicly, so what it will hand out is the whole of its safety.
            r.Add(("video: only files inside this server's own video cache can ever be served",
                   Features.Media.KmhVideoRelay.InCache(Features.Media.KmhVideoCache.PathFor("abc123defgh", 480))
                   && !Features.Media.KmhVideoRelay.InCache(@"C:\Windows\System32\config\SAM")
                   && !Features.Media.KmhVideoRelay.InCache(System.IO.Path.Combine(Features.Media.KmhVideoCache.Folder, "..", "Config", "Staff.json"))
                   && !Features.Media.KmhVideoRelay.InCache(""), ""));

            r.Add(("video: a cache file is named after the video and its height, and never anything else",
                   Features.Media.KmhVideoCache.PathFor("abc123defgh", 480).EndsWith("abc123defgh_480.mp4", StringComparison.Ordinal)
                   && Features.Media.KmhVideoCache.Safe("../../etc/passwd") == "______etc_passwd"
                   && Features.Media.KmhVideoCache.Safe("") == "unknown",
                   Features.Media.KmhVideoCache.Safe("../../etc/passwd")));

            r.Add(("video: nothing is published while the server is not listening",
                   !Features.Media.KmhVideoRelay.Running
                   && Features.Media.KmhVideoRelay.Publish(Features.Media.KmhVideoCache.PathFor("abc123defgh", 480), "video/mp4").Length == 0, ""));

            r.Add(("video: a request path yields only the token part",
                   Features.Media.KmhVideoRelay.TokenOf("/abcdef123456.mp4?seek=9") == "abcdef123456"
                   && Features.Media.KmhVideoRelay.TokenOf("/") == ""
                   && Features.Media.KmhVideoRelay.TokenOf("/../../secret") == "", ""));

            r.Add(("video: only GET-shaped absolute paths are answered",
                   Features.Media.KmhVideoRelay.ParseRequest("GET /abc.mp4 HTTP/1.1\r\n\r\n", out string vm, out string vp)
                   && vm == "GET" && vp == "/abc.mp4"
                   && !Features.Media.KmhVideoRelay.ParseRequest("GET abc.mp4 HTTP/1.1\r\n", out _, out _)
                   && !Features.Media.KmhVideoRelay.ParseRequest("", out _, out _), ""));

            bool Range(string spec, long len, out long a, out long b)
                => Features.Media.KmhVideoRelay.ParseRange(spec, len, out a, out b);
            r.Add(("video: a player's range is honoured, and a nonsense one is not",
                   Range("bytes=0-", 1000, out long ra, out long rb) && ra == 0 && rb == 999
                   && Range("bytes=100-199", 1000, out ra, out rb) && ra == 100 && rb == 199
                   && Range("bytes=-500", 1000, out ra, out _) && ra == 500
                   && !Range("bytes=5000-", 1000, out _, out _)
                   && !Range("pages=1-2", 1000, out _, out _)
                   && !Range("", 1000, out _, out _), ""));

            bool reversed = !Range("bytes=500-100", 1000, out long za, out long zb) && za == 0 && zb == 999
                         && !Range("bytes=5--5", 1000, out _, out _);
            r.Add(("video: a range that ends before it starts is ignored, never sent with a negative length", reversed,
                   $"bytes=500-100 -> {za}-{zb}"));

            {
                var first = new ServerClient(null, null, createListener: false);
                var second = new ServerClient(null, null, createListener: false);
                var told = new List<(ServerClient Client, string Url)>();
                SubProtocol.KmhRouter.OutboundForTest = (c, kind, data) =>
                {
                    if (kind == SubProtocol.KmhProtocol.Kind.VideoResolved)
                        told.Add((c, Newtonsoft.Json.Linq.JObject.FromObject(data)["watch_url"]?.ToString()));
                };
                try
                {
                    Features.Media.KmhVideoHandler.WaitForTest("selftest-waiters|360", "selftest_video", first, "https://youtu.be/abc123defgh");
                    Features.Media.KmhVideoHandler.WaitForTest("selftest-waiters|360", "selftest_video", second,
                                                               "https://www.youtube.com/watch?v=abc123defgh&t=9");
                    Features.Media.KmhVideoHandler.Finish("selftest-waiters|360", "", "", "selftest: nothing fetched");
                }
                finally
                {
                    SubProtocol.KmhRouter.OutboundForTest = null;
                    Features.Media.KmhVideoHandler.ForgetForTest("selftest_video");
                }
                // Clients match the answer by their own exact text, so one sent back in another form is never seen.
                bool own = told.Count == 2
                        && told.Exists(t => ReferenceEquals(t.Client, first) && t.Url == "https://youtu.be/abc123defgh")
                        && told.Exists(t => ReferenceEquals(t.Client, second) && t.Url == "https://www.youtube.com/watch?v=abc123defgh&t=9");
                r.Add(("video: each player waiting on one fetch is answered with the link they sent", own,
                       string.Join(" | ", told.ConvertAll(t => t.Url))));
            }

            {
                var reader = new Closer();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var head = Features.Media.KmhVideoRelay.ReadHeadAsync(reader, new TrickleStream(), null, 300);
                bool ended = head.Wait(3000);
                long took = sw.ElapsedMilliseconds;
                var writer = new Closer();
                var write = Features.Media.KmhVideoRelay.WriteWithinAsync(writer, new TrickleStream(), new byte[16], 16, 300);
                bool writeEnded = write.Wait(3000);
                bool wired = KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Media.KmhVideoRelay", "ServeAsync").Contains("ReadHeadAsync")
                          && KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Media.KmhVideoRelay", "CopyAsync").Contains("WriteWithinAsync");
                bool ok = ended && head.Result == "" && reader.Closed && writeEnded && !write.Result && writer.Closed && wired;
                r.Add(("video: a header trickled byte by byte, or a peer that stops reading, is cut off at one deadline", ok,
                       $"headEnded={ended} head={(ended ? head.Result.Length : -1)} closed={reader.Closed} after={took} ms; "
                     + $"stalledWrite={(writeEnded ? write.Result.ToString() : "hung")} closed={writer.Closed} wired={wired}"));
            }

            {
                DateTime now = DateTime.UtcNow;
                bool rule = Features.Media.KmhVideoHandler.Joinable(true, now.AddHours(-1), now)
                         && !Features.Media.KmhVideoHandler.Joinable(false, now.AddMinutes(-11), now)
                         && Features.Media.KmhVideoHandler.Joinable(false, now.AddMinutes(-1), now);
                bool wired = KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Media.KmhVideoHandler", "OnResolve").Contains("Joinable");
                const string key = "selftest-replaced|360";
                int left;
                SubProtocol.KmhRouter.OutboundForTest = (c, kind, data) => { };
                try
                {
                    Features.Media.KmhVideoHandler.WaitForTest(key, "selftest_vjob", new ServerClient(null, null, createListener: false), "https://youtu.be/old");
                    object stale = Features.Media.KmhVideoHandler.JobForTest(key);
                    Features.Media.KmhVideoHandler.ForgetForTest("selftest_vjob");
                    Features.Media.KmhVideoHandler.WaitForTest(key, "selftest_vjob", new ServerClient(null, null, createListener: false), "https://youtu.be/new");
                    Features.Media.KmhVideoHandler.FinishForTest(stale, "selftest: the old fetch failed");
                    left = Features.Media.KmhVideoHandler.WaitersForTest(key);
                }
                finally
                {
                    SubProtocol.KmhRouter.OutboundForTest = null;
                    Features.Media.KmhVideoHandler.ForgetForTest("selftest_vjob");
                }
                r.Add(("video: a running fetch is never given up, and a replaced one cannot answer for its successor", rule && wired && left == 1,
                       $"rule={rule} wired={wired} successorWaiters={left} (1 expected)"));
            }

            {
                const string url = "https://cdn.discordapp.com/attachments/1/3/selftest.png";
                bool vets = Features.Chat.ChatImagePolicy.Vet(Features.Chat.ChatConfig.Current, url, false, true, out string vetWhy).Length > 0;
                int fetches = 0;
                var gate = new System.Threading.Tasks.TaskCompletionSource<string>();
                Features.Chat.ChatMediaRefresh.ResetForTest();
                Features.Chat.ChatMediaRefresh.ReacquireForTest = (c, m, a) => { System.Threading.Interlocked.Increment(ref fetches); return gate.Task; };
                try
                {
                    DateTime now = DateTime.UtcNow;
                    var first = Features.Chat.ChatMediaRefresh.Resolve("selftest_ra", "selftest-ref", 1, 2, 3, now);
                    var second = Features.Chat.ChatMediaRefresh.Resolve("selftest_rb", "selftest-ref", 1, 2, 3, now);
                    gate.SetResult(url);
                    bool done = first.Wait(3000) && second.Wait(3000);
                    var again = Features.Chat.ChatMediaRefresh.Resolve("selftest_rc", "selftest-ref", 1, 2, 3, now);
                    bool answered = done && again.Wait(3000) && first.Result.Url.Length > 0 && again.Result.Url == first.Result.Url;
                    int shared = fetches;
                    Features.Chat.ChatMediaRefresh.ReacquireForTest = (c, m, a) => System.Threading.Tasks.Task.FromResult(url);
                    int rationed = 0;
                    for (int i = 0; i <= Features.Chat.ChatMediaRefresh.RefreshesPerMinute; i++)
                        if (Features.Chat.ChatMediaRefresh.Resolve("selftest_flood", "selftest-flood-" + i, 1, 2, 3, now) == null) rationed++;
                    bool ok = vets && answered && shared == 1 && rationed == 1;
                    r.Add(("chat media: a refresh is fetched once, shared, remembered, and one player's fresh lookups are rationed", ok,
                           $"vets={vets}{(vets ? "" : " (" + vetWhy + ")")} answered={answered} discordCalls={shared} (1 expected) refusedOfFlood={rationed}"));
                }
                finally
                {
                    Features.Chat.ChatMediaRefresh.ReacquireForTest = null;
                    Features.Chat.ChatMediaRefresh.ResetForTest();
                }
            }

            {
                Features.Media.KmhMediaHandler.ResetBudgetForTest();
                long now = DateTime.UtcNow.Ticks, mb = 1024 * 1024;
                bool lone = Features.Media.KmhMediaHandler.ChargeBytes("selftest_mb", 40 * mb, now);
                bool over = Features.Media.KmhMediaHandler.ChargeBytes("selftest_mb", mb, now);
                bool other = Features.Media.KmhMediaHandler.ChargeBytes("selftest_mc", 16 * mb, now)
                          && Features.Media.KmhMediaHandler.ChargeBytes("selftest_mc", 16 * mb, now)
                          && !Features.Media.KmhMediaHandler.ChargeBytes("selftest_mc", mb, now);
                bool later = Features.Media.KmhMediaHandler.ChargeBytes("selftest_mb", mb, now + TimeSpan.FromMinutes(2).Ticks);
                Features.Media.KmhMediaHandler.ResetBudgetForTest();
                long queued = 4 * mb;
                var paced = Features.Media.KmhMediaHandler.WaitForRoomAsync(() => queued -= mb / 2, mb, 5000);
                bool waitedForRoom = paced.Wait(3000) && paced.Result && queued <= mb;
                var stuck = Features.Media.KmhMediaHandler.WaitForRoomAsync(() => 4 * mb, mb, 100);
                bool gaveUp = stuck.Wait(3000) && !stuck.Result;
                List<string> calls = KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Media.KmhMediaHandler", "SendAsync");
                bool wired = calls.Contains("ChargeBytes") && calls.Contains("WaitForRoomAsync");
                bool ok = lone && !over && other && later && waitedForRoom && gaveUp && wired;
                r.Add(("media: every send is charged to a per-player budget and paced against the outbox", ok,
                       $"loneLarge={lone} overBudget={over} secondPlayer={other} afterWindow={later} paced={waitedForRoom} gaveUp={gaveUp} wired={wired}"));
            }

            r.Add(("video: a partial answer declares the span it is actually sending",
                   Features.Media.KmhVideoRelay.ResponseHead(true, 100, 199, 1000, "video/mp4")
                       .Contains("Content-Range: bytes 100-199/1000")
                   && Features.Media.KmhVideoRelay.ResponseHead(true, 100, 199, 1000, "video/mp4")
                       .Contains("Content-Length: 100")
                   && Features.Media.KmhVideoRelay.ResponseHead(false, 0, 999, 1000, "video/mp4")
                       .StartsWith("HTTP/1.1 200 OK", StringComparison.Ordinal), ""));

            r.Add(("video: a watch link is recognised, and a lookalike host is not",
                   Features.Media.KmhVideoHandler.VideoIdOf("https://youtu.be/abc123defgh").Length == 11
                   && Features.Media.KmhVideoHandler.VideoIdOf("https://www.youtube.com/watch?v=abc123defgh&t=9").Length == 11
                   && Features.Media.KmhVideoHandler.VideoIdOf("https://youtube.com.attacker.net/watch?v=abc123defgh").Length == 0
                   && Features.Media.KmhVideoHandler.VideoIdOf("not a url").Length == 0, ""));

            // Picture and sound are served separately, so every choice must bring its own sound with it.
            r.Add(("video: every fetch format asks for H.264 and brings sound with it",
                   Features.Media.KmhVideoHelper.Format(480).Contains("vcodec^=avc1")
                   && Features.Media.KmhVideoHelper.Format(480).Contains("height<=480")
                   && Features.Media.KmhVideoHelper.Format(480).Contains("+ba")
                   && !Features.Media.KmhVideoHelper.Format(480).Contains("av01"),
                   Features.Media.KmhVideoHelper.Format(480)));

            var fetchArgs = Features.Media.KmhVideoHelper.FetchArguments(
                "https://www.youtube.com/watch?v=abc123defgh", 480, @"C:\tmp\x.mp4", @"C:\tools\ffmpeg.exe", 2048);
            string fetchShown = string.Join(" ", fetchArgs);

            bool Pair(IReadOnlyList<string> args, string flag, string value)
            {
                for (int i = 0; i + 1 < args.Count; i++)
                    if (args[i] == flag && args[i + 1] == value) return true;
                return false;
            }

            r.Add(("video: an animated png is not mistaken for a still by the image policy",
                   Features.Chat.ChatImagePolicy.LooksLikeImage(cfg, "/stickers/1234.png")
                   && !Features.Chat.ChatMediaUrl.NeedsResolver(cfg, "https://media.discordapp.net/stickers/1234.png"), ""));

            r.Add(("video: a fetch merges into one mp4 with its index at the front",
                   Pair(fetchArgs, "--merge-output-format", "mp4")
                   && Pair(fetchArgs, "--postprocessor-args", "ffmpeg:-movflags +faststart")
                   && Pair(fetchArgs, "--ffmpeg-location", @"C:\tools\ffmpeg.exe")
                   && fetchArgs.Contains("--no-playlist"), fetchShown));

            // 60fps is twice the decoding work for a difference nobody sees in a chat panel.
            r.Add(("video: at the same resolution the lighter frame rate is preferred",
                   Pair(fetchArgs, "-S", "res,+fps"), fetchShown));

            // A machine-wide yt-dlp config could otherwise add arguments of its own to every fetch KMH runs.
            r.Add(("video: the helper is run without whatever config the machine happens to carry",
                   fetchArgs.Count > 0 && fetchArgs[0] == "--ignore-config"
                   && Features.Media.KmhVideoHelper.ProbeArguments("https://www.youtube.com/watch?v=abc123defgh")[0]
                      == "--ignore-config", fetchShown));

            // A stale yt-dlp says so in a warning weeks before it fails; muted, the owner only heard once playback broke.
            string mixed = "WARNING: [youtube] abc123defgh: nsig extraction failed\nERROR: [youtube] abc123defgh: Video unavailable\n";
            r.Add(("video: the helper's warnings reach the owner, and a player is told the error, not a warning",
                   !fetchArgs.Contains("--no-warnings")
                   && !Features.Media.KmhVideoHelper.ProbeArguments("https://www.youtube.com/watch?v=abc123defgh").Contains("--no-warnings")
                   && Features.Media.KmhVideoHelper.ErrorLine(mixed) == "ERROR: [youtube] abc123defgh: Video unavailable"
                   && Features.Media.KmhVideoHelper.OwnerHint("WARNING: You are using an outdated version. Please update yt-dlp").Contains("out of date"),
                   Features.Media.KmhVideoHelper.ErrorLine(mixed)));

            // The link is the last entry and "--" is the one before it, so it can never be read as an option.
            bool Trails(IReadOnlyList<string> args, string url)
                => args.Count >= 2 && args[args.Count - 1] == url && args[args.Count - 2] == "--";

            r.Add(("video: the link is the last argument and sits behind --",
                   Trails(fetchArgs, "https://www.youtube.com/watch?v=abc123defgh")
                   && Trails(Features.Media.KmhVideoHelper.ProbeArguments("https://www.youtube.com/watch?v=abc123defgh"),
                             "https://www.youtube.com/watch?v=abc123defgh"), fetchShown));

            string[] hostile =
            {
                "https://youtu.be/abc123defgh\" --exec \"calc.exe",
                "https://youtu.be/abc123defgh' --exec 'id",
                "https://youtu.be/abc123defgh --exec id",
                "https://youtu.be/abc123defgh;id",
                "https://youtu.be/abc123defgh|id",
                "https://youtu.be/abc123defgh&id",
                "https://youtu.be/abc123defgh&&id",
                "https://youtu.be/abc123defgh$(id)",
                "https://youtu.be/abc123defgh`id`",
                "https://youtu.be/abc123defgh>out",
                "https://youtu.be/abc123defgh\nid",
                "https://youtu.be/abc123defgh\r\n--exec id",
                "https://youtu.be/abc123defgh\tid",
                "https://youtu.be/abc123defgh\u0000id",
                "https://youtu.be/abc 123defgh",
                "--exec=id",
                "-o/tmp/owned",
                "--exec id https://youtu.be/abc123defgh",
                "https://youtu.be/abc123defgh%22%20--exec%20id",
                "https://www.youtube.com/watch?v=abc123defgh%22--exec%20id",
                "https://www.youtube.com/watch?v=%2D%2Dexec%20id",
                "https://youtu.be/abc123defgh#\" --exec \"id",
                "file:///etc/passwd",
                "https://user:pass@youtu.be/abc123defgh",
            };

            // Trailing query junk ('&t=9') is ordinary, so it is not refused here; rebuilding from the id makes it harmless.
            string[] mustRefuse =
            {
                "https://youtu.be/abc123defgh\" --exec \"calc.exe",
                "https://youtu.be/abc123defgh' --exec 'id",
                "https://youtu.be/abc123defgh --exec id",
                "https://youtu.be/abc123defgh|id",
                "https://youtu.be/abc123defgh`id`",
                "https://youtu.be/abc123defgh>out",
                "https://youtu.be/abc123defgh\nid",
                "https://youtu.be/abc123defgh\r\n--exec id",
                "https://youtu.be/abc123defgh\tid",
                "https://youtu.be/abc123defgh\u0000id",
                "https://youtu.be/abc 123defgh",
                "--exec=id",
                "-o/tmp/owned",
                "--exec id https://youtu.be/abc123defgh",
                "https://youtu.be/abc123defgh#\" --exec \"id",
                "file:///etc/passwd",
                "https://user:pass@youtu.be/abc123defgh",
                "https://youtu.be/abc123defgh%22%20--exec%20id",
                "https://www.youtube.com/watch?v=abc123defgh%22--exec%20id",
                "https://www.youtube.com/watch?v=%2D%2Dexec%20id",
            };
            var admitted = new List<string>();
            foreach (string bad in mustRefuse)
                if (Features.Media.KmhVideoHelper.SafeWatchUrlShape(bad, out _)) admitted.Add(bad);
            r.Add(("video: a link carrying another argument or a shell character is refused before anything runs",
                   admitted.Count == 0,
                   admitted.Count == 0 ? $"{mustRefuse.Length} shapes" : "ADMITTED: " + string.Join(" | ", admitted)));

            var survived = new List<string>();
            foreach (string bad in hostile)
            {
                string id = Features.Media.KmhVideoHandler.VideoIdOf(bad);
                if (id.Length == 0) continue;                       // never got as far as a fetch
                string canonical = Features.Media.KmhVideoHelper.CanonicalWatchUrl(id);
                if (canonical != "https://www.youtube.com/watch?v=" + id) { survived.Add(bad); continue; }
                var built = Features.Media.KmhVideoHelper.FetchArguments(canonical, 480, @"C:\tmp\x.mp4", @"C:\tools\ffmpeg.exe", 2048);
                if (built.Count != fetchArgs.Count || !Trails(built, canonical)) { survived.Add(bad); continue; }
                foreach (string a in built)
                    if (a.Contains("--exec") || a.Contains("`") || a.Contains("$(") || a.Contains("\n") || a.Contains("\""))
                    { survived.Add(bad); break; }
            }
            r.Add(("video: nothing a player pasted survives into what the helper is actually given",
                   survived.Count == 0,
                   survived.Count == 0 ? $"{hostile.Length} shapes" : "SURVIVED: " + string.Join(" | ", survived)));

            int benignCount = fetchArgs.Count;
            var leaked = new List<string>();
            foreach (string bad in hostile)
            {
                var args = Features.Media.KmhVideoHelper.FetchArguments(bad, 480, @"C:\tmp\x.mp4", @"C:\tools\ffmpeg.exe", 2048);
                if (args.Count != benignCount || !Trails(args, bad)) leaked.Add(bad);
            }
            r.Add(("video: even handed straight to the builder a hostile link stays one argument and adds none",
                   leaked.Count == 0,
                   leaked.Count == 0 ? $"{hostile.Length} shapes, {benignCount} arguments each" : "LEAKED: " + string.Join(" | ", leaked)));

            r.Add(("video: the link the helper is given is rebuilt from the id, never carried over",
                   Features.Media.KmhVideoHelper.CanonicalWatchUrl("abc123defgh") == "https://www.youtube.com/watch?v=abc123defgh"
                   && Features.Media.KmhVideoHelper.CanonicalWatchUrl("abc123defg\"") == ""
                   && Features.Media.KmhVideoHelper.CanonicalWatchUrl("abc 23defgh") == ""
                   && Features.Media.KmhVideoHelper.CanonicalWatchUrl("--exec=id") == ""
                   && Features.Media.KmhVideoHelper.CanonicalWatchUrl("") == "",
                   Features.Media.KmhVideoHelper.CanonicalWatchUrl("abc123defgh")));

            // A Unicode digit passes IsLetterOrDigit and then maps to '_' in the cache name, so two ids share a file.
            // It has to arrive through the query, which is unescaped: a path segment is percent-encoded before this.
            r.Add(("video: an id is eleven plain ASCII characters, not eleven of anything Unicode calls a digit",
                   Features.Media.KmhVideoHandler.VideoIdOf("https://www.youtube.com/watch?v=abc123defg%D9%A0") == ""
                   && Features.Media.KmhVideoHandler.VideoIdOf("https://www.youtube.com/watch?v=abc123defg%EF%BC%91") == ""
                   && Features.Media.KmhVideoHandler.VideoIdOf("https://www.youtube.com/watch?v=abc123defgh") == "abc123defgh",
                   Features.Media.KmhVideoHandler.VideoIdOf("https://www.youtube.com/watch?v=abc123defg%D9%A0")));

            // The shapes players actually paste must still work, or the guard breaks the feature.
            string[] genuine =
            {
                "https://www.youtube.com/watch?v=abc123defgh",
                "https://www.youtube.com/watch?v=abc123defgh&t=42s",
                "https://youtu.be/abc123defgh",
                "https://youtu.be/abc123defgh?t=42",
                "https://www.youtube.com/shorts/abc123defgh",
                "https://www.youtube.com/embed/abc123defgh",
                "https://m.youtube.com/watch?v=abc123defgh",
                "http://youtube.com/watch?v=abc123defgh",
            };
            var refused = new List<string>();
            foreach (string good in genuine)
            {
                string id = Features.Media.KmhVideoHandler.VideoIdOf(good);
                string canonical = Features.Media.KmhVideoHelper.CanonicalWatchUrl(id);
                if (id != "abc123defgh" || canonical != "https://www.youtube.com/watch?v=abc123defgh"
                    || !Features.Media.KmhVideoHelper.SafeWatchUrlShape(good, out _)
                    || !Features.Media.KmhVideoHelper.SafeWatchUrlShape(canonical, out _))
                    refused.Add(good);
            }
            r.Add(("video: the links players really paste all still resolve to the same fetch",
                   refused.Count == 0,
                   refused.Count == 0 ? $"{genuine.Length} shapes" : "REFUSED: " + string.Join(" | ", refused)));

            // Checks what production hands the OS: a concatenated command line would pass every check above.
            string hostileUrl = "https://youtu.be/abc123defgh\" --exec \"calc.exe";
            var startInfo = Features.Media.KmhVideoHelper.BuildStartInfo(
                @"C:\tools\yt-dlp.exe",
                Features.Media.KmhVideoHelper.FetchArguments(hostileUrl, 480, @"C:\tmp\x.mp4", @"C:\tools\ffmpeg.exe", 2048));
            r.Add(("video: the helper is started from an argument list, never from a command line KMH built",
                   startInfo.Arguments.Length == 0
                   && !startInfo.UseShellExecute
                   && startInfo.CreateNoWindow
                   && startInfo.RedirectStandardOutput && startInfo.RedirectStandardError
                   && startInfo.ArgumentList.Count == fetchArgs.Count
                   && startInfo.ArgumentList[startInfo.ArgumentList.Count - 1] == hostileUrl
                   && startInfo.ArgumentList[startInfo.ArgumentList.Count - 2] == "--",
                   $"Arguments='{startInfo.Arguments}' list={startInfo.ArgumentList.Count}"));

            // The helper is told where to write, so a target outside this server's own cache is refused outright.
            string outsideErr;
            Features.Media.KmhVideoHelper.Fetch("https://www.youtube.com/watch?v=abc123defgh", 480,
                                                Path.Combine(Path.GetTempPath(), "kmh-not-the-cache.mp4"), out outsideErr);
            r.Add(("video: the helper is never told to write outside the video cache",
                   outsideErr == "the video server would not write that file", outsideErr));

            // A configured helper path is how a shell would get named, so only the two binaries KMH looks for pass.
            string toolProbe = Path.Combine(Path.GetTempPath(), "kmh-toolpath-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            bool toolRules;
            try
            {
                Directory.CreateDirectory(toolProbe);
                string real = Path.Combine(toolProbe, "yt-dlp.exe");
                string shell = Path.Combine(toolProbe, "cmd.exe");
                File.WriteAllText(real, "x");
                File.WriteAllText(shell, "x");
                toolRules = Features.Media.KmhVideoHelper.IsSafeToolPath(real, "yt-dlp", out _)
                         && !Features.Media.KmhVideoHelper.IsSafeToolPath(shell, "yt-dlp", out _)
                         && !Features.Media.KmhVideoHelper.IsSafeToolPath(real, "ffmpeg", out _)
                         && !Features.Media.KmhVideoHelper.IsSafeToolPath(toolProbe, "yt-dlp", out _)
                         && !Features.Media.KmhVideoHelper.IsSafeToolPath("", "yt-dlp", out _)
                         && !Features.Media.KmhVideoHelper.IsSafeToolPath(Path.Combine(toolProbe, "missing.exe"), "yt-dlp", out _);
            }
            catch { toolRules = false; }
            finally { try { Directory.Delete(toolProbe, true); } catch { } }
            r.Add(("video: only a real yt-dlp or ffmpeg file is ever started, never a shell", toolRules, ""));

            // Anything a helper prints ends up in a log line, and a control character there rewrites what it reads as.
            r.Add(("video: a helper's own output cannot carry control characters into a log line",
                   !Features.Media.KmhVideoHelper.Trim("boom\r\n2026-01-01 ERROR forged").Contains("\n")
                   && !Features.Media.KmhVideoHelper.Trim("a\u0000b").Contains("\u0000")
                   && Features.Media.KmhVideoHelper.Trim(new string('x', 400)).Length <= 140, ""));

            {
                string[] raws =
                {
                    @"An error occurred trying to start process 'C:\srv\kmh\Tools\yt-dlp.exe' with working directory 'C:\srv\kmh'. Permission denied",
                    "ERROR: [youtube] abc123defgh: Sign in to confirm you're not a bot",
                    "ERROR: [youtube] abc123defgh: Requested format is not available",
                    "ERROR: [youtube] abc123defgh: Private video. Sign in if you've been granted access",
                    "the configured yt-dlp path points at 'evil.exe', not yt-dlp",
                    "the video helper failed",
                };
                var told = new List<string>();
                foreach (string raw in raws) told.Add(Features.Media.KmhVideoHelper.PlayerReason(raw));
                bool clean = told.TrueForAll(t => t.IndexOf('\\') < 0 && t.IndexOf('/') < 0 && !t.Contains("ERROR") && !t.Contains("evil") && !t.Contains("yt-dlp.exe"));
                bool sorted = told[1].Contains("refused this server") && told[2].Contains("need an update") && told[3].Contains("private")
                              && told[0].Contains("not set up") && told[4].Contains("not set up");
                bool hinted = Features.Media.KmhVideoHelper.OwnerHint(raws[2]).Contains("-Force") && Features.Media.KmhVideoHelper.OwnerHint(raws[0]).Contains("chmod");
                int inRun = KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Media.KmhVideoHelper", "Run").FindAll(n => n == "ForPlayer").Count;
                bool wired = inRun == 3 && KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Media.KmhVideoHelper", "Fetch").Contains("ForPlayer")
                             && Features.Media.KmhVideoHelper.ForPlayer(raws[0]) == told[0];
                r.Add(("video: a failed fetch tells the player a category, never tool output or a server path, and gives the owner the fix",
                       clean && sorted && hinted && wired, string.Join(" | ", told) + $" hinted={hinted} wired={wired}"));
            }

            {
                var sent = new List<(ServerClient client, string kind, object data)>();
                var hadOut = SubProtocol.KmhRouter.OutboundForTest;
                var watchCfg = Features.Media.MediaConfig.Current.Watch;
                bool was = watchCfg.PagePlayback, ok = false;
                string detail = "";
                try
                {
                    SubProtocol.KmhRouter.OutboundForTest = (c, k, d) => sent.Add((c, k, d));
                    watchCfg.PagePlayback = true;
                    ServerClient c1 = KmhSecurityMinorSelfTest.Client("selftest_yt_" + Guid.NewGuid().ToString("N").Substring(0, 8));
                    Features.Enforcement.EnforcementAdmission.AdmitUnheldForTest(c1);
                    SubProtocol.KmhHandshakeHandler.SendHelloTo(c1);
                    var hello = sent.Find(s => s.kind == SubProtocol.KmhProtocol.Kind.Hello);
                    var j = hello.data == null ? null : Newtonsoft.Json.Linq.JObject.FromObject(hello.data);
                    bool offered = (bool?)j?["yt_playback"] ?? true, server = (bool?)j?["yt_server"] ?? true;
                    bool running = Features.Media.KmhVideoRelay.Running;
                    ok = j != null && offered == running && server == running;
                    detail = $"relay running={running}, yt_playback={offered}, yt_server={server}";
                }
                catch (Exception ex) { detail = ex.GetType().Name + ": " + ex.Message; }
                finally { SubProtocol.KmhRouter.OutboundForTest = hadOut; watchCfg.PagePlayback = was; }
                r.Add(("video: the hello offers Play here only while the video relay runs, whatever Watch.PagePlayback says", ok, detail));
            }

            r.Add(("video: a served range keeps the connection open for the next one",
                   Features.Media.KmhVideoRelay.ResponseHead(true, 0, 99, 1000, "video/mp4").Contains("keep-alive")
                   && !Features.Media.KmhVideoRelay.ResponseHead(true, 0, 99, 1000, "video/mp4").Contains("Connection: close"), ""));

            r.Add(("video: with no tools installed the server names what is missing instead of hanging",
                   Features.Media.KmhVideoHelper.Available
                   || Features.Media.KmhVideoHelper.MissingTools().Length > 0,
                   Features.Media.KmhVideoHelper.MissingTools()));

            // A fetch still running leaves a .part beside the target, and half a file plays as a truncated video.
            bool cacheRules;
            string probe = Features.Media.KmhVideoCache.PathFor("selftest0001", 144);
            try
            {
                Features.Media.KmhVideoCache.EnsureFolder();
                File.WriteAllText(probe, "x");
                bool whole = Features.Media.KmhVideoCache.Has(probe);
                File.WriteAllText(probe + ".part", "x");
                bool partial = Features.Media.KmhVideoCache.Has(probe);
                cacheRules = whole && !partial && !Features.Media.KmhVideoCache.Has(probe + "-missing");
            }
            catch { cacheRules = false; }
            finally
            {
                try { File.Delete(probe); } catch { }
                try { File.Delete(probe + ".part"); } catch { }
            }
            r.Add(("video: a file still being fetched is not offered as one that is ready", cacheRules, ""));

            // Run against its own folder, or the sweep evicts what players are currently watching.
            bool sweepRules;
            int keptHours = Features.Media.MediaConfig.Current.Video.CacheHours;
            string sandbox = Path.Combine(Path.GetTempPath(), "KMH-SelfTest-VideoCache");
            try
            {
                Features.Media.KmhVideoCache.FolderOverride = sandbox;
                Features.Media.KmhVideoCache.EnsureFolder();
                string oldFile = Features.Media.KmhVideoCache.PathFor("selftestold1", 144);
                string newFile = Features.Media.KmhVideoCache.PathFor("selftestnew1", 144);
                File.WriteAllText(oldFile, "x");
                File.WriteAllText(newFile, "x");
                File.SetLastWriteTimeUtc(oldFile, DateTime.UtcNow.AddHours(-(Math.Max(1, keptHours) + 24)));
                Features.Media.KmhVideoCache.Touch(newFile);
                string[] dead = { oldFile + ".f140.m4a", newFile + ".ytdl", Path.ChangeExtension(newFile, ".temp.mp4"), newFile + ".part" };
                foreach (string d in dead) { File.WriteAllText(d, "x"); File.SetLastWriteTimeUtc(d, DateTime.UtcNow.AddHours(-3)); }
                string liveStream = newFile + ".f251.m4a";
                File.WriteAllText(liveStream, "x");
                File.WriteAllText(Features.Media.KmhVideoCache.FactsOf(newFile), "{}");
                File.SetLastWriteTimeUtc(Features.Media.KmhVideoCache.FactsOf(newFile), DateTime.UtcNow.AddHours(-3));
                Features.Media.KmhVideoCache.Sweep();
                sweepRules = keptHours <= 0 || (!File.Exists(oldFile) && File.Exists(newFile));
                bool leftovers = Array.TrueForAll(dead, d => !File.Exists(d)) && File.Exists(liveStream)
                              && File.Exists(Features.Media.KmhVideoCache.FactsOf(newFile));
                r.Add(("video: a dead fetch's unmerged streams are swept, a running one and a kept video's sidecar are not", leftovers, ""));
            }
            catch { sweepRules = false; }
            finally
            {
                Features.Media.KmhVideoCache.FolderOverride = null;
                try { Directory.Delete(sandbox, true); } catch { }
            }
            r.Add(("video: the sweep drops a stale file and keeps the one in use", sweepRules, $"kept {keptHours}h"));

            int keep = Features.Media.KmhVideoTools.StderrKeepChars;
            string flood = Features.Media.KmhVideoTools.Head(new StringReader("first error\n" + new string('e', keep * 8)), keep);
            r.Add(("video: a tool reporting every frame is kept to its first errors, not held whole in memory",
                   flood.Length == keep && flood.StartsWith("first error", StringComparison.Ordinal)
                   && Features.Media.KmhVideoTools.Head(new StringReader("short"), keep) == "short", $"{flood.Length} chars kept"));

            string clipId = Features.Media.KmhVideoCache.IdentityOf("https://cdn.discordapp.com/attachments/1/2/clip.mp4?ex=1&hm=bad");
            r.Add(("video: a re-signed reference stands in only for the attachment the link names",
                   Features.Media.KmhVideoPrepare.SameAttachment("https://media.discordapp.net/attachments/1/2/clip.mp4?ex=2&hm=new", clipId)
                   && !Features.Media.KmhVideoPrepare.SameAttachment("https://cdn.discordapp.com/attachments/1/3/other.mp4?ex=2&hm=new", clipId)
                   && !Features.Media.KmhVideoPrepare.SameAttachment("https://example.com/attachments/1/2/clip.mp4", clipId)
                   && !Features.Media.KmhVideoPrepare.SameAttachment("", clipId), clipId));
            r.Add(("video: two conversions of one video download into files of their own",
                   Features.Media.KmhVideoCache.SourcePathFor(clipId, "mp4", 720) != Features.Media.KmhVideoCache.SourcePathFor(clipId, "webm", 720)
                   && Features.Media.KmhVideoCache.SourcePathFor(clipId, "mp4", 720) != Features.Media.KmhVideoCache.SourcePathFor(clipId, "mp4", 480)
                   && Path.GetFileName(Features.Media.KmhVideoCache.SourcePathFor(clipId, "mp4", 720)).StartsWith("src_", StringComparison.Ordinal), ""));

            // The title is only learned while fetching, so a cache hit an hour later has nothing else to show.
            bool titleRules;
            string titleBox = Path.Combine(Path.GetTempPath(), "KMH-SelfTest-VideoTitle");
            try
            {
                Features.Media.KmhVideoCache.FolderOverride = titleBox;
                Features.Media.KmhVideoCache.EnsureFolder();
                string clip = Features.Media.KmhVideoCache.PathFor("selftesttitl", 144);
                File.WriteAllText(clip, "x");
                Features.Media.KmhVideoCache.RememberTitle(clip, "A Video Someone Posted");
                titleRules = Features.Media.KmhVideoCache.TitleOf(clip) == "A Video Someone Posted"
                          && Features.Media.KmhVideoCache.TitleOf(clip + "-none") == "";
                Features.Media.KmhVideoCache.RememberTitle(clip, "   ");
                titleRules = titleRules && Features.Media.KmhVideoCache.TitleOf(clip) == "A Video Someone Posted";
            }
            catch { titleRules = false; }
            finally
            {
                Features.Media.KmhVideoCache.FolderOverride = null;
                try { Directory.Delete(titleBox, true); } catch { }
            }
            r.Add(("video: a cached video remembers its title, and an empty one never overwrites it", titleRules, ""));

            // Every fetch is a process, a download and a merge, so a hand-edited number cannot ask for a hundred.
            var wildFetches = Vid(v => v.MaxConcurrentFetches = 999);
            var noFetches   = Vid(v => v.MaxConcurrentFetches = 0);
            wildFetches.Clamp();
            noFetches.Clamp();
            r.Add(("video: concurrent fetches are held between one and a number a server can survive",
                   wildFetches.Video.MaxConcurrentFetches <= 8 && noFetches.Video.MaxConcurrentFetches >= 1
                   && new Features.Media.MediaConfig().Video.MaxConcurrentFetches == 2,
                   $"{wildFetches.Video.MaxConcurrentFetches}/{noFetches.Video.MaxConcurrentFetches}"));

            var wildAge = Vid(v => { v.CacheHours = 999_999; v.MaxFileMegabytes = 999_999; });
            var noAge   = Vid(v => v.CacheHours = 0);
            wildAge.Clamp();
            noAge.Clamp();
            r.Add(("video: a hand-edited cache age is held in a sane range, and zero still means no age limit",
                   wildAge.Video.CacheHours > 0 && wildAge.Video.CacheHours <= 8_760
                   && wildAge.Video.MaxFileMegabytes <= 32_768
                   && noAge.Video.CacheHours == 0,
                   wildAge.Video.CacheHours + "h"));

            // Without this an owner has to know to flatten the ffmpeg archive they unzipped into Tools.
            string toolRoot = Path.Combine(Path.GetTempPath(), "kmh-toolscan-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                string nested = Path.Combine(toolRoot, "Tools", "ffmpeg-master-latest-win64-lgpl", "bin");
                Directory.CreateDirectory(nested);
                string[] dirs = Features.Media.KmhVideoHelper.SearchDirsForTest(toolRoot);
                bool loose  = Array.IndexOf(dirs, Path.Combine(toolRoot, "Tools")) >= 0;
                bool deep   = Array.IndexOf(dirs, nested) >= 0;
                bool oneSub = Array.IndexOf(dirs, Path.Combine(toolRoot, "Tools", "ffmpeg-master-latest-win64-lgpl")) >= 0;
                r.Add(("video: tools are found loose in Tools, and inside an archive folder unzipped there",
                       loose && deep && oneSub,
                       $"loose={loose} sub={oneSub} sub/bin={deep}"));
            }
            finally { try { Directory.Delete(toolRoot, true); } catch { } }

            // ImageSharp's advisories sit in TIFF, EXR and ICC code. A closed decoder set and unparsed profiles keep a
            // future one there unreachable; going back to Configuration.Default would reopen them with every test green.
            {
                var names = new List<string>();
                SixLabors.ImageSharp.Formats.DecoderOptions decoding = Features.Media.KmhMediaTranscode.Decoding();
                foreach (SixLabors.ImageSharp.Formats.IImageFormat f in decoding.Configuration.ImageFormats)
                    names.Add(f.Name.ToUpperInvariant());
                names.Sort(StringComparer.Ordinal);
                bool closed = string.Join(",", names) == "BMP,GIF,JPEG,PNG,WEBP" && decoding.SkipMetadata
                           && decoding.ColorProfileHandling == SixLabors.ImageSharp.Formats.ColorProfileHandling.Preserve;
                r.Add(("media: the image decoder set is exactly PNG, JPEG, GIF, WebP and BMP, with metadata skipped and ICC never converted", closed,
                       string.Join(",", names) + " icc=" + decoding.ColorProfileHandling));

                // A minimal little-endian TIFF: header, one IFD with a 1x1 image. Refused before any TIFF code runs.
                byte[] tiff = { 0x49, 0x49, 0x2A, 0x00, 0x08, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x01, 0x03, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 };
                string tiffVerdict;
                try { using (Image.Load(Features.Media.KmhMediaTranscode.Decoding(), tiff)) tiffVerdict = "DECODED"; }
                catch (UnknownImageFormatException) { tiffVerdict = "refused as an unknown format"; }
                catch (Exception ex) { tiffVerdict = "threw " + ex.GetType().Name; }
                r.Add(("media: a TIFF never reaches ImageSharp's TIFF decoder", tiffVerdict == "refused as an unknown format", tiffVerdict));
            }

            {
                // A resolve is an outbound fetch made on a player's word, so each player has a window of their own.
                var limit = new Features.Media.MediaConfig();
                limit.Fetch.MaxResolvesPerWindow = 2;
                string who = "selftest_res_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                bool first = Features.Media.KmhMediaHandler.AllowResolve(who, limit) && Features.Media.KmhMediaHandler.AllowResolve(who, limit);
                bool third = Features.Media.KmhMediaHandler.AllowResolve(who, limit);
                bool other = Features.Media.KmhMediaHandler.AllowResolve(who + "x", limit);
                r.Add(("media: resolves are limited per player per window", first && !third && other,
                       $"first two={first} third={third} another player={other}"));
            }

            {
                // A file allowed past the cache size is swept right after its download, then fetched again on the next ask.
                var v = new Features.Media.MediaVideoSettings { MaxFileMegabytes = 4096, CacheMaxMegabytes = 1024 };
                bool fetchCapped = v.FetchLimitMegabytes == 1024 && new Features.Media.MediaVideoSettings().FetchLimitMegabytes == 2048;
                bool used = KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Media.KmhVideoHelper", "Fetch").Contains("get_FetchLimitMegabytes");
                r.Add(("media: a video download never exceeds what the cache can hold", fetchCapped && used,
                       $"limit with a 1024 MB cache={v.FetchLimitMegabytes}, fetch uses it={used}"));
            }

            Conversion(r);
            ConversionWithRealTools(r);
            return r;
        }

        private const string Mp4 = Features.Media.KmhVideoConvert.Mp4H264Aac, Webm = Features.Media.KmhVideoConvert.WebmVp8Vorbis,
                             WebmSilent = Features.Media.KmhVideoConvert.WebmVp8;

        private static Features.Media.KmhVideoProbe.Facts Clip(string codec, string pix = "yuv420p", string audio = "aac",
                                                              string container = "mov,mp4,m4a,3gp,3g2,mj2", int w = 1280, int h = 720,
                                                              double fps = 30, double seconds = 10)
            => new Features.Media.KmhVideoProbe.Facts
            {
                Container = container, HasVideo = true, VideoCodec = codec, PixFmt = pix, Width = w, Height = h, Fps = fps, NominalFps = fps,
                Seconds = seconds, HasAudio = audio.Length > 0, AudioCodec = audio, AudioProfile = audio == "aac" ? "LC" : "",
            };

        // What a player's game decodes is judged from the file's own streams, never its name; anything else is converted.
        private static void Conversion(List<(string, bool, string)> r)
        {
            Features.Media.KmhVideoConvert.Plan D(Features.Media.KmhVideoProbe.Facts f, string profile = Mp4)
                => Features.Media.KmhVideoConvert.Decide(f, profile, 720, 600);
            string Why(Features.Media.KmhVideoConvert.Plan p) => $"{p.Action} ({string.Join(", ", p.Why)}{p.Reason})";
            const Features.Media.KmhVideoConvert.Action Remux = Features.Media.KmhVideoConvert.Action.Remux,
                                                        Convert = Features.Media.KmhVideoConvert.Action.Convert,
                                                        Refuse = Features.Media.KmhVideoConvert.Action.Refuse;

            var plain = D(Clip("h264"));
            var plainWebm = D(Clip("h264"), Webm);
            r.Add(("video: H.264 with AAC in MP4 is copied as it is for 1.7, and converted for 1.6 on Linux",
                   plain.Action == Remux && plainWebm.Action == Convert, $"{Why(plain)}; webm {Why(plainWebm)}"));

            var hdr = Clip("hevc", "yuv420p10le", w: 3840, h: 2160, fps: 60); hdr.Transfer = "smpte2084";
            var hdrPlan = D(hdr);
            r.Add(("video: 4K HDR HEVC at 60 fps is converted to 720p, tone-mapped, for both games",
                   hdrPlan.Action == Convert && hdrPlan.Height == 720 && hdrPlan.Fps == 60 && hdrPlan.Why.Contains("HDR")
                   && hdrPlan.Why.Contains("video codec hevc") && D(hdr, Webm).Action == Convert, Why(hdrPlan)));

            var vp9 = D(Clip("vp9", audio: "opus", container: "matroska,webm"));
            var av1 = D(Clip("av1", audio: "opus", container: "matroska,webm"));
            var avi = D(Clip("h264", container: "avi"));
            r.Add(("video: VP9, AV1 and anything in AVI are converted, even a codec the game reads",
                   vp9.Action == Convert && av1.Action == Convert && avi.Action == Convert && avi.Why.Contains("container avi"),
                   $"vp9 {Why(vp9)}; av1 {Why(av1)}; avi {Why(avi)}"));

            var rotated = Clip("h264"); rotated.Rotation = 90;
            var vfr = Clip("h264"); vfr.Fps = 15.3;
            var interlaced = Clip("h264"); interlaced.FieldOrder = "tt";
            var anamorphic = Clip("h264"); anamorphic.SarNum = 4; anamorphic.SarDen = 3;
            var high444 = Clip("h264", "yuv444p");
            var odd = Clip("h264", w: 641, h: 361);
            var each = new[] { D(rotated), D(vfr), D(interlaced), D(anamorphic), D(high444), D(odd), D(Clip("h264", audio: "pcm_s16le")) };
            r.Add(("video: rotation, variable rate, interlacing, stretched pixels, 4:4:4, odd sizes and PCM sound are converted",
                   Array.TrueForAll(each, p => p.Action == Convert) && D(rotated).Height == 720,
                   string.Join("; ", Array.ConvertAll(each, Why))));

            var silent = D(Clip("vp8", audio: "vorbis", container: "matroska,webm"), WebmSilent);
            var vorbis = D(Clip("vp8", audio: "vorbis", container: "matroska,webm"), Webm);
            r.Add(("video: VP8 with Vorbis is copied for 1.6 on Linux, and copied without sound where the game plays none",
                   vorbis.Action == Remux && vorbis.Audio && silent.Action == Remux && !silent.Audio, $"{Why(vorbis)}; silent {Why(silent)}"));

            var none = new Features.Media.KmhVideoProbe.Facts { Error = "that file has no picture to play" };
            var huge = D(Clip("h264", w: 16384, h: 9216));
            var longClip = D(Clip("h264", seconds: 3600));
            r.Add(("video: no picture, a frame over 8192 pixels and a clip over the length limit are refused before ffmpeg runs",
                   D(none).Action == Refuse && huge.Action == Refuse && longClip.Action == Refuse, $"{Why(D(none))}; {Why(huge)}; {Why(longClip)}"));

            var cover = Features.Media.KmhVideoProbe.Parse(
                "{\"format\":{\"format_name\":\"mov,mp4\",\"duration\":\"5.0\"},\"streams\":["
                + "{\"codec_type\":\"video\",\"codec_name\":\"mjpeg\",\"width\":600,\"height\":600,\"disposition\":{\"attached_pic\":1}},"
                + "{\"codec_type\":\"audio\",\"codec_name\":\"aac\",\"profile\":\"LC\",\"channels\":2},"
                + "{\"codec_type\":\"video\",\"codec_name\":\"h264\",\"pix_fmt\":\"yuv420p\",\"width\":1920,\"height\":1080,"
                + "\"avg_frame_rate\":\"30/1\",\"r_frame_rate\":\"30/1\",\"side_data_list\":[{\"rotation\":-90}]}]}");
            var audioOnly = Features.Media.KmhVideoProbe.Parse("{\"format\":{\"format_name\":\"mp3\"},\"streams\":[{\"codec_type\":\"audio\",\"codec_name\":\"mp3\"}]}");
            var junk = Features.Media.KmhVideoProbe.Parse("<html>not json</html>");
            r.Add(("video: the probe skips cover art, reads rotation, and refuses sound-only files and junk",
                   cover.VideoCodec == "h264" && cover.Width == 1920 && cover.Rotation != 0 && cover.HasAudio && cover.Seconds == 5.0
                   && audioOnly.Error.Length > 0 && junk.Error.Length > 0,
                   $"picked {cover.VideoCodec} {cover.Width}x{cover.Height} rot {cover.Rotation}; audio-only '{audioOnly.Error}'; junk '{junk.Error}'"));

            // A name like "concat:..." or "-i" must stay a local file: every path goes in as file:, and only file input is allowed.
            string evil = "concat:a.mp4|b.mp4";
            var convert = Features.Media.KmhVideoConvert.ConvertArguments(hdr, hdrPlan, evil, "out.part", Mp4, "libopenh264", true, 2, 600);
            var remux = Features.Media.KmhVideoConvert.RemuxArguments(evil, "out.part", Mp4, true);
            var probe = Features.Media.KmhVideoProbe.Arguments(evil);
            bool Fenced(IReadOnlyList<string> a, string whitelist)
            {
                var list = new List<string>(a);
                int w = list.IndexOf("-protocol_whitelist"), i = list.IndexOf("-i");
                return w >= 0 && w + 1 < list.Count && list[w + 1] == whitelist && !list.Contains(evil)
                    && (i < 0 || list[i + 1] == "file:" + evil);
            }
            bool fenced = Fenced(convert, "file,pipe") && Fenced(remux, "file,pipe") && Fenced(probe, "file")
                       && new List<string>(convert).Contains("-map_metadata") && new List<string>(convert).Contains("-t");
            string chain = Features.Media.KmhVideoConvert.Filters(hdr, hdrPlan, true);
            bool tone = chain.Contains("tonemap=") && !Features.Media.KmhVideoConvert.Filters(Clip("h264"), plain, true).Contains("tonemap=")
                     && chain.EndsWith("format=yuv420p", StringComparison.Ordinal);
            r.Add(("video: ffmpeg and ffprobe read only local files, drop metadata, stop at the length limit, and tone-map only HDR",
                   fenced && tone, $"fenced={fenced} toneMap={tone}"));
        }

        // Set KMH_MEDIA_FIXTURES to a folder of sample videos and put the media tools first on PATH: each is converted and read back.
        private static void ConversionWithRealTools(List<(string, bool, string)> r)
        {
            const string Name = "video: every sample converts to a file the player's game decodes, with a thumbnail";
            string dir = Environment.GetEnvironmentVariable("KMH_MEDIA_FIXTURES") ?? "";
            if (dir.Length == 0 || !Directory.Exists(dir))
            {
                r.Add(Diagnostics.KmhSelfTestResult.Skipped(Name, "KMH_MEDIA_FIXTURES is not set to a folder of sample videos"));
                return;
            }
            Features.Media.KmhVideoTools.ResetForTest();
            string outDir = Path.Combine(Path.GetTempPath(), "kmh-video-selftest-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(outDir);
            try
            {
                var cases = new List<(string File, string Profile)>();
                foreach (string f in new[] { "h264_aac.mp4", "hevc10_hdr_4k60.mp4", "vp9_opus.mkv", "av1_opus.webm", "vp8_vorbis.webm",
                                             "mpeg4_mp3.avi", "h264_pcm.mov", "rotated90.mp4", "vfr.mp4", "noaudio.mp4", "interlaced.mp4",
                                             "odd.mp4", "anamorphic.mp4", "h264_444.mp4", "h264_1080p60.mp4" })
                    cases.Add((f, Mp4));
                foreach (string f in new[] { "h264_aac.mp4", "hevc10_hdr_4k60.mp4", "av1_opus.webm", "vp8_vorbis.webm", "noaudio.mp4" })
                    cases.Add((f, Webm));
                foreach (string f in new[] { "h264_aac.mp4", "vp8_vorbis.webm" }) cases.Add((f, WebmSilent));

                foreach ((string file, string profile) in cases)
                {
                    string src = Path.Combine(dir, file);
                    string target = Path.Combine(outDir, $"{Path.GetFileNameWithoutExtension(file)}_{profile}.{Features.Media.KmhVideoConvert.Extension(profile)}");
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var facts = Features.Media.KmhVideoProbe.Read(src);
                    var made = Features.Media.KmhVideoConvert.Make(facts, src, target, profile, 720, 600, null);
                    var m = made.Made;
                    bool mp4 = profile == Mp4;
                    bool codecs = m != null && m.VideoCodec == (mp4 ? "h264" : "vp8") && m.PixFmt == "yuv420p" && m.Height <= 720
                               && (profile == WebmSilent ? !m.HasAudio : !m.HasAudio || m.AudioCodec == (mp4 ? "aac" : "vorbis"))
                               && m.HasAudio == (facts.HasAudio && profile != WebmSilent);
                    bool shape = m != null && (file != "rotated90.mp4" || m.Height > m.Width) && m.SquarePixels && !m.Hdr && !m.Interlaced;
                    string thumb = Features.Media.KmhVideoCache.ThumbOf(target);
                    if (m != null) Features.Media.KmhVideoConvert.Thumbnail(target, thumb, m.Seconds);
                    bool jpeg = File.Exists(thumb) && new FileInfo(thumb).Length > 100 && File.ReadAllBytes(thumb)[0] == 0xFF;
                    if (jpeg) { ImageInfo size = Image.Identify(Features.Media.KmhMediaTranscode.Decoding(), File.ReadAllBytes(thumb)); jpeg = Math.Max(size.Width, size.Height) <= 640; }
                    bool ok = made.Error.Length == 0 && codecs && shape && jpeg && File.Exists(target) && !File.Exists(target + ".part");
                    r.Add(($"{Name}: {file} as {profile}", ok,
                           m == null ? made.Error
                                     : $"{facts.VideoCodec}/{facts.AudioCodec} {facts.Width}x{facts.Height} -> {m.VideoCodec}/{m.AudioCodec} {m.Width}x{m.Height} "
                                       + $"{m.Fps:0.##} fps {m.Seconds:0.0} s, thumb={jpeg}, {sw.ElapsedMilliseconds} ms"));
                }

                foreach (string file in new[] { "zero.mp4", "fake.mp4", "truncated.mp4" })
                {
                    string src = Path.Combine(dir, file);
                    string target = Path.Combine(outDir, Path.GetFileNameWithoutExtension(file) + "_bad.mp4");
                    var made = Features.Media.KmhVideoConvert.Make(Features.Media.KmhVideoProbe.Read(src), src, target, Mp4, 720, 600, null);
                    // Refused, or (a cut-off file whose start is intact) converted into one that plays: never a broken file.
                    bool ok = made.Error.Length > 0 ? !File.Exists(target) : made.Made != null && made.Made.VideoCodec == "h264";
                    bool leftover = Directory.GetFiles(outDir, "*.part").Length > 0;
                    r.Add(($"video: a broken or fake file never yields a broken one: {file}", ok && !leftover,
                           made.Error.Length > 0 ? "refused: " + made.Error : "converted the intact part"));
                }
            }
            finally
            {
                try { Directory.Delete(outDir, true); } catch { }
                Features.Media.KmhVideoTools.ResetForTest();
            }
        }

        private static Features.Media.MediaConfig Clamped(Features.Media.MediaConfig c) { c.Clamp(); return c; }

        // One block overridden on an otherwise stock config, so a clamping check reads as the value it is about.
        private static Features.Media.MediaConfig Img(System.Action<Features.Media.MediaImageSettings> set)
        { var c = new Features.Media.MediaConfig(); set(c.Images); return c; }

        private static Features.Media.MediaConfig Vid(System.Action<Features.Media.MediaVideoSettings> set)
        { var c = new Features.Media.MediaConfig(); set(c.Video); return c; }

        // A genuine WebP, so the decoder is fed the real format with no network and no checked-in binary.
        private static byte[] MakeWebp(int frames, int w, int h)
        {
            // Deliberately noisy: a flat-colour fixture compresses so far that the output-cap check proves nothing.
            using var image = new Image<Rgba32>(w, h);
            Paint(image.Frames.RootFrame, 0);
            for (int f = 1; f < frames; f++)
            {
                using var frame = new Image<Rgba32>(w, h);
                Paint(frame.Frames.RootFrame, f);
                image.Frames.AddFrame(frame.Frames.RootFrame);
            }
            foreach (ImageFrame<Rgba32> fr in image.Frames)
            {
                try { fr.Metadata.GetWebpMetadata().FrameDelay = 80; } catch { }
            }
            using var ms = new MemoryStream();
            image.Save(ms, new WebpEncoder { FileFormat = WebpFileFormatType.Lossless });
            return ms.ToArray();
        }

        // A deterministic scatter - same bytes every run, but nothing an encoder can collapse.
        private static void Paint(ImageFrame<Rgba32> frame, int seed)
        {
            uint state = (uint)(seed * 2654435761u + 12345u);
            for (int y = 0; y < frame.Height; y++)
                for (int x = 0; x < frame.Width; x++)
                {
                    state ^= state << 13; state ^= state >> 17; state ^= state << 5;
                    frame[x, y] = new Rgba32((byte)state, (byte)(state >> 8), (byte)(state >> 16), 255);
                }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;

namespace KMHServerAddon.Features.Media
{
    // Every argument is fixed here or computed from ffprobe's numbers; nothing a player sent reaches ffmpeg.
    internal static class KmhVideoConvert
    {
        // What a player's game decodes. RimWorld 1.7 (Waylith) plays H.264 8-bit 4:2:0 with AAC-LC in MP4 on every
        // path and VP8 in WebM without sound; 1.6 (Unity) on Linux plays only VP8 and Vorbis in WebM.
        internal const string Mp4H264Aac = "mp4-h264-aac";
        internal const string WebmVp8Vorbis = "webm-vp8-vorbis";
        internal const string WebmVp8 = "webm-vp8";

        internal static string Profile(string asked)
            => asked == WebmVp8Vorbis || asked == WebmVp8 ? asked : Mp4H264Aac;

        internal static string Extension(string profile) => profile == Mp4H264Aac ? "mp4" : "webm";

        internal static bool CanMake(string profile)
            => profile == Mp4H264Aac ? KmhVideoTools.CanMakeMp4
             : profile == WebmVp8Vorbis ? KmhVideoTools.CanMakeWebm
             : KmhVideoTools.Ready() && KmhVideoTools.HasEncoder("libvpx");

        internal enum Action { Refuse, Remux, Convert }

        internal sealed class Plan
        {
            public Action Action;
            public string Reason = "";
            public int Height, Fps;
            public bool Audio;
            public List<string> Why = new List<string>();
        }

        internal const int MaxFps = 60;
        internal const int MaxSourceSide = 8192;

        internal static Plan Decide(KmhVideoProbe.Facts f, string profile, int maxHeight, int maxSeconds)
        {
            var p = new Plan();
            if (f == null || f.Error.Length > 0) { p.Action = Action.Refuse; p.Reason = f?.Error ?? "unreadable"; return p; }
            if (f.Width > MaxSourceSide || f.Height > MaxSourceSide)
            { p.Action = Action.Refuse; p.Reason = $"that video is {f.Width}x{f.Height}, larger than this server converts"; return p; }
            if (maxSeconds > 0 && f.Seconds > maxSeconds + 1)
            {
                p.Action = Action.Refuse;
                p.Reason = $"too long to play here - {Clock(f.Seconds)}, and this server's limit is {Clock(maxSeconds)}";
                return p;
            }

            bool upright = f.Rotation == 0;
            int shown = upright || f.Rotation == 180 ? f.Height : f.Width;
            p.Height = Math.Min(maxHeight, Even(shown));
            p.Fps = TargetFps(f.Fps > 0 ? f.Fps : f.NominalFps);
            p.Audio = f.HasAudio && profile != WebmVp8;

            if (profile == Mp4H264Aac)
            {
                if (f.VideoCodec != "h264") p.Why.Add("video codec " + f.VideoCodec);
                if (f.VideoCodec == "h264" && !f.EightBit420) p.Why.Add("pixel format " + f.PixFmt);
                if (f.HasAudio && !(f.AudioCodec == "aac" && (f.AudioProfile == "LC" || f.AudioProfile.Length == 0))) p.Why.Add("audio " + f.AudioCodec);
                if (!MovOrMatroska(f.Container)) p.Why.Add("container " + f.Container);
            }
            else
            {
                if (f.VideoCodec != "vp8") p.Why.Add("video codec " + f.VideoCodec);
                if (f.VideoCodec == "vp8" && !f.EightBit420) p.Why.Add("pixel format " + f.PixFmt);
                if (p.Audio && f.AudioCodec != "vorbis") p.Why.Add("audio " + f.AudioCodec);
                if (!f.Container.Contains("matroska") && !f.Container.Contains("webm")) p.Why.Add("container " + f.Container);
            }
            if (f.Hdr) p.Why.Add("HDR");
            if (f.Interlaced) p.Why.Add("interlaced");
            if (!upright) p.Why.Add("rotated " + f.Rotation);
            if (!f.SquarePixels) p.Why.Add("non-square pixels");
            if (f.VariableRate) p.Why.Add("variable frame rate");
            if ((f.Fps > MaxFps + 0.5) || (f.NominalFps > MaxFps + 0.5)) p.Why.Add("over 60 fps");
            if (shown > maxHeight) p.Why.Add($"taller than {maxHeight}p");
            if ((f.Width & 1) == 1 || (f.Height & 1) == 1) p.Why.Add("odd size");

            p.Action = p.Why.Count == 0 ? Action.Remux : Action.Convert;
            return p;
        }

        // Copying streams out of AVI loses B-frame timing; only these containers remux cleanly into the targets.
        private static bool MovOrMatroska(string container)
            => container.Contains("mp4") || container.Contains("mov") || container.Contains("matroska") || container.Contains("webm");

        internal static int TargetFps(double source)
        {
            if (source <= 0 || double.IsNaN(source)) return 30;
            if (source > MaxFps) return MaxFps;
            return Math.Max(1, (int)Math.Round(source));
        }

        private static int Even(int n) => Math.Max(2, n - (n & 1));

        // Shared head: no stdin, local files only, no metadata or chapters carried over, first picture and sound only.
        private static List<string> Head(string source, int threads)
            => new List<string>
            {
                "-hide_banner", "-nostdin", "-nostats", "-v", "error", "-y",
                "-protocol_whitelist", "file,pipe",
                "-threads", threads.ToString(CultureInfo.InvariantCulture),
                "-i", KmhVideoTools.FileArg(source),
                "-map", "0:v:0", "-map", "0:a:0?", "-sn", "-dn",
                "-map_metadata", "-1", "-map_chapters", "-1",
            };

        internal static IReadOnlyList<string> RemuxArguments(string source, string target, string profile, bool audio)
        {
            var a = Head(source, 1);
            a.AddRange(new[] { "-c", "copy" });
            if (!audio) a.Add("-an");
            if (profile == Mp4H264Aac) a.AddRange(new[] { "-movflags", "+faststart", "-f", "mp4" });
            else a.AddRange(new[] { "-f", "webm" });
            a.AddRange(new[] { "-progress", "pipe:1", KmhVideoTools.FileArg(target) });
            return a;
        }

        internal static string Filters(KmhVideoProbe.Facts f, Plan p, bool toneMap)
        {
            var chain = new List<string>();
            if (f.Interlaced) chain.Add("bwdif=mode=send_frame:parity=auto:deint=interlaced");
            // zscale linearises the PQ or HLG signal so tonemap can fold it into the SDR range a player's screen gets.
            if (f.Hdr && toneMap)
                chain.Add("zscale=t=linear:npl=100,format=gbrpf32le,zscale=p=bt709,tonemap=tonemap=hable:desat=0,zscale=t=bt709:m=bt709:r=tv");
            if (!f.SquarePixels) chain.Add("scale=trunc(iw*sar/2)*2:ih,setsar=1");
            int w = (int)Math.Round(p.Height * 16.0 / 9.0);
            chain.Add($"scale=w='min(iw,{w})':h='min(ih,{p.Height})':force_original_aspect_ratio=decrease:force_divisible_by=2");
            chain.Add("setsar=1");
            chain.Add("format=yuv420p");
            return string.Join(",", chain);
        }

        internal static int VideoBitrate(int height, int fps)
        {
            int k = height <= 360 ? 900 : height <= 480 ? 1500 : height <= 720 ? 3000 : 6000;
            return fps > 30 ? k * 3 / 2 : k;
        }

        internal static IReadOnlyList<string> ConvertArguments(KmhVideoProbe.Facts f, Plan p, string source, string target,
                                                              string profile, string h264, bool toneMap, int threads, int maxSeconds)
        {
            var a = Head(source, threads);
            if (maxSeconds > 0) a.AddRange(new[] { "-t", maxSeconds.ToString(CultureInfo.InvariantCulture) });
            string fps = p.Fps.ToString(CultureInfo.InvariantCulture);
            string gop = (p.Fps * 2).ToString(CultureInfo.InvariantCulture);
            int kbps = VideoBitrate(p.Height, p.Fps);
            a.AddRange(new[] { "-vf", Filters(f, p, toneMap), "-fps_mode", "cfr", "-r", fps });

            if (profile == Mp4H264Aac)
            {
                if (h264 == "libx264")
                    a.AddRange(new[] { "-c:v", "libx264", "-preset", "veryfast", "-crf", "23", "-profile:v", "high",
                                       "-maxrate", kbps + "k", "-bufsize", (kbps * 2) + "k" });
                else
                    a.AddRange(new[] { "-c:v", "libopenh264", "-b:v", kbps + "k", "-maxrate", (kbps * 3 / 2) + "k",
                                       "-allow_skip_frames", "0" });
                a.AddRange(new[] { "-g", gop, "-pix_fmt", "yuv420p", "-threads", threads.ToString(CultureInfo.InvariantCulture) });
                if (p.Audio) a.AddRange(new[] { "-c:a", "aac", "-b:a", "128k", "-ac", "2", "-ar", "48000" });
                else a.Add("-an");
                a.AddRange(new[] { "-movflags", "+faststart", "-f", "mp4" });
            }
            else
            {
                a.AddRange(new[] { "-c:v", "libvpx", "-deadline", "realtime", "-cpu-used", "8", "-b:v", kbps + "k",
                                   "-crf", "10", "-qmin", "4", "-qmax", "48", "-auto-alt-ref", "0", "-lag-in-frames", "0",
                                   "-g", gop, "-threads", threads.ToString(CultureInfo.InvariantCulture) });
                if (p.Audio) a.AddRange(new[] { "-c:a", "libvorbis", "-q:a", "4", "-ac", "2", "-ar", "48000" });
                else a.Add("-an");
                a.AddRange(new[] { "-f", "webm" });
            }
            a.AddRange(new[] { "-progress", "pipe:1", KmhVideoTools.FileArg(target) });
            return a;
        }

        // One frame early in the clip, small, from the converted file so HDR and rotation are already settled.
        // Bounded on the longer side: a phone video's thumbnail came out taller than any client accepts.
        internal static IReadOnlyList<string> ThumbnailArguments(string video, string thumb, double seconds)
        {
            double at = seconds > 2 ? Math.Min(1.0, seconds * 0.1) : 0;
            return new List<string>
            {
                "-hide_banner", "-nostdin", "-nostats", "-v", "error", "-y",
                "-protocol_whitelist", "file",
                "-ss", at.ToString("0.###", CultureInfo.InvariantCulture),
                "-i", KmhVideoTools.FileArg(video),
                "-frames:v", "1", "-an",
                "-vf", "scale=w='min(iw,640)':h='min(ih,640)':force_original_aspect_ratio=decrease:force_divisible_by=2,format=yuvj420p",
                "-q:v", "5", "-f", "image2", "-c:v", "mjpeg",
                KmhVideoTools.FileArg(thumb),
            };
        }

        // "out_time_us=12345678" from -progress; percent of what will be written.
        internal static int ProgressPercent(string line, double seconds)
        {
            if (seconds <= 0 || string.IsNullOrEmpty(line)) return -1;
            const string key = "out_time_us=";
            if (!line.StartsWith(key, StringComparison.Ordinal)) return -1;
            if (!long.TryParse(line.Substring(key.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out long us) || us < 0) return -1;
            return (int)Math.Max(0, Math.Min(99, us / 1e6 / seconds * 100));
        }

        internal sealed class Outcome
        {
            public string Error = "";
            public KmhVideoProbe.Facts Made;
        }

        private static SemaphoreSlim _slots;
        private static int _slotCount;

        private static SemaphoreSlim Slots(int count)
        {
            if (_slots == null || _slotCount != count) { _slots = new SemaphoreSlim(count, count); _slotCount = count; }
            return _slots;
        }

        // Makes `target` in the asked profile from a local source, then reads the result back: a file that does not
        // match what the player's game decodes is never sent.
        internal static Outcome Make(KmhVideoProbe.Facts facts, string source, string target, string profile, int maxHeight,
                                     int maxSeconds, Action<int> progress)
        {
            var o = new Outcome();
            MediaConfig cfg = MediaConfig.Current;
            Plan plan = Decide(facts, profile, maxHeight, maxSeconds);
            if (plan.Action == Action.Refuse) { o.Error = plan.Reason; return o; }

            string part = target + ".part";
            SemaphoreSlim slots = Slots(Math.Max(1, cfg.Video.MaxConcurrentConversions));
            if (!slots.Wait(TimeSpan.FromMinutes(cfg.Video.ConvertMinutes))) { o.Error = "the server is busy converting other videos - try again shortly"; return o; }
            try
            {
                IReadOnlyList<string> args = plan.Action == Action.Remux
                    ? RemuxArguments(source, part, profile, plan.Audio)
                    : ConvertArguments(facts, plan, source, part, profile, KmhVideoTools.H264Encoder, KmhVideoTools.CanToneMap,
                                       cfg.Video.ConvertThreads, maxSeconds);
                if (plan.Action == Action.Convert)
                    Diagnostics.ServerLog.Info($"Video server: converting ({string.Join(", ", plan.Why)}) to {profile} at {plan.Height}p.");

                double length = maxSeconds > 0 && facts.Seconds > maxSeconds ? maxSeconds : facts.Seconds;
                KmhVideoTools.Run(KmhVideoTools.Ffmpeg(), args, cfg.Video.ConvertMinutes * 60_000,
                                  line => { int pc = ProgressPercent(line, length); if (pc >= 0) progress?.Invoke(pc); },
                                  out string error);
                if (error.Length > 0 || !File.Exists(part))
                {
                    Diagnostics.ServerLog.Warn($"Video server: ffmpeg failed - {error}");
                    TryDelete(part);
                    o.Error = error == "took too long" ? "converting it took too long" : "the server could not convert that video";
                    return o;
                }

                KmhVideoProbe.Facts made = KmhVideoProbe.Read(part);
                Plan check = Decide(made, profile, maxHeight, 0);
                if (made.Error.Length > 0 || check.Action != Action.Remux)
                {
                    Diagnostics.ServerLog.Warn($"Video server: the converted file still needs {string.Join(", ", check.Why)} {made.Error} - not sent.");
                    TryDelete(part);
                    o.Error = "the server could not convert that video";
                    return o;
                }
                TryDelete(target);
                File.Move(part, target);
                o.Made = made;
                return o;
            }
            finally { slots.Release(); }
        }

        internal static void Thumbnail(string video, string thumb, double seconds)
        {
            string part = thumb + ".part";
            KmhVideoTools.Run(KmhVideoTools.Ffmpeg(), ThumbnailArguments(video, part, seconds), 60_000, null, out string error);
            if (error.Length > 0 || !File.Exists(part)) { TryDelete(part); return; }
            TryDelete(thumb);
            try { File.Move(part, thumb); } catch { TryDelete(part); }
        }

        internal static string Clock(double seconds)
        {
            int total = (int)Math.Max(0, seconds);
            int h = total / 3600, m = total % 3600 / 60, s = total % 60;
            return h > 0 ? $"{h}:{m:00}:{s:00}" : $"{m}:{s:00}";
        }

        private static void TryDelete(string file) { try { if (File.Exists(file)) File.Delete(file); } catch { } }
    }
}

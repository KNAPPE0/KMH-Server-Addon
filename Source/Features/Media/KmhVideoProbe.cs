using System;
using System.Collections.Generic;
using System.Globalization;
using Newtonsoft.Json.Linq;

namespace KMHServerAddon.Features.Media
{
    // What a file really is, read by ffprobe from its bytes: the name and the content type are only claims.
    internal static class KmhVideoProbe
    {
        private const int ProbeTimeoutMs = 60_000;

        internal sealed class Facts
        {
            public string Error = "";
            public string Container = "";
            public bool   HasVideo, HasAudio;
            public string VideoCodec = "", VideoProfile = "", PixFmt = "", FieldOrder = "", Transfer = "";
            public int    Width, Height, Rotation;
            public int    SarNum = 1, SarDen = 1;
            public double Fps, NominalFps, Seconds;
            public string AudioCodec = "", AudioProfile = "";
            public int    AudioChannels;

            public bool Hdr => Transfer == "smpte2084" || Transfer == "arib-std-b67";
            public bool Interlaced => FieldOrder == "tt" || FieldOrder == "bb" || FieldOrder == "tb" || FieldOrder == "bt";
            public bool SquarePixels => SarNum <= 0 || SarDen <= 0 || SarNum == SarDen;
            // A phone records at whatever rate the light allows; Waylith's demuxer assumes the rate it was told.
            public bool VariableRate => Fps > 0 && NominalFps > 0 && Math.Abs(Fps - NominalFps) > 0.5;
            public bool EightBit420 => PixFmt == "yuv420p" || PixFmt == "yuvj420p";
        }

        // Local files only: the whitelist keeps a crafted playlist or reference from reaching the network or disk.
        internal static IReadOnlyList<string> Arguments(string file)
            => new List<string>
            {
                "-v", "error", "-hide_banner",
                "-protocol_whitelist", "file",
                "-probesize", "50000000", "-analyzeduration", "30000000",
                "-show_entries",
                "format=format_name,duration:stream=index,codec_type,codec_name,profile,pix_fmt,width,height,"
                + "sample_aspect_ratio,r_frame_rate,avg_frame_rate,field_order,color_transfer,channels,duration,disposition:"
                + "stream_side_data=rotation:stream_tags=rotate",
                "-of", "json",
                "-i", KmhVideoTools.FileArg(file),
            };

        internal static Facts Read(string file)
        {
            string ffprobe = KmhVideoTools.Ffprobe();
            if (!KmhVideoHelper.IsSafeToolPath(ffprobe, "ffprobe", out string why)) return new Facts { Error = why };
            string json = KmhVideoTools.Run(ffprobe, Arguments(file), ProbeTimeoutMs, null, out string error);
            if (error.Length > 0)
            {
                Diagnostics.ServerLog.Info($"Video server: ffprobe could not read a file - {error}");
                return new Facts { Error = "that file is not a video this server can read" };
            }
            return Parse(json);
        }

        internal static Facts Parse(string json)
        {
            var f = new Facts();
            JObject root;
            try { root = JObject.Parse(json ?? ""); }
            catch { f.Error = "that file is not a video this server can read"; return f; }

            f.Container = ((string)root["format"]?["format_name"] ?? "").ToLowerInvariant();
            f.Seconds = Number((string)root["format"]?["duration"]);

            foreach (JToken s in root["streams"] as JArray ?? new JArray())
            {
                string type = (string)s["codec_type"] ?? "";
                // Cover art rides as a one-frame video stream; picking it would play a still for the clip's length.
                bool attached = ((int?)s["disposition"]?["attached_pic"] ?? 0) == 1;
                if (type == "video" && !f.HasVideo && !attached)
                {
                    f.HasVideo = true;
                    f.VideoCodec   = ((string)s["codec_name"] ?? "").ToLowerInvariant();
                    f.VideoProfile = (string)s["profile"] ?? "";
                    f.PixFmt       = ((string)s["pix_fmt"] ?? "").ToLowerInvariant();
                    f.Width        = (int?)s["width"] ?? 0;
                    f.Height       = (int?)s["height"] ?? 0;
                    f.FieldOrder   = ((string)s["field_order"] ?? "").ToLowerInvariant();
                    f.Transfer     = ((string)s["color_transfer"] ?? "").ToLowerInvariant();
                    f.Fps          = Rate((string)s["avg_frame_rate"]);
                    f.NominalFps   = Rate((string)s["r_frame_rate"]);
                    Aspect((string)s["sample_aspect_ratio"], out f.SarNum, out f.SarDen);
                    f.Rotation     = RotationOf(s);
                    if (f.Seconds <= 0) f.Seconds = Number((string)s["duration"]);
                }
                else if (type == "audio" && !f.HasAudio)
                {
                    f.HasAudio = true;
                    f.AudioCodec    = ((string)s["codec_name"] ?? "").ToLowerInvariant();
                    f.AudioProfile  = (string)s["profile"] ?? "";
                    f.AudioChannels = (int?)s["channels"] ?? 0;
                }
            }
            if (!f.HasVideo) f.Error = "that file has no picture to play";
            else if (f.Width <= 0 || f.Height <= 0) f.Error = "that video's size could not be read";
            return f;
        }

        // Side data (current ffprobe) first, then the old rotate tag; reduced to 0, 90, 180 or 270.
        private static int RotationOf(JToken s)
        {
            double r = 0;
            foreach (JToken d in s["side_data_list"] as JArray ?? new JArray())
                if (d["rotation"] != null) { r = Number(d["rotation"].ToString()); break; }
            if (r == 0) r = Number((string)s["tags"]?["rotate"]);
            int q = (int)Math.Round(r / 90.0) * 90 % 360;
            return q < 0 ? q + 360 : q;
        }

        internal static double Rate(string ratio)
        {
            if (string.IsNullOrEmpty(ratio)) return 0;
            int slash = ratio.IndexOf('/');
            if (slash < 0) return Number(ratio);
            double n = Number(ratio.Substring(0, slash)), d = Number(ratio.Substring(slash + 1));
            return d > 0 ? n / d : 0;
        }

        private static void Aspect(string sar, out int num, out int den)
        {
            num = 1; den = 1;
            if (string.IsNullOrEmpty(sar)) return;
            string[] p = sar.Split(':');
            if (p.Length != 2 || !int.TryParse(p[0], out int n) || !int.TryParse(p[1], out int d) || n <= 0 || d <= 0) return;
            num = n; den = d;
        }

        private static double Number(string s)
            => double.TryParse(s ?? "", NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && !double.IsNaN(v) && !double.IsInfinity(v) ? v : 0;
    }
}

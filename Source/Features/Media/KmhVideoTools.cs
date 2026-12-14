using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using KMHServerAddon.Diagnostics;

namespace KMHServerAddon.Features.Media
{
    // ffmpeg and ffprobe as child processes: a codec that crashes or hangs on a hostile file takes only them down.
    internal static class KmhVideoTools
    {
        private const int ListTimeoutMs = 15_000;
        private const int ReadGraceMs = 10_000;
        private const int KillGraceMs = 5_000;

        private static string _ffprobe;
        private static bool _searched, _listed;
        private static readonly HashSet<string> _encoders = new HashSet<string>(StringComparer.Ordinal);
        private static readonly HashSet<string> _filters  = new HashSet<string>(StringComparer.Ordinal);

        internal static string Ffmpeg() => KmhVideoHelper.Ffmpeg();

        // Beside ffmpeg first: every build that ships one ships the other, and two folders could be two versions.
        internal static string Ffprobe()
        {
            if (_searched) return _ffprobe ?? "";
            _searched = true;
            string ffmpeg = Ffmpeg();
            var dirs = new List<string>();
            try { if (ffmpeg.Length > 0) dirs.Add(Path.GetDirectoryName(Path.GetFullPath(ffmpeg))); } catch { }
            dirs.AddRange(KmhVideoHelper.SearchDirs());
            foreach (string dir in dirs)
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                foreach (string name in new[] { "ffprobe.exe", "ffprobe" })
                {
                    try
                    {
                        string candidate = Path.Combine(dir.Trim(), name);
                        if (File.Exists(candidate)) { _ffprobe = candidate; return candidate; }
                    }
                    catch { }
                }
            }
            _ffprobe = "";
            return "";
        }

        internal static void ResetForTest() { _searched = false; _listed = false; _ffprobe = null; _runError = ""; _encoders.Clear(); _filters.Clear(); }

        internal static void SetCapabilitiesForTest(IEnumerable<string> encoders, IEnumerable<string> filters)
        {
            _listed = true;
            _runError = "";
            _encoders.Clear(); _filters.Clear();
            foreach (string e in encoders ?? Array.Empty<string>()) _encoders.Add(e);
            foreach (string f in filters ?? Array.Empty<string>()) _filters.Add(f);
        }

        internal static bool HasEncoder(string name) { List(); return _encoders.Contains(name); }
        internal static bool HasFilter(string name)  { List(); return _filters.Contains(name); }

        // libx264 only in GPL builds; the LGPL builds get-media-tools fetches carry Cisco's OpenH264 instead.
        internal static string H264Encoder => HasEncoder("libx264") ? "libx264" : HasEncoder("libopenh264") ? "libopenh264" : "";

        internal static bool CanToneMap => HasFilter("zscale") && HasFilter("tonemap");

        // What a player's game can be given: both profiles need a reader, a writer and every encoder named.
        internal static bool CanMakeMp4  => Ready() && H264Encoder.Length > 0 && HasEncoder("aac");
        internal static bool CanMakeWebm => Ready() && HasEncoder("libvpx") && HasEncoder("libvorbis");

        internal static bool ConvertAvailable => CanMakeMp4;

        internal static string Missing()
        {
            if (Ffmpeg().Length == 0) return "ffmpeg";
            if (Ffprobe().Length == 0) return "ffprobe";
            List();
            if (_runError.Length > 0) return $"a working ffmpeg (the one found failed: {_runError})";
            if (!CanMakeMp4) return "an H.264 and AAC encoder in this ffmpeg build";
            return "";
        }

        internal static bool Ready()
            => KmhVideoHelper.IsSafeToolPath(Ffmpeg(), "ffmpeg", out _) && KmhVideoHelper.IsSafeToolPath(Ffprobe(), "ffprobe", out _);

        // Asked once: the build does not change while the server runs, and each ask is a process.
        private static void List()
        {
            if (_listed) return;
            _listed = true;
            string ffmpeg = Ffmpeg();
            if (!KmhVideoHelper.IsSafeToolPath(ffmpeg, "ffmpeg", out _)) return;
            ReadCapabilities(ffmpeg, args => (Run(ffmpeg, args, ListTimeoutMs, null, out string e), e));
            if (_runError.Length > 0) return;
            ServerLog.Info($"Video server: ffmpeg can write {(H264Encoder.Length > 0 ? H264Encoder : "no H.264")}"
                         + $"{(HasEncoder("aac") ? ", AAC" : "")}{(HasEncoder("libvpx") ? ", VP8" : "")}{(HasEncoder("libvorbis") ? ", Vorbis" : "")}"
                         + $"{(CanToneMap ? "; HDR is tone-mapped" : "; HDR is not tone-mapped (no zscale)")}.");
        }

        // A binary that cannot run lists nothing; kept apart so it is not reported as a build without H.264.
        private static string _runError = "";
        internal static string RunErrorForTest => _runError;

        internal static void ReadCapabilities(string ffmpeg, Func<string[], (string Output, string Error)> run)
        {
            (string encoders, string encodersError) = run(new[] { "-hide_banner", "-nostdin", "-encoders" });
            foreach (string name in Names(encoders)) _encoders.Add(name);
            (string filters, string filtersError) = run(new[] { "-hide_banner", "-nostdin", "-filters" });
            foreach (string name in Names(filters)) _filters.Add(name);
            _runError = (encodersError ?? "").Length > 0 ? encodersError : filtersError ?? "";
            if (_runError.Length > 0)
                ServerLog.Warn($"Video server: {ffmpeg} could not be run ({_runError}) - videos are not converted until it can. "
                             + "Run Tools/get-media-tools again, or replace it with a build for this system.");
        }

        // " V....D libx264   libx264 H.264 ..." and " T.. zscale  V->V  ..." both put the name in the second column.
        internal static IEnumerable<string> Names(string listing)
        {
            var names = new List<string>();
            bool body = false;
            foreach (string raw in (listing ?? "").Replace("\r", "").Split('\n'))
            {
                string line = raw.Trim();
                if (line.StartsWith("------", StringComparison.Ordinal) || line.StartsWith("=", StringComparison.Ordinal)) { body = true; continue; }
                if (!body || line.Length == 0) continue;
                string[] cols = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (cols.Length >= 2 && IsFlags(cols[0])) names.Add(cols[1]);
            }
            return names;
        }

        private static bool IsFlags(string s)
        {
            foreach (char c in s) if (!(c == '.' || char.IsLetter(c))) return false;
            return s.Length >= 2;
        }

        // ArgumentList only; stdout lines stream to onLine (ffmpeg's -progress), and the whole tree dies on timeout.
        internal static string Run(string tool, IReadOnlyList<string> arguments, int timeoutMs, Action<string> onLine, out string error)
        {
            error = "";
            Process process = null;
            try
            {
                process = Process.Start(KmhVideoHelper.BuildStartInfo(tool, arguments));
                if (process == null) { error = "the video tool would not start"; return ""; }
                try { process.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
                try { process.StandardInput.Close(); } catch { }

                var output = new System.Text.StringBuilder();
                Task stdout = Task.Run(() =>
                {
                    string line;
                    while ((line = process.StandardOutput.ReadLine()) != null)
                    {
                        if (output.Length < 1_000_000) output.Append(line).Append('\n');
                        try { onLine?.Invoke(line); } catch { }
                    }
                });
                Task<string> stderr = Task.Run(() => Head(process.StandardError, StderrKeepChars));

                if (!process.WaitForExit(timeoutMs)) { KillTree(process); error = "took too long"; return ""; }
                if (!Task.WaitAll(new Task[] { stdout, stderr }, ReadGraceMs)) { KillTree(process); error = "took too long"; return ""; }
                if (process.ExitCode != 0)
                    error = KmhVideoHelper.Trim(stderr.Result.Length > 0 ? stderr.Result : $"exit code {process.ExitCode}");
                return output.ToString();
            }
            catch (Exception ex) { error = KmhVideoHelper.Trim(ex.GetBaseException().Message); return ""; }
            finally
            {
                if (process != null)
                {
                    try { if (!process.HasExited) KillTree(process); } catch { }
                    try { process.Dispose(); } catch { }
                }
            }
        }

        // A damaged file can make ffmpeg report every frame for twenty minutes; the first errors are the ones that say why.
        internal const int StderrKeepChars = 16 * 1024;

        internal static string Head(System.IO.TextReader reader, int keep)
        {
            var kept = new System.Text.StringBuilder();
            char[] buf = new char[4096];
            int n;
            while ((n = reader.Read(buf, 0, buf.Length)) > 0)
                if (kept.Length < keep) kept.Append(buf, 0, Math.Min(n, keep - kept.Length));
            return kept.ToString();
        }

        private static void KillTree(Process p)
        {
            try { p.Kill(entireProcessTree: true); }
            catch { try { p.Kill(); } catch { } }
            try { p.WaitForExit(KillGraceMs); } catch { }
        }

        // "file:" so a path is never read as an option or another protocol; only paths KMH made ever get here.
        internal static string FileArg(string path) => "file:" + (path ?? "");
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace ColonyNexusSetup
{
    internal class SetupFailed : Exception
    {
        public SetupFailed(string message) : base(message) { }
    }

    // A server whose update did not finish: refused until it is finished or undone, and not worth a retry before that.
    internal sealed class UpdateUnfinished : SetupFailed
    {
        public UpdateUnfinished(string message) : base(message) { }
    }

    internal enum PackageProblemKind { NotPublished, ServerError, Network, Interrupted, Checksum, NoFile, NoPin }

    // Why the Colony Nexus package could not be had; nothing in the server folder has changed when this is thrown.
    internal sealed class PackageProblem : SetupFailed
    {
        public PackageProblemKind Kind { get; }
        public bool FromDownload { get; }
        public PackageProblem(PackageProblemKind kind, string message, bool fromDownload = false) : base(message) { Kind = kind; FromDownload = fromDownload; }
        public bool CanRetry => FromDownload && Kind != PackageProblemKind.NoPin;

        public string Headline
        {
            get
            {
                switch (Kind)
                {
                    case PackageProblemKind.NotPublished: return $"Colony Nexus {Release.Version} is not published on GitHub (yet).";
                    case PackageProblemKind.ServerError: return "The download server did not hand out the package.";
                    case PackageProblemKind.Network: return "The download server could not be reached.";
                    case PackageProblemKind.Interrupted: return "The download stopped part-way.";
                    case PackageProblemKind.Checksum: return FromDownload ? "The downloaded package failed its checksum." : "That package file failed its checksum.";
                    case PackageProblemKind.NoFile: return "The package file is not there.";
                    default: return "This setup build cannot check a package.";
                }
            }
        }
    }

    // A Colony Nexus package beside this setup (or chosen), checked against the checksum built into this setup.
    internal sealed class FoundPackage
    {
        public string Path, Sha256;
        public bool Verified;
        public string Name => System.IO.Path.GetFileName(Path);
        public string Describe() => Verified
            ? $"{Name}: checksum matches Colony Nexus {Release.Version}"
            : Sha256 == null ? $"{Name}: could not be read"
            : $"{Name}: does not match the Colony Nexus {Release.Version} checksum (another build, or damaged)";
    }

    internal static class PackageLocator
    {
        public static string SetupDir => AppDomain.CurrentDomain.BaseDirectory;

        public static FoundPackage Check(string path, string want = null)
        {
            want = (want ?? Release.PackageSha256)?.ToLowerInvariant();
            var f = new FoundPackage { Path = path };
            try { f.Sha256 = PreparedPackage.Sha256Of(path); } catch { return f; }
            f.Verified = want != null && want.Length == 64 && f.Sha256 == want;
            return f;
        }

        // This version's package by its release name, then copies a browser renamed ("... (1).zip"); stops at the first that verifies.
        public static List<FoundPackage> Nearby(string want = null)
        {
            var list = new List<FoundPackage>();
            try
            {
                string stem = System.IO.Path.GetFileNameWithoutExtension(Release.PackageName);
                var names = Directory.GetFiles(SetupDir, stem + "*.zip")
                    .OrderBy(p => string.Equals(System.IO.Path.GetFileName(p), Release.PackageName, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(p => p, StringComparer.OrdinalIgnoreCase);
                foreach (string p in names)
                {
                    FoundPackage f = Check(p, want);
                    list.Add(f);
                    if (f.Verified) break;
                }
            }
            catch { }
            return list;
        }

        public static FoundPackage BestNearby(string want = null) => Nearby(want).FirstOrDefault(f => f.Verified);

        // RimWorld Together publishes its Windows server as Server-win-x64.zip.
        public static string NearbyRwt()
        {
            try { return Directory.GetFiles(SetupDir, "Server-win-x64*.zip").OrderBy(p => p.Length).ThenBy(p => p, StringComparer.OrdinalIgnoreCase).FirstOrDefault(); }
            catch { return null; }
        }
    }

    internal sealed class RwtRelease
    {
        public string Version, RimWorld, Win, Linux, Note;
        public bool Newest;
    }

    internal sealed class RwtCheck
    {
        public string Path, Sha256;
        public RwtRelease Release, OtherOs;
        public bool Known => Release != null;
        public string Name => System.IO.Path.GetFileName(Path);
        public string Describe() => Release != null ? $"{Name}: RimWorld Together {Release.Version} for RimWorld {Release.RimWorld}, checksum matches"
            : OtherOs != null ? $"{Name}: RimWorld Together {OtherOs.Version} for Linux, not Windows"
            : Sha256 == null ? $"{Name}: could not be read"
            : $"{Name}: not a RimWorld Together server release this setup knows";
    }

    // The releases the server's own wizard accepts, read from its source (SetupRwt.cs, built in): one list, never a copy.
    internal static class RwtCatalog
    {
        private static List<RwtRelease> _all;

        public static List<RwtRelease> All
        {
            get
            {
                if (_all != null) return _all;
                var list = new List<RwtRelease>();
                try
                {
                    using (Stream s = typeof(RwtCatalog).Assembly.GetManifestResourceStream("SetupRwt.cs"))
                    using (var r = new StreamReader(s))
                    {
                        string text = r.ReadToEnd();
                        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, @"new RwtRelease \{(.*?)\},", System.Text.RegularExpressions.RegexOptions.Singleline))
                        {
                            string b = m.Groups[1].Value;
                            string F(string k) { var x = System.Text.RegularExpressions.Regex.Match(b, k + @" = ""([^""]*)"""); return x.Success ? x.Groups[1].Value : null; }
                            var e = new RwtRelease { Version = F("Version"), RimWorld = F("RimWorld"), Win = F("WinX64Sha256"), Linux = F("LinuxX64Sha256"), Note = F("Note"), Newest = b.Contains("Newest = true") };
                            if (e.Version != null && e.RimWorld != null && e.Win?.Length == 64) list.Add(e);
                        }
                    }
                }
                catch { }
                return _all = list;
            }
        }

        public static RwtRelease NewestFor(string rimworld) => All.FirstOrDefault(r => r.RimWorld == rimworld && r.Newest);

        public static RwtCheck Check(string path)
        {
            var c = new RwtCheck { Path = path };
            try { c.Sha256 = PreparedPackage.Sha256Of(path); } catch { return c; }
            c.Release = All.FirstOrDefault(r => string.Equals(r.Win, c.Sha256, StringComparison.OrdinalIgnoreCase));
            c.OtherOs = c.Release == null ? All.FirstOrDefault(r => string.Equals(r.Linux, c.Sha256, StringComparison.OrdinalIgnoreCase)) : null;
            return c;
        }
    }

    // The bootstrap script's steps: copy or download into a private folder, check the pinned checksum, then unpack.
    internal sealed class PreparedPackage : IDisposable
    {
        public string ZipPath, Sha256, Version;
        private string _work;

        public static PreparedPackage Prepare(string localZip, string url, string expectedSha, Action<string> log, Action<long, long> progress, CancellationToken ct)
        {
            string want = (expectedSha ?? Release.PackageSha256)?.ToLowerInvariant();
            if (want == null || want.Length != 64)
                throw new PackageProblem(PackageProblemKind.NoPin, "This setup build has no published checksum for the Colony Nexus package, so it cannot check one. Use the released setup, or give the package's SHA-256.");
            var p = new PreparedPackage { _work = Path.Combine(Path.GetTempPath(), "colony-nexus-setup-" + Guid.NewGuid().ToString("N")) };
            Directory.CreateDirectory(p._work);
            try
            {
                p.ZipPath = Path.Combine(p._work, Release.PackageName);
                string source;
                if (!string.IsNullOrEmpty(localZip))
                {
                    if (!File.Exists(localZip)) throw new PackageProblem(PackageProblemKind.NoFile, $"There is no file at {localZip}. Choose the package again.");
                    source = localZip;
                    log($"Colony Nexus package: {localZip}");
                    File.Copy(localZip, p.ZipPath);
                }
                else
                {
                    url = string.IsNullOrEmpty(url) ? Release.PackageUrl : url;
                    if (string.IsNullOrEmpty(url)) throw new PackageProblem(PackageProblemKind.NoFile, "This setup build has no download address. Choose a package file you downloaded instead.");
                    source = url;
                    log($"Colony Nexus package: downloading {Release.PackageName} from {url}");
                    Download(url, p.ZipPath, progress, ct);
                }
                p.Sha256 = Sha256Of(p.ZipPath);
                if (p.Sha256 != want)
                    throw new PackageProblem(PackageProblemKind.Checksum,
                        $"{source} does not match the checksum published with Colony Nexus {Release.Version} (expected {want.Substring(0, 16)}..., got {p.Sha256.Substring(0, 16)}...). " +
                        "It is another version of the package, or it is damaged. It was not unpacked and nothing was changed.", string.IsNullOrEmpty(localZip));
                log($"[ok] package verified: SHA-256 {p.Sha256} matches the checksum built into this setup");
                p.Version = PackageVersion(p.ZipPath);
                return p;
            }
            catch { p.Dispose(); throw; }
        }

        public static void Download(string url, string to, Action<long, long> progress, CancellationToken ct)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            string part = to + ".part";
            string host = Uri.TryCreate(url, UriKind.Absolute, out Uri u) ? u.Host : url;
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.UserAgent = "Colony-Nexus-Server-Setup/" + Release.Version;
                req.Timeout = 30000;
                req.ReadWriteTimeout = 60000;
                req.AllowAutoRedirect = true;
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (Stream s = resp.GetResponseStream())
                using (var f = new FileStream(part, FileMode.Create, FileAccess.Write))
                {
                    long total = resp.ContentLength, got = 0;
                    var buf = new byte[81920];
                    int n;
                    while ((n = s.Read(buf, 0, buf.Length)) > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        f.Write(buf, 0, n);
                        got += n;
                        progress?.Invoke(got, total);
                    }
                    if (total > 0 && got != total)
                        throw new PackageProblem(PackageProblemKind.Interrupted, $"The download stopped early ({got:N0} of {total:N0} bytes). Check the connection and retry, or choose a package file you downloaded.", true);
                }
                File.Move(part, to);
            }
            catch (WebException ex) when (ex.Response is HttpWebResponse r)
            {
                TryDelete(part);
                int code = (int)r.StatusCode;
                if (code == 404)
                    throw new PackageProblem(PackageProblemKind.NotPublished,
                        $"{host} answered 404 Not Found for {Release.PackageName}: the Colony Nexus {Release.Version} release is not published there (yet), or the file was moved. " +
                        "Your connection works. Put the package file next to this setup and try again, or choose the file.", true);
                throw new PackageProblem(PackageProblemKind.ServerError, $"{host} answered {code} {r.StatusDescription}. Try again in a little while, or choose a package file you downloaded.", true);
            }
            catch (WebException ex)
            {
                TryDelete(part);
                throw new PackageProblem(PackageProblemKind.Network, $"Could not reach {host}: {ex.Message} Check the internet connection and try again, or choose a package file you downloaded.", true);
            }
            catch (IOException ex)
            {
                TryDelete(part);
                throw new PackageProblem(PackageProblemKind.Interrupted, $"The download stopped: {ex.Message} Check the connection and free disk space, then try again.", true);
            }
            catch { TryDelete(part); throw; }
        }

        public static string Sha256Of(string path)
        {
            using (var sha = SHA256.Create())
            using (var f = File.OpenRead(path))
                return BitConverter.ToString(sha.ComputeHash(f)).Replace("-", "").ToLowerInvariant();
        }

        // The version of the KMHServerAddon.dll inside the package, read without unpacking the rest.
        private static string PackageVersion(string zip)
        {
            try
            {
                using (ZipArchive z = ZipFile.OpenRead(zip))
                {
                    ZipArchiveEntry e = z.GetEntry("KMHServerAddon.dll");
                    if (e == null) return "unknown";
                    string tmp = Path.Combine(Path.GetDirectoryName(zip), "probe-" + Guid.NewGuid().ToString("N") + ".dll");
                    e.ExtractToFile(tmp);
                    try { return FileVersionInfo.GetVersionInfo(tmp).ProductVersion ?? "unknown"; }
                    finally { TryDelete(tmp); }
                }
            }
            catch { return "unknown"; }
        }

        // The wizard runs from a staging copy inside the server folder, as the bootstrap scripts do, so it can replace the server's files.
        public string Stage(string serverDir)
        {
            string staging = Path.Combine(serverDir, "KMH-Data-Backups", ".setup", "staging-v" + Release.Version);
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            Directory.CreateDirectory(staging);
            ZipFile.ExtractToDirectory(ZipPath, staging);
            if (!File.Exists(Path.Combine(staging, ServerInfo.AddonExe))) throw new SetupFailed("The package holds no KMHServerAddon.exe.");
            return staging;
        }

        public static void Unstage(string staging)
        {
            for (int i = 0; i < 10 && Directory.Exists(staging); i++)
            {
                try { Directory.Delete(staging, true); }
                catch { Thread.Sleep(500); }
            }
        }

        public void Dispose()
        {
            if (_work != null && Directory.Exists(_work)) try { Directory.Delete(_work, true); } catch { }
            _work = null;
        }

        private static void TryDelete(string p) { try { if (File.Exists(p)) File.Delete(p); } catch { } }
    }

    // Runs "KMHServerAddon.exe setup <mode>" unattended with an answers file that lives only for the run.
    internal static class Wizard
    {
        public static int Run(string exe, string serverDir, string mode, Dictionary<string, object> answers, IEnumerable<string> extraArgs, Action<string> onLine)
        {
            if (!File.Exists(exe)) throw new SetupFailed($"No {ServerInfo.AddonExe} at {Path.GetDirectoryName(exe)}.");
            // An older KMHServerAddon has no 'setup' and would start a server instead (the 25 November incident).
            string v = ServerInfo.ProgramVersion(Path.GetDirectoryName(exe));
            if (!ServerInfo.VersionAtLeast(v, 1, 4, 0))
                throw new SetupFailed($"The program at {exe} is Colony Nexus {v}, which has no setup. Update the server first.");
            string answersFile = Path.Combine(Path.GetTempPath(), "colony-nexus-answers-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                File.WriteAllText(answersFile, Json.Write(answers ?? new Dictionary<string, object>()), new UTF8Encoding(false));
                var args = new List<string> { "setup", mode, "--dir", serverDir, "--answers", answersFile, "--yes" };
                if (extraArgs != null) args.AddRange(extraArgs);
                var psi = new ProcessStartInfo(exe, CommandLine.Join(args))
                {
                    WorkingDirectory = serverDir,
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                };
                using (var p = new Process { StartInfo = psi })
                {
                    p.OutputDataReceived += (s, e) => { if (e.Data != null) onLine(e.Data); };
                    p.ErrorDataReceived += (s, e) => { if (e.Data != null) onLine(e.Data); };
                    p.Start();
                    p.StandardInput.Close();
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    p.WaitForExit();
                    return p.ExitCode;
                }
            }
            finally
            {
                try { if (File.Exists(answersFile)) { File.WriteAllText(answersFile, ""); File.Delete(answersFile); } } catch { }
            }
        }
    }

    // CommandLineToArgvW quoting, so folders with spaces and quotes reach the wizard intact.
    internal static class CommandLine
    {
        public static string Join(IEnumerable<string> args) => string.Join(" ", args.Select(Quote));

        public static string Quote(string a)
        {
            if (a.Length > 0 && a.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return a;
            var sb = new StringBuilder("\"");
            int slashes = 0;
            foreach (char c in a)
            {
                if (c == '\\') { slashes++; continue; }
                if (c == '"') { sb.Append('\\', slashes * 2 + 1); sb.Append('"'); }
                else { sb.Append('\\', slashes); sb.Append(c); }
                slashes = 0;
            }
            sb.Append('\\', slashes * 2);
            return sb.Append('"').ToString();
        }
    }
}

using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using KMHServerAddon.Diagnostics;
using KMHServerAddon.Persistence;

namespace KMHServerAddon.Features.Enforcement
{
    internal static class EnforcementProfile
    {
        // One immutable record, so a reader never pairs one profile's bytes with another's hash.
        internal sealed record Profile(byte[] Zip, string Hash, long UpdatedTicks, int FileCount, long Revision);

        private static readonly Profile None = new Profile(Array.Empty<byte>(), "", 0, 0, 0);
        private static volatile Profile _current = None;
        private static readonly object _write = new object();

        internal static Profile Current => _current;
        public static bool   HasProfile   => _current.Zip.Length > 0;
        public static string Hash         => _current.Hash;
        public static int    FileCount    => _current.FileCount;
        public static long   UpdatedTicks => _current.UpdatedTicks;

        // Seeded from the stored write time, so it never goes backwards across a restart.
        public static long   Revision     => _current.Revision;

        private static string ZipPath => Path.Combine(KmhDataPaths.Sub("Enforcement"), "Profile.zip");

        public static int Reload()
        {
            lock (_write)
            {
                try
                {
                    if (File.Exists(ZipPath))
                    {
                        byte[] zip = File.ReadAllBytes(ZipPath);
                        long ticks = File.GetLastWriteTimeUtc(ZipPath).Ticks;
                        _current = new Profile(zip, Sha256Hex(zip), ticks, CountEntries(zip), ticks / TimeSpan.TicksPerSecond);
                    }
                    else _current = None;
                }
                catch (Exception ex) { ServerLog.Warn($"Enforcement: profile reload failed: {ex.Message}"); _current = None; }
                return _current.FileCount;
            }
        }

        internal static Func<string> FailWriteForTest;

        // Written first and published after, one commit at a time: a refused write leaves the old profile active,
        // and a commit built on a revision that has since moved (baseRevision) is refused.
        public static bool SetProfile(byte[] zip, string hash, long updatedTicks, long baseRevision = -1)
        {
            lock (_write)
            {
                Profile was = _current;
                if (baseRevision >= 0 && baseRevision != was.Revision) return false;
                zip ??= Array.Empty<byte>();
                long ticks = updatedTicks > 0 ? updatedTicks : DateTime.UtcNow.Ticks;
                Profile next = new Profile(zip, string.IsNullOrEmpty(hash) ? Sha256Hex(zip) : hash, ticks, CountEntries(zip),
                                           Math.Max(was.Revision + 1, ticks / TimeSpan.TicksPerSecond));
                try
                {
                    string injected = FailWriteForTest?.Invoke();
                    if (injected != null) throw new IOException(injected);
                    Directory.CreateDirectory(Path.GetDirectoryName(ZipPath));
                    // Written aside then renamed: a direct write dying partway would truncate the only stored profile.
                    string tmp = ZipPath + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
                    try { File.WriteAllBytes(tmp, zip); File.Move(tmp, ZipPath, overwrite: true); }
                    catch { try { File.Delete(tmp); } catch { } throw; }
                    _current = next;
                    return true;
                }
                catch (Exception ex)
                {
                    ServerLog.Warn($"Enforcement: profile save failed, the previous profile stays active: {ex.Message}");
                    return false;
                }
            }
        }

        public static byte[] SerializeBytes() => _current.Zip;

        private static int CountEntries(byte[] zip)
        {
            if (zip == null || zip.Length == 0) return 0;
            try
            {
                using var ms = new MemoryStream(zip);
                using var za = new ZipArchive(ms, ZipArchiveMode.Read);
                return za.Entries.Count(e => !string.IsNullOrEmpty(e.Name));
            }
            catch { return 0; }
        }

        public static string Sha256Hex(byte[] bytes) => bytes == null ? "" : Convert.ToHexStringLower(SHA256.HashData(bytes));
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using KMHServerAddon.Diagnostics;
using KMHServerAddon.Persistence;

namespace KMHServerAddon.Features.Media
{
    internal static class KmhMediaCache
    {
        internal sealed class Entry
        {
            public string Id = "";
            public string SourceUrl = "";
            public string Mime = "";
            public string ContentHash = "";
            public int    Bytes, Width, Height, Frames;
            public bool   Animated;
            public string File = "";
            public long   CreatedUtcTicks;
            public long   LastUsedUtcTicks;
            public bool   HasBytes => !string.IsNullOrEmpty(File);
        }

        private static readonly object _lock = new object();
        private static readonly Dictionary<string, Entry> _byId = new Dictionary<string, Entry>(StringComparer.Ordinal);
        private static long _totalBytes;

        // A copy left from before a restart would be served under a media policy that no longer applies.
        internal static void ResetOnBoot()
        {
            lock (_lock)
            {
                _byId.Clear();
                _totalBytes = 0;
                try
                {
                    // Top level only: the video cache subfolder is meant to survive a restart.
                    string dir = KmhDataPaths.MediaCacheDir;
                    Directory.CreateDirectory(dir);
                    foreach (string f in Directory.EnumerateFiles(dir, "*.bin", SearchOption.TopDirectoryOnly).ToList()) File.Delete(f);
                }
                catch (Exception ex) { ServerLog.Warn($"Media cache: could not reset the cache directory: {ex.Message}"); }
            }
        }

        internal static string IdFor(string url) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(url ?? "")), 0, 12);

        internal static string HashOf(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes ?? Array.Empty<byte>()));

        internal static string Register(string sourceUrl)
        {
            if (string.IsNullOrWhiteSpace(sourceUrl)) return "";
            string id = IdFor(sourceUrl);
            long now = DateTime.UtcNow.Ticks;
            lock (_lock)
            {
                if (_byId.TryGetValue(id, out Entry existing)) { existing.LastUsedUtcTicks = now; return id; }
                _byId[id] = new Entry { Id = id, SourceUrl = sourceUrl, CreatedUtcTicks = now, LastUsedUtcTicks = now };
                // A failed resolve never reaches the other trim; the 10% slack keeps the sort rare.
                if (_byId.Count > MaxRegistrations + MaxRegistrations / 10) TrimRegistrationsLocked();
            }
            return id;
        }

        private static void TrimRegistrationsLocked()
        {
            if (_byId.Count <= MaxRegistrations) return;
            foreach (Entry e in _byId.Values.Where(x => !x.HasBytes).OrderBy(x => x.LastUsedUtcTicks).ToList())
            {
                if (_byId.Count <= MaxRegistrations) break;
                Forget(e);
            }
        }

        internal static int DropRegistrationsForTest(string urlPrefix)
        {
            lock (_lock)
            {
                List<Entry> mine = _byId.Values.Where(x => !x.HasBytes && x.SourceUrl.StartsWith(urlPrefix, StringComparison.Ordinal)).ToList();
                foreach (Entry e in mine) Forget(e);
                return mine.Count;
            }
        }

        internal static string SourceUrlFor(string id)
        {
            lock (_lock)
            {
                if (!_byId.TryGetValue(id ?? "", out Entry e)) return "";
                e.LastUsedUtcTicks = DateTime.UtcNow.Ticks;
                return e.SourceUrl;
            }
        }

        internal static Entry Get(string id)
        {
            lock (_lock)
            {
                if (!_byId.TryGetValue(id ?? "", out Entry e) || !e.HasBytes) return null;
                if (!File.Exists(e.File)) { DropBytes(e); return null; }
                e.LastUsedUtcTicks = DateTime.UtcNow.Ticks;
                return e;
            }
        }

        internal static byte[] Read(Entry e)
        {
            try { return e != null && File.Exists(e.File) ? File.ReadAllBytes(e.File) : null; }
            catch (Exception ex) { ServerLog.Warn($"Media cache: read failed for {e?.Id}: {ex.Message}"); return null; }
        }

        internal static Entry Store(string id, string sourceUrl, KmhMediaTranscode.Result converted, MediaConfig cfg)
        {
            if (converted == null || !converted.Ok || converted.Bytes == null) return null;

            string hash = HashOf(converted.Bytes);
            string dir = KmhDataPaths.MediaCacheDir;
            string file = Path.Combine(dir, hash + ".bin");

            try
            {
                Directory.CreateDirectory(dir);
                if (!File.Exists(file)) File.WriteAllBytes(file, converted.Bytes);
            }
            catch (Exception ex) { ServerLog.Warn($"Media cache: write failed for {id}: {ex.Message}"); return null; }

            long now = DateTime.UtcNow.Ticks;
            var entry = new Entry
            {
                Id = id, SourceUrl = sourceUrl, Mime = converted.Mime, ContentHash = hash,
                Bytes = converted.Bytes.Length, Width = converted.Width, Height = converted.Height,
                Frames = converted.Frames, Animated = converted.Animated, File = file,
                CreatedUtcTicks = now, LastUsedUtcTicks = now,
            };

            lock (_lock)
            {
                if (_byId.TryGetValue(id, out Entry old) && old.HasBytes) _totalBytes -= old.Bytes;
                _byId[id] = entry;
                _totalBytes += entry.Bytes;
                Sweep(cfg);
            }
            return entry;
        }

        // Both paths drop bytes through DropBytes, or the files stay on disk and the cache only ever grows.
        internal static void Sweep(MediaConfig cfg)
        {
            if (cfg == null) return;
            lock (_lock)
            {
                // Bytes only: the id -> url registration stays; losing it turns an older gif into a still for good.
                long cutoff = DateTime.UtcNow.AddMinutes(-cfg.Cache.TtlMinutes).Ticks;
                foreach (Entry e in _byId.Values.Where(x => ExpiresOnTtl(x.HasBytes, x.LastUsedUtcTicks, cutoff)).ToList())
                    DropBytes(e);

                if (_totalBytes > cfg.Cache.MaxBytes)
                    foreach (Entry e in _byId.Values.Where(x => x.HasBytes).OrderBy(x => x.LastUsedUtcTicks).ToList())
                    {
                        if (_totalBytes <= cfg.Cache.MaxBytes) break;
                        DropBytes(e);
                    }

                // Registrations are one per distinct media url and cost only memory, but a server runs for months.
                TrimRegistrationsLocked();
            }
        }

        // Chat rings are capped in the thousands, so this is headroom rather than a limit anything should reach.
        internal const int MaxRegistrations = 20_000;

        // The rule alone, so a suite can prove it without sweeping the live cache out from under a running server.
        internal static bool ExpiresOnTtl(bool hasBytes, long lastUsedTicks, long cutoffTicks)
            => hasBytes && lastUsedTicks < cutoffTicks;

        // Caller holds _lock. Replaced, not cleared, so a send already holding the old entry keeps reading its fields.
        private static void DropBytes(Entry e)
        {
            if (e == null || !e.HasBytes) return;
            _byId[e.Id] = new Entry { Id = e.Id, SourceUrl = e.SourceUrl, CreatedUtcTicks = e.CreatedUtcTicks, LastUsedUtcTicks = e.LastUsedUtcTicks };
            ReleaseFile(e);
        }

        // Caller holds _lock.
        private static void Forget(Entry e)
        {
            if (e == null) return;
            _byId.Remove(e.Id);
            ReleaseFile(e);
        }

        // Caller holds _lock and has already taken e out of the table.
        private static void ReleaseFile(Entry e)
        {
            if (!e.HasBytes) return;
            _totalBytes -= e.Bytes;
            // Two urls can convert to identical bytes and share one file, so it goes only when nothing points at it.
            if (_byId.Values.Any(x => x.File == e.File)) return;
            try { if (File.Exists(e.File)) File.Delete(e.File); }
            catch (Exception ex) { ServerLog.Warn($"Media cache: could not delete {e.File}: {ex.Message}"); }
        }

        internal static (int entries, int withBytes, long bytes) Stats()
        {
            lock (_lock) return (_byId.Count, _byId.Values.Count(x => x.HasBytes), _totalBytes);
        }
    }
}

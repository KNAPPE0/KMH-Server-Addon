using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Xml;

namespace KMHServerAddon.Features.PlayerStats
{
    // RimWorld writes two clocks into every save: the game's ticks, and the real seconds a person was at the controls, which
    // stop 90 s after the last input. Only sessions Global verified are tracked, and only moves a running game can make count.
    internal static class KmhGameplayEvidence
    {
        internal struct SaveClock
        {
            public long Ticks;
            public double Interacting;
        }

        internal enum Verdict { Untracked, Baseline, Unchanged, Implausible, Idle, Played }

        // Fastest speed (dev ultrafast, 15x) is 900 ticks a second.
        internal const int MaxTicksPerSecond = 1000;
        internal const double SlackSeconds = 5;
        internal const double MinPlayedSeconds = 1;
        internal const double MaxBankSeconds = 6 * 3600;
        internal static readonly long RecentTicks = TimeSpan.FromMinutes(40).Ticks;
        internal const int HeadLimit = 256 * 1024;

        private sealed class Track
        {
            public long Since, LastAt, PlayedAt, RanAt;
            public bool HasLast, HasBase;
            public SaveClock Last, Base;
            public double Bank;
        }

        private static readonly object _lock = new object();
        private static readonly Dictionary<ServerClient, Track> _tracks = new Dictionary<ServerClient, Track>();

        // baseline: the stored save this session's game loads.
        internal static void Begin(ServerClient client, long nowUtcTicks, SaveClock? baseline = null)
        {
            if (client == null) return;
            lock (_lock) _tracks[client] = new Track { Since = nowUtcTicks, HasBase = baseline.HasValue, Base = baseline ?? default };
        }

        internal static void Forget(ServerClient client)
        {
            if (client == null) return;
            lock (_lock) _tracks.Remove(client);
        }

        // A running game seen on a verified session is what lets the account rank here.
        internal static Verdict NoteSave(ServerClient client, SaveClock? before, SaveClock? now, long nowUtcTicks)
        {
            Verdict v = Note(client, before, now, nowUtcTicks);
            if (v == Verdict.Played || v == Verdict.Idle)
                Global.KmhKnownIdentities.NotePlayed(client?.GetData<UserFile>()?.Username, new DateTimeOffset(nowUtcTicks, TimeSpan.Zero).ToUnixTimeSeconds());
            return v;
        }

        // before: the save this upload replaces, which the session loaded at login and so continues from.
        private static Verdict Note(ServerClient client, SaveClock? before, SaveClock? now, long nowUtcTicks)
        {
            if (client == null || now is not SaveClock cur) return Verdict.Untracked;
            lock (_lock)
            {
                if (!_tracks.TryGetValue(client, out Track t)) return Verdict.Untracked;
                SaveClock prev;
                long prevAt;
                if (t.HasLast) { prev = t.Last; prevAt = t.LastAt; }
                else if (before is SaveClock b) { prev = b; prevAt = t.Since; }
                else { t.Last = cur; t.LastAt = nowUtcTicks; t.HasLast = true; return Verdict.Baseline; }

                t.Last = cur; t.LastAt = nowUtcTicks; t.HasLast = true;
                double wall = Math.Max(0, (nowUtcTicks - prevAt) / (double)TimeSpan.TicksPerSecond);
                long dTicks = cur.Ticks - prev.Ticks;
                double dPlayed = cur.Interacting - prev.Interacting;
                if (dTicks < 0 || dPlayed < 0 || dTicks > MaxTicksPerSecond * (wall + SlackSeconds) || dPlayed > wall + SlackSeconds)
                    return Verdict.Implausible;
                if (dPlayed >= MinPlayedSeconds)
                {
                    t.PlayedAt = t.RanAt = nowUtcTicks;
                    t.Bank = Math.Min(MaxBankSeconds, t.Bank + dPlayed);
                    return Verdict.Played;
                }
                if (dTicks == 0) return Verdict.Unchanged;
                t.RanAt = nowUtcTicks;
                return Verdict.Idle;
            }
        }

        // Never more than the game itself counted as played since this session was verified.
        internal static int Credit(ServerClient client, int claimedSeconds)
        {
            if (client == null || claimedSeconds <= 0) return 0;
            lock (_lock)
            {
                if (!_tracks.TryGetValue(client, out Track t)) return 0;
                int credit = (int)Math.Min(claimedSeconds, Math.Floor(t.Bank));
                t.Bank -= credit;
                return credit;
            }
        }

        internal static bool Playing(ServerClient client, long nowUtcTicks)
        {
            if (client == null) return false;
            lock (_lock) return _tracks.TryGetValue(client, out Track t) && t.PlayedAt > 0 && nowUtcTicks - t.PlayedAt <= RecentTicks;
        }

        // A game this connection has shown running, played or idle; a long autosave interval or a pause does not end it.
        internal static bool Running(ServerClient client)
        {
            if (client == null) return false;
            lock (_lock) return _tracks.TryGetValue(client, out Track t) && t.RanAt > 0;
        }

        internal static long GameTicks(ServerClient client)
        {
            if (client == null) return -1;
            lock (_lock) return _tracks.TryGetValue(client, out Track t) && t.HasLast ? t.Last.Ticks : -1;
        }

        internal const long MaxEntryTicks = 1_000_000_000_000, MaxEntryTenths = 100_000_000_000, MaxEntryAgeSeconds = 7 * 86400;

        // "ticks:played tenths:age:u|b": the latest upload this session, else the save loaded at join. An out-of-range clock is
        // left out, or Global would refuse the whole beat.
        internal static string SaveEntry(ServerClient client, long nowUtcTicks)
        {
            if (client == null) return null;
            SaveClock c; long at; bool uploaded;
            lock (_lock)
            {
                if (!_tracks.TryGetValue(client, out Track t)) return null;
                if (t.HasLast) { c = t.Last; at = t.LastAt; uploaded = true; }
                else if (t.HasBase) { c = t.Base; at = t.Since; uploaded = false; }
                else return null;
            }
            double tenths = Math.Floor(c.Interacting * 10);
            if (c.Ticks < 0 || c.Ticks > MaxEntryTicks || !(tenths >= 0 && tenths <= MaxEntryTenths)) return null;
            long age = Math.Clamp((nowUtcTicks - at) / TimeSpan.TicksPerSecond, 0, MaxEntryAgeSeconds);
            return string.Join(":", c.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ((long)tenths).ToString(System.Globalization.CultureInfo.InvariantCulture),
                age.ToString(System.Globalization.CultureInfo.InvariantCulture), uploaded ? "u" : "b");
        }

        internal static SaveClock? ReadClock(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 2) return null;
            try { using (var ms = new MemoryStream(bytes, false)) return ReadClock(ms); }
            catch (Exception) { return null; }
        }

        internal static SaveClock? ReadClock(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 16384))
                    return ReadClock(fs);
            }
            catch (Exception) { return null; }
        }

        // RWT 26.11 sends and keeps the .rws inside its MessagePack serializer (LZ4, ext 99, or a plain bin); older RWT sends gzip
        // or plain XML. Only the head is read or decompressed, and no DTD or external entity is ever followed.
        private static SaveClock? ReadClock(Stream raw, bool unwrapped = false)
        {
            int b0 = raw.ReadByte(), b1 = raw.ReadByte();
            if (b0 < 0 || b1 < 0) return null;
            raw.Seek(0, SeekOrigin.Begin);
            if (!unwrapped && b0 is >= 0xc4 and <= 0xc9)
            {
                // Pooled: every upload reads two saves, and fresh buffers put ~0.8 MB on the large object heap each time.
                byte[] read = ArrayPool<byte>.Shared.Rent(HeadLimit + 4096), lz4 = null;
                try
                {
                    ArraySegment<byte> head = RwtHead(raw, read, ref lz4);
                    if (head.Array == null) return null;
                    using (var inner = new MemoryStream(head.Array, head.Offset, head.Count, false)) return ReadClock(inner, true);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(read);
                    if (lz4 != null) ArrayPool<byte>.Shared.Return(lz4);
                }
            }
            Stream body = b0 == 0x1f && b1 == 0x8b ? new GZipStream(raw, CompressionMode.Decompress, true) : raw;
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true, IgnoreWhitespace = true,
                IgnoreProcessingInstructions = true, CloseInput = false,
            };
            long? ticks = null;
            double? played = null;
            bool bad = false;
            try
            {
                using (var limited = new HeadStream(body, HeadLimit))
                using (XmlReader x = XmlReader.Create(limited, settings))
                {
                    var path = new List<string>(8);
                    bool more = x.Read();
                    while (!bad && (ticks == null || played == null) && more)
                    {
                        if (x.NodeType == XmlNodeType.Element && !x.IsEmptyElement)
                        {
                            string parent = path.Count > 0 ? path[path.Count - 1] : "";
                            if (x.LocalName == "ticksGame" && parent == "tickManager" && ticks == null)
                            {
                                if (long.TryParse(x.ReadElementContentAsString(), System.Globalization.NumberStyles.Integer,
                                                  System.Globalization.CultureInfo.InvariantCulture, out long v) && v >= 0) ticks = v;
                                else bad = true;
                                more = !x.EOF;
                                continue;
                            }
                            if (x.LocalName == "realPlayTimeInteracting" && parent == "info" && played == null)
                            {
                                if (double.TryParse(x.ReadElementContentAsString(), System.Globalization.NumberStyles.Float,
                                                    System.Globalization.CultureInfo.InvariantCulture, out double p)
                                    && p >= 0 && !double.IsInfinity(p)) played = p;
                                else bad = true;
                                more = !x.EOF;
                                continue;
                            }
                            path.Add(x.LocalName);
                        }
                        else if (x.NodeType == XmlNodeType.EndElement && path.Count > 0)
                        {
                            // RimWorld leaves out a clock still at its default, 0.
                            if (path.Count >= 2 && path[path.Count - 2] == "game")
                            {
                                if (x.LocalName == "info" && played == null) played = 0;
                                else if (x.LocalName == "tickManager" && ticks == null) ticks = 0;
                            }
                            path.RemoveAt(path.Count - 1);
                        }
                        more = x.Read();
                    }
                }
            }
            catch (Exception) { }
            finally { if (!ReferenceEquals(body, raw)) body.Dispose(); }
            if (!bad && ticks is long tk && played is double pl) return new SaveClock { Ticks = tk, Interacting = pl };
            return null;
        }

        // The first HeadLimit bytes of the .rws inside RWT's MessagePack wrapper: [ext 99: length, LZ4 block] around [bin: bytes].
        // Pooled buffers come back longer than asked and hold older bytes: only the lengths read here are ever used.
        internal static ArraySegment<byte> RwtHead(Stream raw, byte[] buf, ref byte[] lz4)
        {
            int cap = HeadLimit + 4096, len = 0, n;
            while (len < cap && (n = raw.Read(buf, len, cap - len)) > 0) len += n;
            if (len < 2) return default;
            int p;
            switch (buf[0])
            {
                case 0xc7: p = 2; break;
                case 0xc8: p = 3; break;
                case 0xc9: p = 5; break;
                default: return Bin(buf, len);
            }
            if (p >= len || buf[p++] != 99 || !SkipInt(buf, len, ref p)) return default;
            lz4 = ArrayPool<byte>.Shared.Rent(HeadLimit + 16);
            return Bin(lz4, Lz4Head(buf, p, len, lz4, HeadLimit + 16));
        }

        private static ArraySegment<byte> Bin(byte[] b, int len)
        {
            int start, size;
            if (len >= 2 && b[0] == 0xc4) { start = 2; size = b[1]; }
            else if (len >= 3 && b[0] == 0xc5) { start = 3; size = b[1] << 8 | b[2]; }
            else if (len >= 5 && b[0] == 0xc6) { start = 5; size = (int)Math.Min(int.MaxValue, (uint)(b[1] << 24 | b[2] << 16 | b[3] << 8 | b[4])); }
            else return default;
            int take = Math.Min(size, len - start);
            return take <= 0 ? default : new ArraySegment<byte>(b, start, take);
        }

        private static bool SkipInt(byte[] b, int len, ref int p)
        {
            if (p >= len) return false;
            int t = b[p++];
            int size = t <= 0x7f || t >= 0xe0 ? 0 : t is 0xcc or 0xd0 ? 1 : t is 0xcd or 0xd1 ? 2 : t is 0xce or 0xd2 ? 4 : t is 0xcf or 0xd3 ? 8 : -1;
            if (size < 0 || p + size > len) return false;
            p += size;
            return true;
        }

        // An LZ4 block decoded only until dst is full; a malformed block ends the output where it went wrong.
        internal static int Lz4Head(byte[] src, int p, int end, byte[] dst, int cap)
        {
            int o = 0;
            while (p < end && o < cap)
            {
                int token = src[p++];
                int lit = token >> 4;
                if (lit == 15) { int b; do { if (p >= end) return o; b = src[p++]; lit += b; } while (b == 255); }
                int n = Math.Min(lit, Math.Min(end - p, cap - o));
                Buffer.BlockCopy(src, p, dst, o, n);
                p += n; o += n;
                if (n < lit || p + 2 > end || o >= cap) return o;
                int offset = src[p] | src[p + 1] << 8;
                p += 2;
                if (offset == 0 || offset > o) return o;
                int match = token & 15;
                if (match == 15) { int b; do { if (p >= end) return o; b = src[p++]; match += b; } while (b == 255); }
                match += 4;
                for (int i = 0; i < match && o < cap; i++, o++) dst[o] = dst[o - offset];
            }
            return o;
        }

        // Ends the read at the limit, so a save without these elements near its head costs no more than this.
        private sealed class HeadStream : Stream
        {
            private readonly Stream _inner;
            private long _left;
            public HeadStream(Stream inner, long limit) { _inner = inner; _left = limit; }
            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_left <= 0) return 0;
                int n = _inner.Read(buffer, offset, (int)Math.Min(count, _left));
                _left -= n;
                return n;
            }
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        internal static void ResetForTest() { lock (_lock) _tracks.Clear(); }
    }
}

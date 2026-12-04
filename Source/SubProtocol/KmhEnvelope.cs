using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace KMHServerAddon.SubProtocol
{
    // Mirrored on the patch mod side with the same property names, or handler code stops reading the same fields.
    public class KmhEnvelope
    {
        [JsonProperty("kind")]
        public string Kind { get; set; }

        [JsonProperty("v")]
        public int Version { get; set; }

        // Names the logical action, not one delivery, so a re-send is refused instead of buying or withdrawing twice.
        [JsonProperty("op", NullValueHandling = NullValueHandling.Ignore)]
        public string OpId { get; set; }

        // Client -> server: per reply kind, the "h" of the copy it holds ("" for none). Any JSON, read leniently.
        [JsonProperty("have", NullValueHandling = NullValueHandling.Ignore)]
        public JToken Have { get; set; }

        // Server -> client: names this reply's content, so the client can quote it when it asks again.
        [JsonProperty("h", NullValueHandling = NullValueHandling.Ignore)]
        public string Hash { get; set; }

        private JObject _data;
        private object  _raw;
        private bool    _outbound;
        private string  _dataJson;

        [JsonProperty("data")]
        public JObject Data
        {
            get { if (_data == null && _outbound) _data = _raw == null ? new JObject() : JObject.FromObject(_raw); return _data; }
            set { _data = value; _outbound = false; }
        }

        public KmhEnvelope() { }

        public KmhEnvelope(string kind, object data, int version = -1)
        {
            Kind     = kind;
            Version  = version < 0 ? KmhProtocol.CurrentVersion : version;
            _raw     = data;
            _outbound = true;
        }

        // Inbound-shaped on purpose, so a test can tell an absent key apart from a sent false.
        internal static KmhEnvelope ParseForTest(object payload)
            => new KmhEnvelope { Kind = "test", Version = KmhProtocol.CurrentVersion, Data = JObject.FromObject(payload) };

        // A null payload must serialize as "data":{}, never "data":null: the wire contract both sides parse.
        private static readonly object EmptyData = new object();

        public string Serialize()
            => _outbound
                ? JsonConvert.SerializeObject(Outbound())
                : JsonConvert.SerializeObject(this);

        private Wire Outbound()
            => new Wire { Kind = Kind, Version = Version, OpId = OpId, Hash = Hash,
                          Data = _dataJson != null ? new JRaw(_dataJson) : _raw ?? EmptyData };

        // The data is serialized once, hashed, and written out as those same characters.
        internal static KmhEnvelope Hashed(string kind, object data)
        {
            var env = new KmhEnvelope(kind, data);
            var sb = new System.Text.StringBuilder(1024);
            using (var sw = new System.IO.StringWriter(sb, System.Globalization.CultureInfo.InvariantCulture))
            using (var jw = new JsonTextWriter(sw))
                WireSerializer.Serialize(jw, data ?? EmptyData);
            string json = sb.ToString();
            env._dataJson = json;
            if (RevisionSpan(json, out int start, out int end)) env.BoardRevision = long.Parse(json.AsSpan(start, end - start), System.Globalization.CultureInfo.InvariantCulture);
            else start = end = json.Length;
            env.Hash = HashOf(kind, json, start, end);
            return env;
        }

        // The revision a board stamped on this build, which an "unchanged" answer hands on; null when it has none.
        internal long? BoardRevision { get; private set; }

        internal string DataJsonForTest => _dataJson;
        internal object Payload => _raw;

        // Boards stamp a fresh revision on every build, first or last in the object; the hash skips only its digits.
        internal static bool RevisionSpan(string json, out int start, out int end)
        {
            start = end = 0;
            if (string.IsNullOrEmpty(json)) return false;
            const string Lead = "{\"revision\":", Tail = ",\"revision\":";
            if (json.StartsWith(Lead, System.StringComparison.Ordinal))
            {
                start = end = Lead.Length;
                while (end < json.Length && char.IsAsciiDigit(json[end])) end++;
                return end > start && end - start <= 18 && end < json.Length && (json[end] == ',' || json[end] == '}');
            }
            if (json[json.Length - 1] != '}') return false;
            start = end = json.Length - 1;
            while (start > 0 && char.IsAsciiDigit(json[start - 1])) start--;
            return start < end && end - start <= 18 && start >= Tail.Length
                && string.CompareOrdinal(json, start - Tail.Length, Tail, 0, Tail.Length) == 0;
        }

        // SHA-256 over the kind, a NUL and the data's UTF-8 less [skipStart, skipEnd), first 16 bytes. Most replies are small,
        // so they hash in one pass from a pooled buffer; only a large one streams in chunks.
        internal static string HashOf(string kind, string dataJson, int skipStart, int skipEnd)
        {
            string s = dataJson ?? "";
            kind ??= "";
            int a = System.Math.Clamp(skipStart, 0, s.Length), b = System.Math.Clamp(skipEnd, 0, s.Length);
            System.Text.Encoder enc = _hashEncoder ??= Utf8.GetEncoder();
            enc.Reset();
            int chars = kind.Length + 1 + a + (s.Length - b);
            byte[] buf = System.Buffers.ArrayPool<byte>.Shared.Rent(Utf8.GetMaxByteCount(System.Math.Min(chars, HashChunk)));
            try
            {
                System.Span<byte> digest = stackalloc byte[32];
                if (chars <= HashChunk)
                {
                    int n = Utf8.GetBytes(kind, buf);
                    buf[n++] = 0;
                    n += enc.GetBytes(s.AsSpan(0, a), buf.AsSpan(n), flush: false);
                    n += enc.GetBytes(s.AsSpan(b), buf.AsSpan(n), flush: true);
                    System.Security.Cryptography.SHA256.HashData(buf.AsSpan(0, n), digest);
                }
                else
                {
                    using var h = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
                    h.AppendData(Utf8.GetBytes(kind + "\0"));
                    Append(h, enc, buf, s, 0, a, false);
                    Append(h, enc, buf, s, b, s.Length, true);
                    h.GetHashAndReset(digest);
                }
                return System.Convert.ToHexStringLower(digest.Slice(0, 16));
            }
            finally { System.Buffers.ArrayPool<byte>.Shared.Return(buf); }
        }

        [System.ThreadStatic] private static System.Text.Encoder _hashEncoder;

        internal static string HashOf(string kind, string dataJson) => HashOf(kind, dataJson, (dataJson ?? "").Length, (dataJson ?? "").Length);

        private const int HashChunk = 16 * 1024;

        private static void Append(System.Security.Cryptography.IncrementalHash h, System.Text.Encoder enc, byte[] bytes,
                                   string s, int from, int to, bool last)
        {
            for (int i = from; i < to || (last && i == to); i += HashChunk)
            {
                int len = System.Math.Min(HashChunk, to - i);
                int n = enc.GetBytes(s.AsSpan(i, len), bytes, flush: last && i + len >= to);
                h.AppendData(bytes, 0, n);
                if (len == 0) break;
            }
        }

        // UTF8(Serialize()) in one allocation, with `headroom` zero bytes in front for the frame header.
        [System.ThreadStatic] private static System.Text.StringBuilder _scratchText;
        [System.ThreadStatic] private static System.Text.Encoder _scratchEncoder;
        private static readonly JsonSerializer WireSerializer = JsonSerializer.CreateDefault();
        private static readonly System.Text.UTF8Encoding Utf8 = new System.Text.UTF8Encoding(false);
        // Cap on the buffer one pool thread keeps between frames; larger snapshots allocate their own.
        private const int KeepChars = 128 * 1024;

        internal byte[] SerializeUtf8(int headroom)
        {
            System.Text.StringBuilder sb = _scratchText ?? new System.Text.StringBuilder(8 * 1024);
            _scratchText = null;   // held by this call until it finishes cleanly
            sb.Clear();
            using (var sw = new System.IO.StringWriter(sb, System.Globalization.CultureInfo.InvariantCulture))
            using (var jw = new JsonTextWriter(sw))
                WireSerializer.Serialize(jw, _outbound ? Outbound() : (object)this);

            // Per-chunk counting reads a pair split across chunks as two 3-byte replacements, not one 4-byte character.
            int count = 0;
            char last = '\0';
            foreach (System.ReadOnlyMemory<char> chunk in sb.GetChunks())
            {
                System.ReadOnlySpan<char> span = chunk.Span;
                if (span.Length == 0) continue;
                count += Utf8.GetByteCount(span);
                if (char.IsHighSurrogate(last) && char.IsLowSurrogate(span[0])) count -= 2;
                last = span[span.Length - 1];
            }

            // One encoder across the chunks, so that split pair is written as the one character it is.
            System.Text.Encoder enc = _scratchEncoder ?? (_scratchEncoder = Utf8.GetEncoder());
            enc.Reset();
            byte[] bytes = new byte[headroom + count];
            int n = headroom;
            foreach (System.ReadOnlyMemory<char> chunk in sb.GetChunks())
                n += enc.GetBytes(chunk.Span, new System.Span<byte>(bytes, n, bytes.Length - n), flush: false);
            n += enc.GetBytes(System.ReadOnlySpan<char>.Empty, new System.Span<byte>(bytes, n, bytes.Length - n), flush: true);
            if (n != bytes.Length) throw new System.InvalidOperationException($"UTF-8 length {n - headroom} differs from its count {count}");

            if (sb.Capacity <= KeepChars) _scratchText = sb;
            return bytes;
        }

        private sealed class Wire
        {
            [JsonProperty("kind")] public string Kind { get; set; }
            [JsonProperty("v")]    public int    Version { get; set; }
            [JsonProperty("op", NullValueHandling = NullValueHandling.Ignore)] public string OpId { get; set; }
            [JsonProperty("h", NullValueHandling = NullValueHandling.Ignore)]  public string Hash { get; set; }
            [JsonProperty("data")] public object Data { get; set; }
        }

        // Create, not CreateDefault, so process-wide settings such as type names never apply to client JSON.
        internal static readonly JsonSerializer WireReader = JsonSerializer.Create(new JsonSerializerSettings
        {
            TypeNameHandling = TypeNameHandling.None,
            MetadataPropertyHandling = MetadataPropertyHandling.Ignore,
            CheckAdditionalContent = true,
            MaxDepth = 64,
        });

        public static KmhEnvelope TryParse(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            try
            {
                using (var reader = new JsonTextReader(new System.IO.StringReader(json)))
                    return WireReader.Deserialize<KmhEnvelope>(reader);
            }
            catch
            {
                return null;
            }
        }

        // Self-test hook: each field a handler reads, so a fuzz can learn what to fill in.
        internal static System.Action<string> ReadForTest;

        public int GetInt(string key, int defaultValue = 0)
        {
            ReadForTest?.Invoke(key);
            if (Data == null || Data[key] == null) return defaultValue;
            try { return Data.Value<int>(key); } catch { return defaultValue; }
        }

        public long GetLong(string key, long defaultValue = 0)
        {
            ReadForTest?.Invoke(key);
            if (Data == null || Data[key] == null) return defaultValue;
            try { return Data.Value<long>(key); } catch { return defaultValue; }
        }

        public string GetString(string key, string defaultValue = null)
        {
            ReadForTest?.Invoke(key);
            if (Data == null || Data[key] == null) return defaultValue;
            try { return Data.Value<string>(key); } catch { return defaultValue; }
        }

        public bool GetBool(string key, bool defaultValue = false)
        {
            ReadForTest?.Invoke(key);
            if (Data == null || Data[key] == null) return defaultValue;
            try { return Data.Value<bool>(key); } catch { return defaultValue; }
        }

        public T DataAs<T>() where T : class
        {
            if (ReadForTest != null && WireReader.ContractResolver.ResolveContract(typeof(T)) is Newtonsoft.Json.Serialization.JsonObjectContract c)
                foreach (Newtonsoft.Json.Serialization.JsonProperty p in c.Properties) ReadForTest(p.PropertyName);
            if (Data == null) return null;
            try { return Data.ToObject<T>(WireReader); } catch { return null; }
        }

        // A malformed array must read as empty, never throw: these run on the network thread.
        public int[] GetIntArray(string key)
        {
            ReadForTest?.Invoke(key);
            if (Data == null || !(Data[key] is JArray arr)) return new int[0];
            try
            {
                var outArr = new int[arr.Count];
                for (int i = 0; i < arr.Count; i++) outArr[i] = arr[i].Value<int>();
                return outArr;
            }
            catch { return new int[0]; }
        }

        public System.Collections.Generic.Dictionary<string, int> GetIntMap(string key)
        {
            ReadForTest?.Invoke(key);
            var outMap = new System.Collections.Generic.Dictionary<string, int>();
            if (Data == null || !(Data[key] is JObject obj)) return outMap;
            try
            {
                foreach (JProperty p in obj.Properties())
                    if (p.Value != null && p.Value.Type != JTokenType.Null) outMap[p.Name] = p.Value.Value<int>();
            }
            catch { }
            return outMap;
        }

        // Bounded: an edit map arrives from a client, and an unbounded one would be a packet that allocates freely.
        public System.Collections.Generic.Dictionary<string, string> GetStringMap(string key, int maxEntries = 256)
        {
            ReadForTest?.Invoke(key);
            var outMap = new System.Collections.Generic.Dictionary<string, string>(StringComparer.Ordinal);
            if (Data == null || !(Data[key] is JObject obj)) return outMap;
            try
            {
                foreach (JProperty p in obj.Properties())
                {
                    if (outMap.Count >= maxEntries) break;
                    if (p.Value == null || p.Value.Type == JTokenType.Null) continue;
                    outMap[p.Name] = p.Value.Value<string>() ?? "";
                }
            }
            catch { }
            return outMap;
        }

        public System.Collections.Generic.List<string> GetStringList(string key)
        {
            ReadForTest?.Invoke(key);
            System.Collections.Generic.List<string> outList = new System.Collections.Generic.List<string>();
            if (Data == null || Data[key] == null) return outList;
            try
            {
                foreach (JToken t in Data[key])
                    if (t != null && t.Type != JTokenType.Null) outList.Add(t.Value<string>());
            }
            catch { }
            return outList;
        }
    }
}

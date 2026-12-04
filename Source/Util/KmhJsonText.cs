using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace KMHServerAddon.Util
{
    // JToken.ToString(Formatting) exists only from Newtonsoft 13.0.4, and an RWT server can load an older one (26.5 ships
    // 11.0.1): a call bound to it throws MissingMethodException there. This binds to the overload every version has.
    internal static class KmhJsonText
    {
        private static readonly JsonConverter[] NoConverters = new JsonConverter[0];

        public static string Of(JToken token, Formatting formatting = Formatting.None)
            => token?.ToString(formatting, NoConverters);

        // Json.NET quotes the offending value ("Error converting value ..."), so a token pasted into the wrong field reached
        // the log, DAMAGED.txt and kmh validate: only the kind, path and position are reported, never message text.
        public static string SafeError(System.Exception ex)
        {
            if (ex == null) return "unknown error";
            if (ex is System.IO.IOException || ex is System.UnauthorizedAccessException) return $"{ex.GetType().Name}: {ex.Message}";
            string kind = ex is JsonReaderException ? "invalid JSON"
                        : ex is JsonSerializationException ? "a value has the wrong type or shape"
                        : ex is JsonException ? "invalid JSON content"
                        : "unexpected error";
            var s = new System.Text.StringBuilder(kind).Append(" (").Append(ex.GetType().Name).Append(')');
            string path = MaskPath(Prop<string>(ex, "Path"));
            int line = Prop<int>(ex, "LineNumber"), pos = Prop<int>(ex, "LinePosition");
            if (!string.IsNullOrEmpty(path)) s.Append(" at '").Append(path).Append('\'');
            if (line > 0) s.Append(", line ").Append(line).Append(", position ").Append(pos);
            return s.ToString();
        }

        // By name: the Json.NET 11 an older RWT server loads has no position on a serialization error.
        private static T Prop<T>(System.Exception ex, string name)
        {
            try { return ex.GetType().GetProperty(name)?.GetValue(ex) is T v ? v : default; }
            catch { return default; }
        }

        private static readonly System.Text.RegularExpressions.Regex LongRun
            = new System.Text.RegularExpressions.Regex(@"[^.\[\]'""\s]{24,}");
        private static readonly System.Text.RegularExpressions.Regex QuotedKey
            = new System.Text.RegularExpressions.Regex(@"\['[^']{16,}'\]");

        // A key can be a pasted secret too: a long quoted key (a dotted one is always quoted) and long runs holding a
        // digit are hidden, and the path is capped.
        internal static string MaskPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            string masked = QuotedKey.Replace(path, "['(hidden)']");
            masked = LongRun.Replace(masked, m => HasDigit(m.Value) ? "(hidden)" : m.Value);
            return masked.Length > 120 ? masked.Substring(0, 120) + "..." : masked;
        }

        // A setting's value quoted back only when it reads as a word: a mistyped mode helps, a pasted secret must not appear.
        internal static string Shown(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > 24) return "That value";
            foreach (char c in value) if (!char.IsLetter(c) && c != ' ' && c != '-' && c != '_') return "That value";
            return "'" + value + "'";
        }

        private static bool HasDigit(string s)
        {
            foreach (char c in s) if (c >= '0' && c <= '9') return true;
            return false;
        }
    }
}

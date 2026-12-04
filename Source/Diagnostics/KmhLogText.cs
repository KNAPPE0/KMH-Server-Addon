using System;
using System.Text;

namespace KMHServerAddon.Diagnostics
{
    // Names, item labels, guild names and chat all reach diagnostics, and all of them are player-controlled.
    internal static class KmhLogText
    {
        // A newline or ANSI escape in a username would otherwise forge log lines or drive the reader's terminal.
        public static string OneLine(string raw, int maxChars)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            // Most lines need nothing, and every log line passes through here up to three times.
            ReadOnlySpan<char> span = raw.AsSpan();
            if (raw.Length <= maxChars && !char.IsHighSurrogate(raw[raw.Length - 1])
                && span.IndexOfAnyInRange('\u0000', '\u001f') < 0 && span.IndexOfAnyInRange('\u007f', '\u009f') < 0) return raw;
            var sb = new StringBuilder(Math.Min(raw.Length, maxChars) + 1);
            foreach (char c in raw)
            {
                if (sb.Length >= maxChars) break;
                if (c == '\r' || c == '\n' || c == '\t') { sb.Append(' '); continue; }
                if (char.IsControl(c)) { sb.Append('�'); continue; }
                sb.Append(c);
            }
            // A pair split by the cap would leave a lone surrogate, which is not valid UTF-8 to write out.
            if (sb.Length > 0 && char.IsHighSurrogate(sb[sb.Length - 1])) sb.Length--;
            if (sb.Length < raw.Length) sb.Append('…');
            return sb.ToString();
        }

        public static int Utf8Bytes(string s) => string.IsNullOrEmpty(s) ? 0 : Encoding.UTF8.GetByteCount(s);
    }
}

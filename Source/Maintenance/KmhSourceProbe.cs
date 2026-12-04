using System;
using System.IO;
using System.Text;

namespace KMHServerAddon.Maintenance
{
    // Null when no source tree ships beside the build, so a guard reports "not asked" instead of failing a player's server.
    internal static class KmhSourceProbe
    {
        public static string SourceRoot()
        {
            try
            {
                string dir = AppDomain.CurrentDomain.BaseDirectory;
                for (int i = 0; i < 8 && !string.IsNullOrEmpty(dir); i++)
                {
                    string candidate = Path.Combine(dir, "Source");
                    if (File.Exists(Path.Combine(candidate, "KMHServerAddon.csproj"))) return candidate;
                    if (File.Exists(Path.Combine(dir, "KMHServerAddon.csproj"))) return dir;
                    dir = Path.GetDirectoryName(dir);
                }
            }
            catch { }
            return null;
        }

        // Comments removed and literals kept, so a probe never matches a line that only talks about the code.
        public static string Code(string text)
        {
            if (text == null) return null;
            var sb = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i], n = i + 1 < text.Length ? text[i + 1] : '\0';
                if (c == '/' && n == '/') { while (i < text.Length && text[i] != '\n') i++; sb.Append('\n'); continue; }
                if (c == '/' && n == '*') { int end = text.IndexOf("*/", i + 2, StringComparison.Ordinal); i = end < 0 ? text.Length : end + 1; continue; }
                sb.Append(c);
                if (c != '"' && c != '\'') continue;
                bool verbatim = c == '"' && i > 0 && text[i - 1] == '@';
                for (i++; i < text.Length; i++)
                {
                    sb.Append(text[i]);
                    if (!verbatim && text[i] == '\\' && i + 1 < text.Length) { sb.Append(text[++i]); continue; }
                    if (text[i] != c) continue;
                    if (verbatim && i + 1 < text.Length && text[i + 1] == '"') { sb.Append(text[++i]); continue; }
                    break;
                }
            }
            return sb.ToString();
        }

        public static string Read(string relative)
        {
            try
            {
                string dir = AppDomain.CurrentDomain.BaseDirectory;
                for (int i = 0; i < 8 && !string.IsNullOrEmpty(dir); i++)
                {
                    string candidate = Path.Combine(dir, "Source", relative);
                    if (File.Exists(candidate)) return File.ReadAllText(candidate);
                    candidate = Path.Combine(dir, relative);
                    if (File.Exists(candidate)) return File.ReadAllText(candidate);
                    dir = Path.GetDirectoryName(dir);
                }
            }
            catch { }
            return null;
        }
    }
}

using System;

namespace KMHServerAddon.Util
{
    internal static class KmhVocabulary
    {
        // Blank or unrecognised becomes the fallback, so a value from a newer build degrades rather than going live.
        public static string Canonical(string value, string[] known, string fallback)
        {
            if (string.IsNullOrWhiteSpace(value)) return fallback;
            string v = value.Trim();
            foreach (string s in known) if (string.Equals(s, v, StringComparison.OrdinalIgnoreCase)) return s;
            return fallback;
        }
    }
}

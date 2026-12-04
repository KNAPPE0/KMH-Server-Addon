using System;

namespace KMHServerAddon.Features.Sites
{
    // A worker is a pawn; the account still owns it, for authority and payout.
    internal static class SiteWorkerKey
    {
        // RWT allows '#' in a username, so the pawn id is the numeric tail after the LAST one.
        internal const char Separator = '#';

        public static string For(string username, int pawnLoadId)
            => string.IsNullOrEmpty(username) ? ""
             : pawnLoadId > 0 ? username + Separator + pawnLoadId.ToString(System.Globalization.CultureInfo.InvariantCulture)
             : username;   // No pawn to name: migration must not invent an id that could collide with a real one.

        // Reads both shapes: a key without a numeric pawn tail is its own account.
        public static string AccountOf(string key)
        {
            if (string.IsNullOrEmpty(key)) return "";
            int at = key.LastIndexOf(Separator);
            if (at <= 0 || at == key.Length - 1) return key;
            for (int i = at + 1; i < key.Length; i++) if (key[i] < '0' || key[i] > '9') return key;
            return key.Substring(0, at);
        }

        public static bool IsOwnedBy(string key, string username)
            => !string.IsNullOrEmpty(username)
            && string.Equals(AccountOf(key), username, StringComparison.OrdinalIgnoreCase);

        public static bool IsPerPawn(string key) => !string.IsNullOrEmpty(key) && AccountOf(key).Length < key.Length;
    }
}

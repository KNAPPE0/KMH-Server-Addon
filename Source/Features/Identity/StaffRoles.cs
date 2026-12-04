using System;

namespace KMHServerAddon.Features.Identity
{
    // Presentation only: a role grants no permission, because a badge players can see is one someone will try to forge.
    internal static class StaffRoles
    {
        public const string None      = "";
        public const string Op        = "op";
        public const string Moderator = "moderator";
        public const string Admin     = "admin";
        public const string Developer = "developer";
        public const string Owner     = "owner";

        // Priorities spaced so an extension can slot a role between two; colours differ in lightness too, as the label always shows.
        private static readonly System.Collections.Generic.Dictionary<string, (int Priority, string Label, string Color)> Rows =
            new System.Collections.Generic.Dictionary<string, (int, string, string)>(StringComparer.Ordinal)
            {
                [Owner]     = (50, "Owner", "E2C16B"),
                [Developer] = (40, "Dev",   "7FD1FF"),
                [Admin]     = (30, "Admin", "FF8A6B"),
                [Moderator] = (20, "Mod",   "8FD98F"),
                [Op]        = (10, "OP",    "C0C6CF"),
            };

        public static int Priority(string role) => Rows.TryGetValue(Normalize(role), out var r) ? r.Priority : 0;

        // Everything reads roles through here, or a hand-edited config could produce a second invisible "Admin".
        public static string Normalize(string role)
        {
            if (string.IsNullOrWhiteSpace(role)) return None;
            switch (role.Trim().ToLowerInvariant())
            {
                case "owner":                return Owner;
                case "developer": case "dev": return Developer;
                case "admin":                return Admin;
                case "moderator": case "mod": return Moderator;
                case "op":                   return Op;
                default:                     return None;
            }
        }

        public static bool IsKnown(string role) => Normalize(role) != None;

        public static string Higher(string a, string b)
            => Priority(a) >= Priority(b) ? Normalize(a) : Normalize(b);

        public static string DefaultLabel(string role) => Rows.TryGetValue(Normalize(role), out var r) ? r.Label : "";

        public static string DefaultColor(string role) => Rows.TryGetValue(Normalize(role), out var r) ? r.Color : "";

        public static readonly string[] All = { Owner, Developer, Admin, Moderator, Op };
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using KMHServerAddon.Diagnostics;
using KMHServerAddon.Persistence;
using Newtonsoft.Json;

namespace KMHServerAddon.Features.Enforcement
{
    internal class EnforcementConfig
    {
        public int      SchemaVersion { get; set; } = 1;

        public bool     Enabled     { get; set; } = false;
        public bool     AdminBypass { get; set; } = true;

        // The client merges rather than replaces, so a player keeps window and audio values the server does not set.
        public bool     PreservePersonalFields { get; set; } = false;
        public string[] SafeMods    { get; set; } = Array.Empty<string>();

        public bool SetFlag(string flag, bool value)
        {
            switch ((flag ?? "").Trim().ToLowerInvariant())
            {
                case "admin_bypass":      return AdminBypass != value && Commit(() => AdminBypass = value);
                case "preserve_personal": return PreservePersonalFields != value && Commit(() => PreservePersonalFields = value);
                default: return false;
            }
        }

        public bool SetEnabled(bool on) => Commit(() => Enabled = on);

        // A refused write puts every field back, so enforcement never runs on a setting the next boot forgets.
        private bool Commit(Action change)
        {
            var was = (Enabled, AdminBypass, PreservePersonalFields, SafeMods);
            change();
            if (Save()) return true;
            (Enabled, AdminBypass, PreservePersonalFields, SafeMods) = was;
            return false;
        }

        private static EnforcementConfig _current;
        public static EnforcementConfig Current => _current ??= LoadOrDefault();

        public static EnforcementConfig LoadOrDefault()
        {
            if (JsonFileStore.TryLoad(KmhDataPaths.EnforcementConfigFile, out EnforcementConfig cfg) && cfg != null)
            {
                cfg.SafeMods ??= Array.Empty<string>();
                return cfg;
            }
            return new EnforcementConfig();
        }

        public static void Reload() => _current = LoadOrDefault();

        private bool Save()
        {
            try
            {
                if (!JsonFileStore.Save(KmhDataPaths.EnforcementConfigFile, this)) return false;
                _current = this;
                return true;
            }
            catch (Exception ex) { ServerLog.Warn($"Could not save Enforcement.json: {ex.Message}"); return false; }
        }

        public bool IsSafe(string modId)
        {
            if (string.IsNullOrWhiteSpace(modId) || SafeMods == null) return false;
            foreach (string s in SafeMods)
                if (!string.IsNullOrWhiteSpace(s) && string.Equals(s.Trim(), modId.Trim(), StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        public bool AddSafe(string modId)
        {
            if (string.IsNullOrWhiteSpace(modId)) return false;
            if (IsSafe(modId)) return false;
            return Commit(() => SafeMods = (SafeMods ?? Array.Empty<string>()).Append(modId.Trim()).ToArray());
        }

        public bool RemoveSafe(string modId)
        {
            if (string.IsNullOrWhiteSpace(modId) || SafeMods == null) return false;
            string[] kept = SafeMods.Where(s => !string.Equals((s ?? "").Trim(), modId.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
            return kept.Length != SafeMods.Length && Commit(() => SafeMods = kept);
        }

        public static void EnsureGenerated()
        {
            string path = KmhDataPaths.EnforcementConfigFile;
            if (File.Exists(path)) return;
            try
            {
                JsonFileStore.Save(path, BuildDefaultFile());
            }
            catch (Exception ex) { ServerLog.Warn($"Could not generate Enforcement.json: {ex.Message}"); }
        }

        // Built from the type, so a fresh install's default can never silently fall behind the model.
        internal static Newtonsoft.Json.Linq.JObject BuildDefaultFile()
        {
            var file = Newtonsoft.Json.Linq.JObject.FromObject(new EnforcementConfig());
            file.AddFirst(new Newtonsoft.Json.Linq.JProperty("_readme", Readme));
            return file;
        }

        private const string Readme =
            "Config enforcement for Colony Nexus clients. Set Enabled to true to lock players' Mod Options to your "
          + "server profile. AdminBypass lets connected admins still edit. PreservePersonalFields keeps enforced "
          + "mods editable but merges each config so your gameplay settings win while players keep window position "
          + "/ colours / audio. SafeMods lists mods players may freely change (by packageId or the display name "
          + "shown in Mods); everything else is locked. Manage live with: /kmh server enforce on|off|status and "
          + "/kmh server enforce safe add|remove|list <mod>.";
    }
}

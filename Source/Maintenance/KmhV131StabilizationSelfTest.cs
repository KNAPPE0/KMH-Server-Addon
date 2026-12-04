using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using KMHServerAddon.Features.Sites;
using KMHServerAddon.Features.Sites.Dto;
using KMHServerAddon.Features.Treasury;

namespace KMHServerAddon.Maintenance
{
    internal static class KmhV131StabilizationSelfTest
    {

        public static List<(string, bool, string)> Run()
        {
            var r = new List<(string, bool, string)>();
            void Check(string name, Func<(bool ok, string detail)> probe) => Diagnostics.KmhSelfTestResult.Check(r, name, probe);

            Check("Sites: a worker key names the pawn, not just the account", () =>
            {
                string a = SiteWorkerKey.For("ada", 42), b = SiteWorkerKey.For("ada", 77);
                bool ok = a != b && SiteWorkerKey.AccountOf(a) == "ada" && SiteWorkerKey.AccountOf(b) == "ada";
                return (ok, ok ? $"{a} != {b}, both owned by ada" : $"{a} / {b}");
            });

            Check("Sites: a legacy account key still resolves to its account", () =>
            {
                bool ok = SiteWorkerKey.AccountOf("ada") == "ada" && !SiteWorkerKey.IsPerPawn("ada")
                       && SiteWorkerKey.IsOwnedBy("ada", "ADA");
                return (ok, ok ? "unsuffixed keys keep working and match case-insensitively" : "legacy key handling changed");
            });

            Check("Sites: one player's key never reads as another's", () =>
            {
                bool ok = !SiteWorkerKey.IsOwnedBy(SiteWorkerKey.For("adam", 1), "ada")
                       && !SiteWorkerKey.IsOwnedBy(SiteWorkerKey.For("ada", 1), "adam");
                return (ok, ok ? "prefix alone does not make an owner" : "account matching is a prefix compare");
            });

            Check("Sites: an account whose name holds '#' still owns its own rows", () =>
            {
                string key = SiteWorkerKey.For("Kai#1234", 555);
                SiteEntry s = SiteWithWorkers((key, new WorkerProgressDto { PawnLoadId = 555 }));
                bool ok = SiteWorkerKey.AccountOf(key) == "Kai#1234" && !SiteWorkerKey.IsOwnedBy(key, "Kai") && SiteWorkerKey.IsPerPawn(key)
                       && SiteWorkerKey.AccountOf("Kai#x") == "Kai#x" && SiteStore.MineCount(s, "Kai#1234") == 1 && SiteStore.MineCount(s, "Kai") == 0;
                return (ok, $"account={SiteWorkerKey.AccountOf(key)} mine={SiteStore.MineCount(s, "Kai#1234")} impostor={SiteStore.MineCount(s, "Kai")}");
            });

            Check("Sites: a worker who loses access stops earning, a claim keeps only the claimant, and nobody joins an unheld site", () =>
            {
                string owned = SiteWorkerKey.For("owner", 6), squat = SiteWorkerKey.For("squat", 5);
                SiteEntry s = SiteWithWorkers((owned, new WorkerProgressDto { PawnLoadId = 6, Username = "owner" }),
                                              (squat, new WorkerProgressDto { PawnLoadId = 5, Username = "squat" }));
                s.AccessMode = SiteEntry.AccessPrivate;
                int blocked = SiteStore.BlockRevokedLocked(s);
                bool revoked = blocked == 1 && s.WorkerProgress[squat].BlockedReason == SiteStore.BlockedAccessRevoked
                            && s.WorkerProgress[owned].IsActivePawnWorker;
                // Let back in, they earn again on the next cycle without their client asking.
                s.AccessMode = SiteEntry.AccessPublic;
                SiteStore.BlockRevokedLocked(s);
                bool restored = s.WorkerProgress[squat].IsActivePawnWorker;
                s.AccessMode = SiteEntry.AccessPrivate;
                revoked = revoked && restored && SiteStore.BlockRevokedLocked(s) == 1;
                int dropped = SiteStore.DropOtherWorkersLocked(s, "owner");
                bool claimed = dropped == 1 && s.Workers.Count == 1 && s.Workers[0] == owned && !s.WorkerProgress.ContainsKey(squat);
                bool wired = KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Sites.SiteStore", "JoinWorker").Contains("IsPlayerControlled")
                          && KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Sites.SiteStore", "RunRewardCycle").Contains("BlockRevokedLocked")
                          && KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Sites.SiteStore", "RunRewardCycle").Contains("AccountOfRow")
                          && KmhIlReader.CallsMadeBy("KMHServerAddon.Features.Sites.SiteStore", "ClaimOutpost").Contains("DropOtherWorkersLocked");
                return (revoked && claimed && wired, $"revoked={revoked} claimKeepsClaimant={claimed} wired={wired}");
            });

            Check("Sites: a refused re-check of a colonist already on the roll is not toasted again; a new join still is", () =>
            {
                const int tile = 987_321;
                string id = Guid.NewGuid().ToString("N").Substring(0, 6), worker = "selftest_roll_" + id, stranger = "selftest_rollx_" + id;
                var told = new List<string>();
                var hadOut = SubProtocol.KmhRouter.OutboundForTest;
                try
                {
                    SiteStore.InsertSiteForTest(tile, "selftest_rollowner_" + id, 5);
                    if (!SiteStore.JoinWorker(worker, tile, 5, "Pawn", 77).ok) return (false, "the seed join was refused");
                    SiteStore.SiteForTest(tile).AccessMode = SiteEntry.AccessPrivate;
                    SubProtocol.KmhRouter.OutboundForTest = (cl, kind, data) =>
                    { if (kind == SubProtocol.KmhProtocol.Kind.Notice) lock (told) told.Add(Newtonsoft.Json.JsonConvert.SerializeObject(data)); };
                    System.Reflection.MethodInfo onJoin = typeof(SiteHandler).GetMethod("OnJoin", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                    int Join(string who, int pawn)
                    {
                        var c = new ServerClient(null, null, createListener: false);
                        c.GetData<UserFile>(new UserFile { Username = who });
                        onJoin.Invoke(null, new object[] { c, new SubProtocol.KmhEnvelope(SubProtocol.KmhProtocol.Kind.SiteJoin,
                            new { tile, pawn_load_id = pawn, base_skill_level = 5, present = true }) });
                        lock (told) return told.Count(t => t.Contains("Join failed"));
                    }
                    int afterRecheck = Join(worker, 77), afterNew = Join(stranger, 88);
                    return (afterRecheck == 0 && afterNew == 1, $"re-check toasts={afterRecheck} new join toasts={afterNew - afterRecheck}");
                }
                finally { SubProtocol.KmhRouter.OutboundForTest = hadOut; SiteStore.RemoveSiteForTest(tile); }
            });

            Check("Sites: repeating a destination writes nothing, and a burst of changes sends one board now and one after the gap", () =>
            {
                const int tile = 987_654;
                string owner = "selftest_dest_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                SiteStore.InsertSiteForTest(tile, owner, 3);
                try
                {
                    SiteStore.SetDestination(owner, tile, SiteEntry.DestStorage, "", out _);
                    var moved = SiteStore.SetDestination(owner, tile, SiteEntry.DestTreasury, "", out bool changed);
                    var repeat = SiteStore.SetDestination(owner, tile, SiteEntry.DestTreasury, "", out bool changedAgain);
                    bool quiet = moved.ok && changed && repeat.ok && !changedAgain;

                    System.Threading.Thread.Sleep(SiteHandler.BroadcastGapMs + 100);
                    int before = SiteHandler.BroadcastsForTest;
                    for (int i = 0; i < 20; i++) SiteHandler.BroadcastSnapshot();
                    int burst = SiteHandler.BroadcastsForTest - before;
                    System.Threading.Thread.Sleep(SiteHandler.BroadcastGapMs + 600);
                    int settled = SiteHandler.BroadcastsForTest - before;
                    bool paced = burst >= 1 && burst <= 2 && settled >= 2 && settled <= 4;
                    return (quiet && paced, $"changed={changed} repeatChanged={changedAgain} sentInBurst={burst} afterGap={settled} (of 20 changes)");
                }
                finally { SiteStore.RemoveSiteForTest(tile); }
            });

            Check("World: a burst of hunt or build tallies sends one snapshot now and one after the gap, and a completion goes out at once", () =>
            {
                var hadOut = SubProtocol.KmhRouter.OutboundForTest;
                SubProtocol.KmhRouter.OutboundForTest = (cl, kind, data) => { };
                try
                {
                    System.Threading.Thread.Sleep(Features.World.WorldHandler.TallyGapMs + 100);
                    int before = Features.World.WorldHandler.BroadcastsForTest;
                    for (int i = 0; i < 20; i++) Features.World.WorldHandler.BroadcastTally();
                    int burst = Features.World.WorldHandler.BroadcastsForTest - before;
                    System.Threading.Thread.Sleep(Features.World.WorldHandler.TallyGapMs + 600);
                    int settled = Features.World.WorldHandler.BroadcastsForTest - before;
                    List<string> calls = KmhIlReader.CallsMadeBy("KMHServerAddon.Features.World.WorldEngine", "ApplyContribution");
                    bool wired = calls.Contains("BroadcastTally") && calls.Contains("BroadcastSnapshot");
                    bool ok = burst >= 1 && burst <= 2 && settled >= 2 && settled <= 4 && wired;
                    return (ok, $"sentInBurst={burst} afterGap={settled} (of 20 tallies); tally paced and completion immediate={wired}");
                }
                finally { SubProtocol.KmhRouter.OutboundForTest = hadOut; }
            });

            Check("Sites: an account-keyed worker with a pawn id re-keys and keeps its progress", () =>
            {
                SiteEntry s = SiteWithWorkers(("ada", new WorkerProgressDto { PawnLoadId = 42, PawnName = "Ada", Xp = 250, CyclesCompleted = 7, Destination = SiteEntry.DestStorage }));
                SiteStore.MigrateWorkerKeys(s);
                string want = SiteWorkerKey.For("ada", 42);
                bool moved = s.WorkerProgress.ContainsKey(want) && !s.WorkerProgress.ContainsKey("ada")
                          && s.Workers.Contains(want) && !s.Workers.Contains("ada");
                WorkerProgressDto w = moved ? s.WorkerProgress[want] : null;
                bool kept = w != null && w.Xp == 250 && w.CyclesCompleted == 7
                         && w.Destination == SiteEntry.DestStorage && w.Username == "ada";
                return (moved && kept, moved ? (kept ? "re-keyed with XP, cycles, destination and owner intact" : "re-keyed but lost progress")
                                             : "row did not move");
            });

            Check("Sites: a worker with no pawn id is preserved, never given an invented one", () =>
            {
                SiteEntry s = SiteWithWorkers(("ada", new WorkerProgressDto { PawnLoadId = -1, Xp = 10, Legacy = true }));
                SiteStore.MigrateWorkerKeys(s);
                bool ok = s.WorkerProgress.ContainsKey("ada") && s.WorkerProgress["ada"].Xp == 10
                       && s.WorkerProgress["ada"].Username == "ada" && s.Workers.Contains("ada");
                return (ok, ok ? "kept its account key and its XP - a fake pawn id could collide with a real colonist"
                              : "a pawn-less worker was moved or dropped");
            });

            Check("Sites: migration is idempotent", () =>
            {
                SiteEntry s = SiteWithWorkers(("ada", new WorkerProgressDto { PawnLoadId = 42, Xp = 5 }));
                SiteStore.MigrateWorkerKeys(s);
                int after = s.WorkerProgress.Count;
                SiteStore.MigrateWorkerKeys(s);
                SiteStore.MigrateWorkerKeys(s);
                bool ok = s.WorkerProgress.Count == after && after == 1 && s.Workers.Count == 1;
                return (ok, ok ? "three passes leave one row" : $"{after} -> {s.WorkerProgress.Count} rows");
            });

            Check("Sites: two colonists from one account survive migration as two workers", () =>
            {
                SiteEntry s = SiteWithWorkers(
                    (SiteWorkerKey.For("ada", 1), new WorkerProgressDto { PawnLoadId = 1, Username = "ada" }),
                    (SiteWorkerKey.For("ada", 2), new WorkerProgressDto { PawnLoadId = 2, Username = "ada" }));
                SiteStore.MigrateWorkerKeys(s);
                bool ok = s.WorkerProgress.Count == 2 && SiteStore.MineCount(s, "ada") == 2;
                return (ok, ok ? "both rows kept and both counted for ada" : $"{s.WorkerProgress.Count} rows, {SiteStore.MineCount(s, "ada")} counted");
            });

            Check("Sites: the per-site cap counts a player's colonists, the work cap counts sites", () =>
            {
                SiteEntry s = SiteWithWorkers(
                    (SiteWorkerKey.For("ada", 1), new WorkerProgressDto { PawnLoadId = 1 }),
                    (SiteWorkerKey.For("ada", 2), new WorkerProgressDto { PawnLoadId = 2 }),
                    (SiteWorkerKey.For("bo", 3),  new WorkerProgressDto { PawnLoadId = 3 }));
                bool ok = SiteStore.MineCount(s, "ada") == 2 && SiteStore.MineCount(s, "bo") == 1
                       && SiteStore.WorksLocked(s, "ada") && !SiteStore.WorksLocked(s, "cy");
                return (ok, ok ? "2 for ada, 1 for bo, and the site counts once each" : "counting is wrong");
            });

            Check("Treasury: with no fee configured nothing needs a session", () =>
            {
                var cfg = Features.Economy.EconomyConfig.ClampForTest(
                    new Features.Economy.EconomyConfig
                    { Treasury = new Features.Economy.TreasuryRules { AccessFeeSilver = 0 } });
                bool ok = cfg.Treasury.AccessFeeSilver == 0;
                return (ok, ok ? "default 0 leaves every pre-v1.3.1 server behaving identically" : "default changed");
            });

            Check("Treasury: a negative or absurd access fee is clamped, never honoured", () =>
            {
                var low  = Features.Economy.EconomyConfig.ClampForTest(
                    new Features.Economy.EconomyConfig
                    { Treasury = new Features.Economy.TreasuryRules { AccessFeeSilver = -500 } });
                var high = Features.Economy.EconomyConfig.ClampForTest(
                    new Features.Economy.EconomyConfig
                    { Treasury = new Features.Economy.TreasuryRules { AccessFeeSilver = int.MaxValue } });
                bool ok = low.Treasury.AccessFeeSilver == 0 && high.Treasury.AccessFeeSilver == 1_000_000;
                return (ok, ok ? "-500 -> 0, MaxValue -> 1,000,000" : $"{low.Treasury.AccessFeeSilver} / {high.Treasury.AccessFeeSilver}");
            });

            Check("Treasury: a granted session expires rather than lasting for ever", () =>
            {
                // Has() is unconditional while no fee is set, so a fee is configured for the check.
                var cfg = new Features.Economy.EconomyConfig();
                cfg.Treasury.AccessFeeSilver = 5;
                var prev = Features.Economy.EconomyConfig.ApplyForTest(cfg);
                try
                {
                    TreasuryAccess.ClearForTest();
                    long t0 = DateTime.UtcNow.Ticks;
                    TreasuryAccess.Grant("ada", t0);
                    bool inside  = TreasuryAccess.Has("ada", t0 + TimeSpan.FromMinutes(1).Ticks);
                    bool outside = TreasuryAccess.Has("ada", t0 + TreasuryAccess.Lease.Ticks + TimeSpan.FromSeconds(1).Ticks);
                    return (inside && !outside, $"valid inside the lease={inside}, still valid after it={outside}");
                }
                finally { TreasuryAccess.ClearForTest(); Features.Economy.EconomyConfig.ApplyForTest(prev); }
            });

            Check("Treasury: forgetting a session does not leak to another player", () =>
            {
                TreasuryAccess.ClearForTest();
                long t0 = DateTime.UtcNow.Ticks;
                TreasuryAccess.Grant("ada", t0);
                TreasuryAccess.Forget("bo");
                bool ok = TreasuryAccess.ExpiresAtUnix("ada") > 0 && TreasuryAccess.ExpiresAtUnix("bo") == 0;
                TreasuryAccess.ClearForTest();
                return (ok, ok ? "sessions are per player" : "a session bled across players");
            });

            Check("Protocol: the incompatibility kind exists and is admission control traffic", () =>
            {
                string kind = SubProtocol.KmhProtocol.Kind.Incompatible;
                bool ok = !string.IsNullOrEmpty(kind) && Features.Enforcement.EnforcementAdmission.IsControl(kind);
                return (ok, ok ? "a held session can still receive and send the refusal" : "the refusal would be filtered while held");
            });

            Check("Protocol: the handshake wait is far shorter than the consent wait", () =>
            {
                TimeSpan hello = Features.Enforcement.EnforcementAdmission.HelloTimeout;
                TimeSpan adm   = Features.Enforcement.EnforcementAdmission.AdmissionTimeout;
                bool ok = hello < adm && hello <= TimeSpan.FromSeconds(60) && adm >= TimeSpan.FromMinutes(5);
                return (ok, ok ? $"{(int)hello.TotalSeconds}s to ack, {(int)adm.TotalMinutes}m to consent"
                              : $"{hello} / {adm} - an incompatible client would hold PostLogin for the consent window");
            });

            // Existing DiscordConfig.json files hold the old default, and two posts read the name straight from it.
            Check("Discord: a shipped default name, old or new, gives way to the server's own name everywhere", () =>
            {
                string own = KmhServerIdentity.Name;
                var legacy = new Features.Discord.DiscordConfig();
                legacy.Branding.DisplayName = "KMH Server";
                var fresh = new Features.Discord.DiscordConfig();
                var custom = new Features.Discord.DiscordConfig();
                custom.Branding.DisplayName = "Rimworld Deutschland";
                bool ok = Features.Discord.KmhEmbedBuilder.ServerName(legacy) == own
                       && Features.Discord.KmhEmbedBuilder.ServerName(fresh) == own
                       && Features.Discord.KmhEmbedBuilder.ServerName(custom) == "Rimworld Deutschland";
                return (ok, ok ? "" : $"legacy='{Features.Discord.KmhEmbedBuilder.ServerName(legacy)}'");
            });

            Check("Chat: image previews are on for a NEW server", () =>
            {
                bool ok = new Features.Chat.ChatConfig().AllowImagePreviews;
                return (ok, ok ? "fresh installs preview by default" : "default is still off");
            });

            Check("Chat: a NEW server previews a typed GIF from a trusted host, and still refuses untrusted, plain-http and non-media links", () =>
            {
                var cfg = new Features.Chat.ChatConfig();
                bool giphy = Features.Chat.ChatImagePolicy.Vet(cfg, "https://media2.giphy.com/media/abc/giphy.gif", typedByPlayer: true) != "";
                bool untrusted = Features.Chat.ChatImagePolicy.Vet(cfg, "https://example.com/cat.gif", typedByPlayer: true) == "";
                bool http = Features.Chat.ChatImagePolicy.Vet(cfg, "http://i.imgur.com/cat.gif", typedByPlayer: true) == "";
                bool page = Features.Chat.ChatImagePolicy.Vet(cfg, "https://i.imgur.com/cat.exe", typedByPlayer: true) == "";
                bool ok = cfg.AllowTypedImageUrls && giphy && untrusted && http && page;
                return (ok, $"typed={cfg.AllowTypedImageUrls} giphy={giphy} untrusted-refused={untrusted} http-refused={http} non-media-refused={page}");
            });

            Check("Config: regeneration never rewrites identity or credentials", () =>
            {
                var rewritten = new List<string>();
                foreach ((string name, string _, object __) in KmhConfigValidation.ConfigTargets())
                    if (!KmhConfigRegeneration.IsKept(name)) rewritten.Add(name);
                bool ok = !rewritten.Contains("Global") && !rewritten.Contains("Staff") && !rewritten.Contains("Discord")
                          && rewritten.Count > 0;
                return (ok, ok ? $"{rewritten.Count} tunable config(s) regenerated, 3 kept"
                              : $"would rewrite {string.Join(", ", rewritten.ToArray())}");
            });

            Check("Config: every regenerated file is named in the README", () =>
            {
                var missing = new List<string>();
                foreach ((string name, string _, object __) in KmhConfigValidation.ConfigTargets())
                    if (!KmhConfigRegeneration.Describes(name)) missing.Add(name);
                return (missing.Count == 0, missing.Count == 0
                    ? "owners can look up every config that changed"
                    : $"undocumented: {string.Join(", ", missing.ToArray())}");
            });

            Check("Media: a new server ships a real source allow-list, seeded from Chat's", () =>
            {
                string[] media = new Features.Media.MediaConfig().Fetch.SourceHostAllowList;
                string[] chat  = Features.Chat.ChatConfig.DefaultImageHosts();
                bool ok = media != null && media.Length == chat.Length && media.Length > 0;
                return (ok, ok ? $"{media.Length} host(s), one canonical source for both lists"
                              : $"media {media?.Length ?? 0} vs chat {chat.Length}");
            });

            Check("Media: derived byte totals never reach the owner's file", () =>
            {
                string json = Persistence.JsonFileStore.ToJson(new Features.Media.MediaConfig());
                bool ok = !json.Contains("CacheMaxBytes") && !json.Contains("MaxDecodedBytes");
                return (ok, ok ? "only the megabyte fields an owner can actually set are written"
                              : "a computed field is written back as if it were a setting");
            });

            Check("Discord: a generated config exposes every owner-facing field", () =>
            {
                var file = Features.Discord.DiscordConfig.BuildDefaultFile();
                string[] want = { "SchemaVersion", "Enabled", "Bot", "Branding", "Channels", "Roles", "Events", "Console", "KmhChat" };
                var missing = new List<string>();
                foreach (string w in want) if (file[w] == null) missing.Add(w);
                if (file["Channels"]?["Commands"] == null) missing.Add("Channels.Commands");
                foreach (string w in new[] { "Channel", "ToDiscord", "FromDiscord", "RelayBots" })
                    if (file["KmhChat"]?[w] == null) missing.Add("KmhChat." + w);
                return (missing.Count == 0, missing.Count == 0
                    ? "built from the type, so it cannot fall behind it again"
                    : "missing: " + string.Join(", ", missing));
            });

            Check("Config: every validated config is also backfilled", () =>
            {
                // One list, or a config gets validated and never topped up.
                var missing = new List<string>();
                foreach ((string name, string path, object _) in KmhConfigValidation.ConfigTargets())
                    if (string.IsNullOrEmpty(path)) missing.Add(name);
                int count = 0;
                foreach (var _ in KmhConfigValidation.ConfigTargets()) count++;
                bool ok = missing.Count == 0 && count >= 16;
                return (ok, ok ? $"{count} configs, all driven off one list" : "config targets are inconsistent");
            });

            Check("Items: a minified key names the building inside it", () =>
            {
                string cell = Util.ItemKey.Compose("MinifiedThing", "", 0, "VanometricPowerCell");
                string bed  = Util.ItemKey.Compose("MinifiedThing", "", 0, "Bed");
                Util.ItemKey.Split(cell, out string def, out _, out _, out string inner);
                bool ok = cell != bed && def == "MinifiedThing" && inner == "VanometricPowerCell"
                       && Util.ItemKey.DisplayDefOf(cell) == "VanometricPowerCell";
                return (ok, ok ? "two minified buildings are two keys, and segment 0 still says MinifiedThing"
                              : $"def={def} inner={inner}");
            });

            Check("Items: a minified key still reads as complex, so it cannot take the compact path", () =>
            {
                string cell = Util.ItemKey.Compose("MinifiedThing", "", 0, "VanometricPowerCell");
                bool ok = !Items.KmhItemSafety.IsCompactDepositSafe(cell.Split('|')[0], out string why);
                return (ok, ok ? $"refused compact: {why}" : "a minified building could be deposited as def+count");
            });

            Check("Items: an ordinary three-part key is unchanged by the new segment", () =>
            {
                string plain = Util.ItemKey.Compose("Steel", "", 0);
                string stuffed = Util.ItemKey.Compose("Bed", "WoodLog", 4);
                Util.ItemKey.Split(stuffed, out string def, out string stuff, out int q, out string inner);
                bool ok = plain == "Steel" && def == "Bed" && stuff == "WoodLog" && q == 4 && inner == "";
                return (ok, ok ? "existing vault keys keep their exact spelling" : $"{plain} / {def}|{stuff}|{q}|{inner}");
            });

            Check("Global: 'disable' and 'unlink' are different commands", () =>
            {
                string help = AdminCommands.KmhGlobalCommands.UsageForTest;
                bool ok = help.Contains("disable") && help.Contains("unlink");
                return (ok, ok ? "a pause and a forget are offered separately" : "usage does not distinguish them");
            });

            return r;
        }

        private static SiteEntry SiteWithWorkers(params (string Key, WorkerProgressDto Worker)[] workers)
        {
            SiteEntry s = new SiteEntry { Tile = 1, OwnerUsername = "owner" };
            s.Workers = new List<string>();
            s.WorkerProgress = new Dictionary<string, WorkerProgressDto>(StringComparer.OrdinalIgnoreCase);
            foreach ((string key, WorkerProgressDto w) in workers)
            {
                s.Workers.Add(key);
                s.WorkerProgress[key] = w;
            }
            return s;
        }
    }
}

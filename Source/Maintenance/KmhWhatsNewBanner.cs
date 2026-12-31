using KMHServerAddon.Diagnostics;

namespace KMHServerAddon.Maintenance
{
    // Shown once after an update. Main.cs gates this by the saved build stamp.
    internal static class KmhWhatsNewBanner
    {
        internal static string[] LinesForTest => LinesFor("1.3.0.0");

        private static readonly string[] Patch141 =
        {
            "New in v1.4.1 (build rel-318; players need build rel-318 of the Colony Nexus mod - older ones are asked to update through the Steam Workshop and restart RimWorld):",
            "  - Works with RimWorld Together 26.12.31.1 as well. Player saves and the server password from an older version are converted by themselves; UseClientSave is not needed.",
            "  - Repairs for RimWorld Together itself are built in. RwtServerFixes.dll and RwtSlowDownloads.dll in kmh-extensions are skipped and can be deleted.",
            "  - Direct trades are all or nothing and can carry colonists, prisoners and animals (Features.json RwtDirectTrades).",
            "  - Stone chunks and other single items share one vault row, and players can discard goods from their own vault.",
            "  - Better default limits. Those you never changed have moved to them and are listed above in this log; the ones you set yourself stay.",
        };

        private static readonly string[] Patch1402 =
        {
            "New in v1.4.0.2 (build rel-317; players need build rel-317 of the Colony Nexus mod - players on 1.4.0.1 are refused with a message to update through the Steam Workshop and restart RimWorld):",
            "  - Vault, guild vault and market rows combine stacks that RimWorld would stack: five 75-unit wood stacks show as one row of 375. Different material, quality, ingredients, mod state or indivisible lots stay apart, and each stack keeps its own condition.",
            "  - Players choose an exact amount (drag, arrows with RimWorld's quantity keys, or typing) and the item's info button shows what is really there.",
            "  - Market purchases name an exact amount and price. The server checks the item, price and stock under its lock and refuses a changed order whole: nothing is charged, taken or delivered.",
            "  - A vault item withdrawal over Treasury.MaxItemDepositQtyPerTx (Economy.json, default 25,000, 0 = off) is refused whole with a message instead of quietly delivering less, and the limit is sent to players' pickers. A withdrawal the row can no longer fill takes nothing.",
            "  - A market reservation interrupted by a stop returns its goods once at the next start; an item that fails its safety check is held in recovery ('kmh recover') instead of being lost.",
            "  - Mail notices count the items inside attached stacks, and returned attachments say what came back.",
            "  - The wire protocol stays v4, and the config schema and data format stay as they were.",
        };

        private static readonly string[] Hotfix =
        {
            "New in v1.4.0.1 (build rel-310; players need build rel-310 or newer of the Colony Nexus mod):",
            "  - Every player must be signed in with Steam, confirmed through Colony Nexus Global. A server that is not registered admits nobody: 'kmh global private' registers it unlisted (setup does this by default).",
            "  - The wire protocol is now v4: players on v1.4.0 or rel-307 (v3) are refused with a message to update Colony Nexus through the Steam Workshop and restart RimWorld. Saves and player data are not affected.",
            "  - Gifts, trades and market payments are kept in a journal until the games involved have saved them. 'setup rollback' stops while any is unsettled ('kmh inspect transfers').",
            "  - Before a stop or restart, every player online is asked to save, and the stop waits up to 20 s for those saves.",
            "  - A player's save upload replaces the old save in one step: a full disk or a stop mid-write no longer leaves a cut-off save.",
            "  - Saves past RimWorld Together's 16 MiB limit (up to 64 MiB) go through for players on the 1.4.0.1 mod, and a long upload no longer times the connection out.",
            "  - Adding a map object on a tile that already has one, or removing one the server no longer has, no longer disconnects the player.",
            "  - A connection lost mid-packet ends after 90 s instead of holding a player slot, and gifts and payouts go to a player's newest session.",
            "  - Quest sites show to every player as markers and their tiles are reserved; v1.4.0's quest-site records are taken over at the first start without deleting anything ('kmh quest-sites').",
            "  - Videos in chat are converted for players' games with yt-dlp, ffmpeg and ffprobe; 'setup check' says whether they are installed, and it and each Docker start replace a yt-dlp older than 14 days.",
            "  - 'kmh restart' exits with code 42: a systemd unit written before rel-308 needs SuccessExitStatus=42 and RestartForceExitStatus=42 (SETUP.txt).",
            "  - The quest-site, gravship and world-sync fixes are in the 1.4.0.1 mod: see the release notes.",
        };

        private static readonly string[] Kept141 =
        {
            "Your data and the settings you chose are unchanged.",
            "",
        };

        private static readonly string[] Release =
        {
            "New in v1.4.0:",
            "  - v1.4.0 kept protocol v3, so v1.3.1 clients still connected to it; v1.4.0.1 moves to v4 (above), so every player needs the matching 1.4.0.1 build.",
            "  - Fourth game speed for every player with the 1.4.0 client, on by default. FourthSpeed=false in Config/Features.json keeps it for RimWorld Together admins in development mode; 'kmh reload features' applies a change live. Server timers run on real time, so a faster game earns nothing faster.",
            "  - Discord linking, redesigned: players link Discord once on their Colony Nexus account, and this server asks each of them in game before it uses that link. /kmh link codes keep working while LegacyCodeLinking is on. Discord Administrators are moderators only while Roles.TrustGuildAdministrators is true; an updated server keeps true, so nothing changes until you turn it off.",
            "  - 'kmh doctor' now checks the Discord bot and every Discord id, and warns when no owner is set or when Colony Nexus players never reach the API port; 'kmh discord test' posts a test line.",
            "  - A setup wizard: 'KMHServerAddon setup' checks, configures, backs up, restores, updates and rolls back this server. See 'Quick start' in SETUP.txt.",
            "  - Lighter joins and refreshes: each join's boards are sent once, an open window that asks again for a board that has not changed gets a few bytes instead of the whole board, and catalogs this server already holds are not uploaded again.",
            "  - Less work per player: a snapshot is built once per refresh for everyone who sees the same thing, and world progress is saved on a timer.",
            "  - Value stays where it belongs: a deposit approved in time is completed even if it arrives late, exactly once; house tax that could not be credited is held for the house pool ('kmh recover retry' sends it there, 'refund' refuses it); a developers-only report is relayed only by the server it was written on.",
            "  - Hardening and many fixes from a full review: trading, guilds, sites, Discord, backups and recovery.",
            "  - The unused Discord icon files are no longer installed; an existing KMH-Data/Icons folder is left alone and can be deleted.",
        };

        private static readonly string[] Patch1312Highlights =
        {
            "New in v1.3.1.2:",
            "  - RimWorld Together 26.11.21.1 support: on its first start the add-on renames each player's save and each RimWorld Together guild file to the names that release looks for, so returning players keep their colony. Never start 26.11.21.1 with an older Colony Nexus.",
            "  - On RimWorld Together 26.11.21.1, players outside a RimWorld Together guild are no longer disconnected at login once any guild exists.",
            "  - Linking Discord now ends with /kmh link confirm in game, so a link code someone else saw links nothing.",
            "  - A connection that never logged in (a port scan) no longer disconnects players who form or move a caravan, trade, send aid or a raid, use a settlement's Info button or sell on the RimWorld Together market.",
            "  - Moving a settlement by gravship or abandoning one no longer disconnects a player whose game still had a settlement the server had already dropped.",
            "  - A gravship landing the server already recorded no longer disconnects the player when their game lands there again after losing its save (a crash or a dropped connection after the landing).",
            "  - A second player starting \"The Gravship\" (every such colony starts on the same orbit tile) is no longer disconnected; another player's settlement and map are still never changed.",
            "  - The site output picker offers every eligible item on large modpacks (steel, stone, wood and crops were missing), shows the skill a site of it would use, and leaves out items a site cannot be built on.",
        };

        private static readonly string[] PatchHighlights =
        {
            "New in v1.3.1.1:",
            "  - Enforcing servers show up in RimWorld Together's server browser again.",
            "  - A mod list Colony Nexus kept from before a reinstall is replaced on the next heartbeat.",
        };

        private static readonly string[] KeptNote =
        {
            "Your configs are unchanged apart from new settings added with their defaults, and every v1.3.1 client still connects.",
        };

        // Every update to 1.4.0 moves the treasury, whatever it does to configs.
        private static readonly string[] TreasuryNote =
        {
            "The treasury now keeps one file per vault, with the old Treasury.json kept beside it as a backup.",
            "Going back to an older Colony Nexus needs 'kmh treasury-store export-legacy' first - see 'Updating to 1.4.0' in SETUP.txt.",
            "",
        };

        private static readonly string[] Highlights =
        {
            "v1.3.1 'Connected Worlds' brings Guild Federation, and puts this server on the Colony Nexus browser if you want it there.",
            "",
            "READ BEFORE YOU UPGRADE - two things change for everyone:",
            "",
            "  1. Every player MUST update. The wire protocol moves to v3, so v1.3.0 and v1.2.x clients are refused with an explanation rather than let in. Update the server and the Colony Nexus mod together.",
            "  2. Your tunable configs are REGENERATED from v1.3.1 defaults, not migrated - values you set are replaced. Your originals are copied to a 'premigration-config' folder under KMH-Data-Backups first, and boot refuses to migrate at all if that copy cannot be made and verified. Global.json, Staff.json and the Discord config are never regenerated.",
            "",
            "New in v1.3.1:",
            "  - Guild Federation: guilds on different servers join one federation, with members, a leader, weekly objectives, renown levels and small local bonuses. Nothing - no silver, items or resources - moves between servers. A server listed on Colony Nexus Global federates through its listing; an unlisted one needs a private Colony Nexus Global identity, which stays off until you turn it on ('KMHServerAddon setup configure', or BackendIdentity=true in Config/Global.json). 'kmh setup info' shows what is sent, and 'kmh global disable' stops it.",
            "  - The Connected Treasury (moving silver between servers) is OFF in this release, whatever your old 'Connected' setting was.",
            "  - Colony Nexus Global: run 'kmh global setup' to link an owner account and choose whether the browser lists this server. Listing is your choice; 'kmh global disable' takes you back out. Your account approves the link in a browser; the server proves itself with a signing key it generates and never sends.",
            "  - A new signing key without a new identity: 'kmh global rotate' replaces a key that still works, 'kmh global recover' one you lost or that Global refuses, and 'kmh global rebind <code>' is the operator-assisted path. SETUP.txt explains each.",
            "  - Settings are smaller and grouped: about 230 top-level values became about 127. Config/README.txt explains what each file does, and 'kmh config' shows every setting with its current value.",
            "  - Quieter logs: enforcement and media pushes stop retrying a client that has gone, instead of filling the console with one line per chunk.",
            "",
            "From v1.3.0:",
            "",
            "Frontier:",
            "  - Sites now have an archetype (Farmland, Quarry, Woodland, Ranch, Roadworks, Custom) that names the site and decides which colonist skill its work uses. Existing sites read as Custom and keep producing exactly what they produced.",
            "  - Site buildings, storage and condition: production raises output, housing raises the worker cap, storage holds output for bulk collection. A damaged site produces less but is never worthless, and nothing lowers condition on its own - no decay, no upkeep chore.",
            "  - Roadworks builds persistent roads: Trail, Road, then Highway, unlocked by site tier. Crossing existing road costs nothing, and cancelling returns the silver for whatever is still unbuilt. Turn it off with Sites.json AllowRoadworks.",
            "  - Frontier Operations: a server-side director opens objectives on the map - the first restores a derelict ruin - and hands the location to whoever earned it. The reward is capped to what the House Pool can back, and the operation does not open if that falls below the configured minimum, so nothing is minted. On by default and limited by its spawn budget, cooldowns and location caps; tune it in Frontier.json and inspect with 'kmh frontier'.",
            "",
            "Communications:",
            "  - Colony Nexus chat: server-wide, per-guild and direct-message channels, with history on reconnect, per-user rate limits and a server-side log of every message.",
            "  - Player mail: write to another player and attach silver, items or gear. Attachments are held by the server, recallable while unread, and returned automatically if never claimed.",
            "",
            "Economy:",
            "  - Off-map Colony Nexus value (treasury, guild vault, listings, auctions, wants, bounties, mail) now counts toward RimWorld raid scaling on v1.3.0+ clients, so parking wealth in Colony Nexus is not a safe haven. Set Config/Features.json Wealth=false if you would rather it were.",
            "  - Standings statistics that always read zero now record what players actually did: worker XP belongs to the colonist who earned it, 'Sites' means what you control now, and Frontier captures are history that joins the season archive.",
            "",
            "Owners:",
            "  - The download is now a folder rather than a single .exe - extract all of it beside your RWT server. Renaming it into a panel's fixed GameServer.exe slot still works.",
            "  - New commands: 'kmh roadworks', 'kmh frontier', and 'kmh worldquest deliver' to credit a delivery lost to a disconnect.",
        };

        // Only an update from before v1.3.1 regenerates configs; from v1.3.1 on they are kept, so that warning is not repeated.
        internal static string[] LinesFor(string fromBuild)
        {
            bool parsed = System.Version.TryParse(fromBuild, out var v);
            // From 1.4.0 the treasury has already moved and 1.4.0's notes were shown; from 1.4.0.1 its notes were too.
            if (parsed && v >= new System.Version(1, 4, 0, 2)) return Kept141.Concat(Patch141).ToArray();
            if (parsed && v >= new System.Version(1, 4, 0, 1)) return Kept141.Concat(Patch141).Concat(new[] { "" }).Concat(Patch1402).ToArray();
            if (parsed && v >= new System.Version(1, 4, 0)) return Kept141.Concat(Patch141).Concat(new[] { "" }).Concat(Patch1402).Concat(new[] { "" }).Concat(Hotfix).ToArray();
            bool kept = parsed && v >= new System.Version(1, 3, 1);
            bool missed1312 = !parsed || v < new System.Version(1, 3, 1, 2);
            bool missedPatch = !parsed || v < new System.Version(1, 3, 1, 1);
            IEnumerable<string> lines = (kept ? KeptNote : new string[0]).Concat(TreasuryNote).Concat(Patch141).Concat(new[] { "" }).Concat(Patch1402).Concat(new[] { "" })
                .Concat(Hotfix).Concat(new[] { "" }).Concat(Release);
            if (missed1312) lines = lines.Concat(new[] { "" }).Concat(Patch1312Highlights);
            if (missedPatch) lines = lines.Concat(new[] { "" }).Concat(PatchHighlights);
            if (!kept) lines = lines.Concat(new[] { "" }).Concat(Highlights);
            return lines.ToArray();
        }

        internal static string Title(string fromBuild) => string.IsNullOrWhiteSpace(fromBuild)
            ? $"  {Constants.DisplayName} updated to {KmhVersion.Display}. What's new:"
            : $"  {Constants.DisplayName} updated from {fromBuild} to {KmhVersion.Display}. What's new:";

        public static void Print(string fromBuild)
        {
            ServerLog.Info("======================================================================");
            ServerLog.Success(Title(fromBuild));
            ServerLog.Info("----------------------------------------------------------------------");

            foreach (string line in LinesFor(fromBuild))
            {
                ServerLog.Info(string.IsNullOrEmpty(line) ? "" : "  " + line);
            }

            ServerLog.Info("----------------------------------------------------------------------");
            ServerLog.Info("  Full notes: https://github.com/KNAPPE0/KMH-Server-Addon");
            ServerLog.Info("  This message only shows once per update.");
            ServerLog.Info("======================================================================");
        }
    }
}
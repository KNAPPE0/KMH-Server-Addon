using System;
using System.Collections.Generic;
using HarmonyLib;
using KMHServerAddon.Diagnostics;
using KMHServerAddon.SubProtocol;

namespace KMHServerAddon.Features.Guilds.Patches
{
    [HarmonyPatch(typeof(PM_Chat), nameof(PM_Chat.Receive))]
    internal static class Patch_PM_Chat_GuildCommands
    {
        private const string CommandPrefix = "/kmh guild";

        [HarmonyPrefix]
        private static bool Prefix(ServerClient client, byte[] bytes)
        {
            PKT_Chat pkt;
            try { pkt = Serializer.ConvertBytesToObject<PKT_Chat>(bytes); }
            catch { return true; }
            if (pkt == null || !pkt.IsCommand) return true;

            string msg = (pkt.Message ?? "").Trim();
            // Word-boundary match, so "/kmh guildfoo" falls through to RWT.
            if (!(msg.Equals(CommandPrefix, StringComparison.OrdinalIgnoreCase)
                  || msg.StartsWith(CommandPrefix + " ", StringComparison.OrdinalIgnoreCase)))
                return true;

            try
            {
                HandleCommand(client, msg);
            }
            catch (Exception ex)
            {
                ServerLog.Error("Guild command handler threw", ex);
                try { PM_Chat.SendConsoleMessage(client, "[Colony Nexus] Guild command failed unexpectedly."); }
                catch { }
            }
            return false; // skips RWT's own chat-command dispatch
        }

        private static void HandleCommand(ServerClient client, string raw)
        {
            string username = client?.GetData<UserFile>()?.Username;
            if (string.IsNullOrEmpty(username))
            {
                Reply(client, "You must be logged in to use guild commands.");
                return;
            }

            // Rebuilt so handlers still see [1]=sub and [2]=arg after the two-word prefix is removed.
            string rest = raw.Length > CommandPrefix.Length ? raw.Substring(CommandPrefix.Length).Trim() : "";
            string[] restParts = rest.Length == 0
                ? Array.Empty<string>()
                : rest.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            string[] parts = new string[restParts.Length + 1];
            parts[0] = CommandPrefix;
            Array.Copy(restParts, 0, parts, 1, restParts.Length);
            string sub = parts.Length > 1 ? parts[1].ToLowerInvariant() : "help";

            // A second way into the guild stores: a change clears the router's gates for kmh.guild.* (a held or unhandshaken
            // session changes nothing) and is counted for its whole run so a reset or backup waits for it.
            if (Mutates(sub) && (Features.Enforcement.EnforcementAdmission.IsHeld(client) || !KmhHandshakeHandler.IsCompatible(client)))
            {
                Reply(client, "Guild changes need Colony Nexus running and admitted on this server.");
                return;
            }
            // RWT does not rate-limit chat commands, so a macro could outpace the router.
            if (Mutates(sub) && !KmhRouter.AllowChatCommand(client))
            {
                Reply(client, "Slow down - guild commands are limited like everything else.");
                return;
            }
            // Same freeze the router applies, or a frozen account could still donate through chat.
            if (Mutates(sub) && Features.Moderation.KmhEconomyGuard.IsFrozen(username))
            {
                Reply(client, Features.Moderation.KmhEconomyGuard.FrozenRefusal);
                return;
            }
            Maintenance.KmhValueOps.Scope op = null;
            if (Mutates(sub) && (op =Maintenance.KmhValueOps.BeginFeature(Maintenance.KmhIngress.ClientChat, "guilds", out string refusal)) == null)
            {
                Reply(client, refusal);
                return;
            }
            using (op) Dispatch(client, username, sub, parts);
        }

        private static void Dispatch(ServerClient client, string username, string sub, string[] parts)
        {
            switch (sub)
            {
                case "create":   HandleCreate(client, username, parts);   return;
                case "join":     HandleJoin(client, username, parts);     return;
                case "leave":    HandleLeave(client, username);           return;
                case "list":     HandleList(client);                      return;
                case "whoami":   HandleWhoami(client, username);          return;
                case "transfer": HandleTransfer(client, username, parts); return;
                case "invite":   HandleInvite(client, username, parts);   return;
                case "setopen":  HandleSetOpen(client, username, parts);  return;
                case "deposit":  HandleDeposit(client, username, parts);  return;
                case "withdraw": HandleWithdraw(client, username, parts); return;
                case "perks":    HandlePerks(client, username);           return;
                case "buyperk":  HandleBuyPerk(client, username, parts);  return;
                case "help":
                default:
                    HandleHelp(client);
                    return;
            }
        }

        private static bool Mutates(string sub)
        {
            switch (sub)
            {
                case "create": case "join": case "leave": case "transfer": case "invite":
                case "setopen": case "deposit": case "withdraw": case "buyperk":
                    return true;
                default:
                    return false;
            }
        }

        private static void HandleInvite(ServerClient client, string username, string[] parts)
        {
            if (parts.Length < 3) { Reply(client, "Usage: /kmh guild invite <username>"); return; }
            // A notice queued under a name nobody plays under is never drained.
            string target = Features.PlayerStats.PlayerStatsStore.KnownOrAccountName(parts[2]);
            if (target == null) { Reply(client, "Nobody by that name has played on this server."); return; }
            if (GuildStore.Invite(username, target, out string gname, out string err, out bool already))
            {
                Reply(client, $"Invited {target}. They can /kmh guild join now.");
                if (already) return;
                ServerLog.Info($"Guild: {username} invited {target}");
                Notifications.KmhNotify.ToUser(target, "positive", $"Guild invite: {gname}",
                    $"{username} invited you to join '{gname}'. Open the Guild Hall (Colony Nexus tab) to accept or decline.");
            }
            else Reply(client, $"Could not invite: {err}");
        }

        // No argument, or a word that is neither, is a usage error: guessing "off" silently closed an open guild.
        private static void HandleSetOpen(ServerClient client, string username, string[] parts)
        {
            string arg = parts.Length >= 3 ? parts[2].ToLowerInvariant() : "";
            bool? open = arg == "on" || arg == "true" ? true : arg == "off" || arg == "false" ? false : (bool?)null;
            if (open == null) { Reply(client, "Usage: /kmh guild setopen <on|off>"); return; }
            bool changed = GuildStore.SetOpenJoin(username, open.Value, out string err);
            if (changed || err == "noop") Reply(client, $"Guild is {(changed ? "now" : "already")} {(open.Value ? "open - anyone can join" : "invite-only")}.");
            else Reply(client, $"Could not change join mode: {err}");
        }

        private static void HandleDeposit(ServerClient client, string username, string[] parts)
        {
            if (!Amount(client, parts, "deposit", out int amount)) return;
            Outcome(client, GuildStore.DepositToGuild(username, amount, out string err), err,
                    $"Contribution of {Util.SilverFmt.Format(amount)} pending - save your game to finalize.", "Could not deposit",
                    $"{username} started a pending {amount}s guild contribution (chat)");
        }

        private static void HandleWithdraw(ServerClient client, string username, string[] parts)
        {
            if (!Amount(client, parts, "withdraw", out int amount)) return;
            Outcome(client, GuildStore.WithdrawFromGuild(username, amount, out string err), err,
                    $"Withdrew {Util.SilverFmt.Format(amount)} from your guild vault.", "Could not withdraw",
                    $"{username} withdrew {amount}s from guild vault");
        }

        // One reply shape for every command that calls the store: the success line and a log, or why not.
        private static void Outcome(ServerClient client, bool ok, string err, string success, string failed, string log)
        {
            if (!ok) { Reply(client, $"{failed}: {err}"); return; }
            Reply(client, success);
            ServerLog.Info($"Guild: {log}");
        }

        private static bool Amount(ServerClient client, string[] parts, string verb, out int amount)
        {
            if (parts.Length >= 3 && int.TryParse(parts[2], System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out amount) && amount > 0) return true;
            amount = 0;
            Reply(client, $"Usage: /kmh guild {verb} <amount>");
            return false;
        }

        // Everything after the subcommand, since guild names have spaces.
        private static bool Rest(ServerClient client, string[] parts, string usage, out string rest)
        {
            rest = parts.Length >= 3 ? string.Join(" ", parts, 2, parts.Length - 2) : null;
            if (rest == null) Reply(client, "Usage: /kmh guild " + usage);
            return rest != null;
        }

        private static void HandlePerks(ServerClient client, string username)
        {
            List<string> lines = GuildStore.DescribePerksFor(username);
            if (lines == null)
            {
                Reply(client, "You are not in a guild.");
                return;
            }
            long vault = Features.Treasury.TreasuryStore.GetGuildSilver(GuildStore.CurrentGuildOf(username));
            Reply(client, $"Guild perks (vault: {Util.SilverFmt.Format(vault)}):");
            foreach (string l in lines) Reply(client, l);
            Reply(client, "Buy with: /kmh guild buyperk <key>   (Admin or Owner, paid from vault)");
        }

        private static void HandleBuyPerk(ServerClient client, string username, string[] parts)
        {
            if (parts.Length < 3)
            {
                Reply(client, "Usage: /kmh guild buyperk <key>   (see /kmh guild perks)");
                return;
            }
            string perkKey = parts[2];
            if (GuildStore.BuyPerk(username, perkKey, out string reason, out int newLevel, out int cost))
            {
                Reply(client, $"Purchased {GuildStore.PerkLabel(perkKey)} (now Lv {newLevel}) for {Util.SilverFmt.Format(cost)}.");
                ServerLog.Info($"Guild: {username} bought perk '{perkKey}' -> Lv {newLevel}");
            }
            else
            {
                Reply(client, $"Could not buy {GuildStore.PerkLabel(perkKey)}: {reason}");
            }
        }

        // Replies name the guild as stored, not as typed.
        private static void HandleCreate(ServerClient client, string username, string[] parts)
        {
            if (!Rest(client, parts, "create <name>", out string name)) return;
            bool ok = GuildStore.CreateGuildAndJoinAsAdmin(username, name, out string err);
            string made = GuildStore.CurrentGuildOf(username) ?? name;
            Outcome(client, ok, err, $"Guild '{made}' created. You are its Owner.", "Could not create guild", $"{username} created guild '{made}'");
        }

        private static void HandleJoin(ServerClient client, string username, string[] parts)
        {
            if (!Rest(client, parts, "join <name>", out string name)) return;
            bool ok = GuildStore.JoinGuild(username, name, out string err);
            string joined = GuildStore.CurrentGuildOf(username) ?? name;
            Outcome(client, ok, err, $"Joined guild '{joined}'.", "Could not join", $"{username} joined guild '{joined}'");
        }

        private static void HandleLeave(ServerClient client, string username)
        {
            string guild = GuildStore.CurrentGuildOf(username);
            bool ok = GuildStore.Leave(username, out string err);
            Outcome(client, ok, err, "Left your guild.", "Could not leave", $"{username} left '{guild}'");
            if (ok) GuildHandler.BroadcastToGuild(guild);
        }

        private static void HandleList(ServerClient client)
        {
            List<(string Name, int MemberCount)> guilds = GuildStore.ListGuilds();
            if (guilds.Count == 0)
            {
                Reply(client, "No guilds exist yet. Create one with /kmh guild create <name>.");
                return;
            }
            Reply(client, $"Guilds ({guilds.Count}):");
            foreach ((string name, int count) in guilds)
            {
                Reply(client, $"  • {name} - {count} member{(count == 1 ? "" : "s")}");
            }
        }

        private static void HandleWhoami(ServerClient client, string username)
        {
            string g = GuildStore.CurrentGuildOf(username);
            Reply(client, string.IsNullOrEmpty(g)
                ? "You are not in a guild."
                : $"You are in guild '{g}'.");
        }

        private static void HandleTransfer(ServerClient client, string username, string[] parts)
        {
            if (parts.Length < 3) { Reply(client, "Usage: /kmh guild transfer <username>"); return; }
            string target = parts[2];
            Outcome(client, GuildStore.TransferAdmin(username, target, out string err), err,
                    $"Ownership transferred to {target}. You are now an Admin.", "Could not transfer",
                    $"{username} transferred guild ownership to {target}");
        }

        // Ranks as GuildPermissions grants them: the creator is the Owner, and a withdrawal is capped by rank.
        private static void HandleHelp(ServerClient client)
        {
            Reply(client, "Colony Nexus guild commands:");
            Reply(client, "  /kmh guild create <name>      - start a new guild (you become its Owner)");
            Reply(client, "  /kmh guild join <name>        - join an existing guild");
            Reply(client, "  /kmh guild leave              - leave your current guild");
            Reply(client, "  /kmh guild transfer <user>    - (Owner) hand ownership to another member");
            Reply(client, "  /kmh guild invite <user>      - (Moderator+) invite a player to join");
            Reply(client, "  /kmh guild setopen <on|off>   - (Admin+) allow anyone to join without an invite");
            Reply(client, "  /kmh guild deposit <amount>   - contribute personal silver to the guild vault");
            Reply(client, "  /kmh guild withdraw <amount>  - take silver from the guild vault (daily cap by rank)");
            Reply(client, "  /kmh guild perks              - show perk levels + next-level costs");
            Reply(client, "  /kmh guild buyperk <key>      - (Admin+) buy a perk level from the vault");
            Reply(client, "  /kmh guild list               - list every guild + member count");
            Reply(client, "  /kmh guild whoami             - show your current guild");
            Reply(client, "  /kmh guild help               - show this list");
        }

        private static void Reply(ServerClient client, string text)
        {
            try { PM_Chat.SendConsoleMessage(client, $"[Colony Nexus] {text}"); }
            catch (Exception ex) { ServerLog.Error("Guild Reply send failed", ex); }
        }
    }
}

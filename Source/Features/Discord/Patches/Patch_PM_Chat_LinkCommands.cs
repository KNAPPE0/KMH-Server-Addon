using System;
using HarmonyLib;
using KMHServerAddon.Diagnostics;
using KMHServerAddon.Features.LinkedAccounts;

namespace KMHServerAddon.Features.Discord.Patches
{
    [HarmonyPatch(typeof(PM_Chat), nameof(PM_Chat.Receive))]
    internal static class Patch_PM_Chat_LinkCommands
    {
        private const string CmdLink   = "/kmh link";
        private const string CmdUnlink = "/kmh unlink";

        [HarmonyPrefix]
        internal static bool Prefix(ServerClient client, byte[] bytes)
        {
            if (Features.Enforcement.EnforcementAdmission.WasRefused(client)) return false;

            PKT_Chat pkt;
            try { pkt = Serializer.ConvertBytesToObject<PKT_Chat>(bytes); }
            catch { return true; }
            if (pkt == null || !pkt.IsCommand) return true;

            string msg      = (pkt.Message ?? "").Trim();
            bool   isLink   = msg.StartsWith(CmdLink,   StringComparison.OrdinalIgnoreCase);
            bool   isUnlink = msg.StartsWith(CmdUnlink, StringComparison.OrdinalIgnoreCase);
            if (!isLink && !isUnlink) return true;

            // Word-boundary match, so "/kmh linker" falls through to RWT.
            int cmdLen = isLink ? CmdLink.Length : CmdUnlink.Length;
            if (msg.Length > cmdLen && msg[cmdLen] != ' ') return true;

            try
            {
                if (isLink) HandleLink(client, msg);
                else        HandleUnlink(client);
            }
            catch (Exception ex)
            {
                ServerLog.Error("Link command handler threw", ex);
                try { PM_Chat.SendConsoleMessage(client, "[Colony Nexus] Link command failed unexpectedly."); }
                catch { }
            }
            return false; // handled
        }

        private static void HandleLink(ServerClient client, string raw)
        {
            string username = client?.GetData<UserFile>()?.Username;
            if (string.IsNullOrEmpty(username))
            {
                Reply(client, "You must be logged in to use /kmh link.");
                return;
            }

            // "status" reports the binding without issuing a code, since issuing one invalidates the last.
            string after = raw.Length > CmdLink.Length ? raw.Substring(CmdLink.Length).Trim() : "";
            if (after.Equals("confirm", StringComparison.OrdinalIgnoreCase))
            {
                DiscordBridge.ConfirmLink(username, out string reply);
                Reply(client, reply);
                return;
            }
            if (after.Equals("use", StringComparison.OrdinalIgnoreCase))
            {
                DiscordIdentity.Reoffer(client, username, out string offered);
                Reply(client, offered);
                return;
            }
            if (after.StartsWith("status", StringComparison.OrdinalIgnoreCase))
            {
                GlobalDiscordLink verified = LinkedAccountsStore.GlobalLinkFor(username);
                bool legacy = LinkedAccountsStore.TryGetLink(username, out string display) && !string.IsNullOrEmpty(display);
                if (verified != null && verified.IsAccepted)
                    Reply(client, verified.IsSuspended
                        ? $"Your verified Discord link here ({DiscordIdentity.Shown(verified.DiscordUsername, verified.Snowflake)}) is paused: Colony Nexus Global no longer confirms it for this server. Resume it with: /kmh link use"
                        : $"This server knows you as Discord {DiscordIdentity.Shown(verified.DiscordUsername, verified.Snowflake)}, verified by Colony Nexus Global.");
                else if (verified != null)
                    Reply(client, $"Your Colony Nexus Discord link is not used on this server ({verified.Consent}). Use it with: /kmh link use");
                if (legacy)
                    Reply(client, $"Linked on this server with a code: {display}" + (DiscordIdentity.LegacyAllowed ? "" : " (not used - this server no longer links with codes)"));
                if (verified == null && !legacy)
                {
                    Reply(client, "Your Colony Nexus account is not currently linked to Discord.");
                    Reply(client, DiscordIdentity.LegacyAllowed
                        ? "Connect Discord on the Account page, or run /kmh link for a code and use it on Discord with !kmh-link."
                        : "Connect Discord on the Account page; the server asks you once when you join.");
                }
                return;
            }
            if (!DiscordIdentity.LegacyAllowed)
            {
                Reply(client, LinkedAccountsHandler.LegacyOffNotice);
                return;
            }

            string code = DiscordLinkFlow.IssueCodeFor(username);
            int    mins = (int)DiscordLinkFlow.TimeToLive.TotalMinutes;
            Reply(client, $"Your link code: {code}");
            // Through the coordinator a DM names no server, so only this server's own channels can take the code.
            Reply(client, DiscordBridge.Config?.CoordinatorMode == true
                ? $"In Discord, post in one of this server's channels: !kmh-link {code}"
                : $"In Discord, DM the bot: !kmh-link {code}");
            Reply(client, $"Then type /kmh link confirm here. The code expires in {mins} minutes and can only be used once.");
            Reply(client, "(See your current link any time with: /kmh link status)");
        }

        private static void HandleUnlink(ServerClient client)
        {
            string username = client?.GetData<UserFile>()?.Username;
            if (string.IsNullOrEmpty(username))
            {
                Reply(client, "You must be logged in to use /kmh unlink.");
                return;
            }
            // Read before unlinking, because the announce below still needs the display name.
            bool legacy = LinkedAccountsStore.TryGetLink(username, out string previousDisplay);
            GlobalDiscordLink verified = LinkedAccountsStore.GlobalLinkFor(username);
            if (!legacy && verified?.IsAccepted != true)
            {
                Reply(client, "You don't currently have a Discord link.");
                return;
            }
            if (!legacy) previousDisplay = DiscordIdentity.ShowName(verified.DiscordUsername);
            bool saved = LinkedAccountsStore.Unlink(username);
            LinkedAccountsHandler.BroadcastSnapshot();
            DiscordBridge.AnnounceLink(username, previousDisplay, "unlink");
            ServerLog.Info($"Link: {username} unlinked their Discord (via /kmh unlink)");
            Reply(client, "Your Discord link has been removed." + (saved ? "" : LinkedAccountsStore.UnlinkNotSavedNote));
        }

        // who is DiscordLinkFlow.Describe: the unique @username and id, never a display name.
        internal static void TellAboutPendingLink(string username, string who)
        {
            foreach (ServerClient c in Network.ServerClients.Keys)
                if (c?.IsVerified == true && string.Equals(c.GetData<UserFile>()?.Username, username, StringComparison.OrdinalIgnoreCase))
                    Reply(c, PendingLinkPrompt(who));
        }

        internal static string PendingLinkPrompt(string who)
            => $"Discord {who} used your link code. Only if that is your own Discord account, type /kmh link confirm. If not, ignore it: nothing is linked until you confirm.";

        private static void Reply(ServerClient client, string text)
        {
            try { PM_Chat.SendConsoleMessage(client, $"[Colony Nexus] {text}"); }
            catch (Exception ex) { ServerLog.Error("Link Reply send failed", ex); }
        }
    }
}

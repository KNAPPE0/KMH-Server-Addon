using System.Threading.Tasks;
using KMHServerAddon.Diagnostics;

namespace KMHServerAddon.Features.Discord
{
    // A player's showcase and WTB board: one message each, edited in place rather than re-posted.
    internal static class DiscordBoardCommands
    {
        internal const int MaxTagline = 200;

        // A board moved to another channel is posted fresh there, since a message cannot be edited across channels.
        internal static async Task PostAsync(KmhDiscordMessage raw, string caller, DiscordBoard board, ulong channel, string text,
                                             string noun, string count)
        {
            DiscordUserState.GetBoard(caller, board, out ulong prevChannel, out ulong prevMessage, out _);
            if (prevChannel != 0 && prevChannel != channel) prevMessage = 0;

            ulong newId = await DiscordBridge.PostOrEditTextAsync(channel, prevMessage, text).ConfigureAwait(false);
            if (newId == 0)
            {
                await raw.Channel.SendMessageAsync($"Couldn't post {noun} - channel not found / bot lacks permission. See server log.")
                    .ConfigureAwait(false);
                return;
            }

            DiscordUserState.SetBoardRef(caller, board, channel, newId);
            ServerLog.Info($"Discord: {noun} updated for {caller} ({count})");
            await raw.Channel.SendMessageAsync($"{(prevMessage == 0 ? "Posted" : "Refreshed")} {noun} ({count}).").ConfigureAwait(false);
        }

        internal static async Task DeleteAsync(KmhDiscordMessage raw, string caller, DiscordBoard board, string noun)
        {
            DiscordUserState.GetBoard(caller, board, out ulong channel, out ulong message, out _);
            if (channel == 0 || message == 0)
            {
                await raw.Channel.SendMessageAsync($"You don't have an active {noun} to delete.").ConfigureAwait(false);
                return;
            }
            bool ok = await DiscordBridge.DeleteMessageAsync(channel, message).ConfigureAwait(false);
            DiscordUserState.ClearBoardRef(caller, board);
            ServerLog.Info($"Discord: {noun} deleted for {caller} (message {message})");
            await raw.Channel.SendMessageAsync(ok ? $"Removed your {noun}." : "Couldn't find the message to delete - state cleared regardless.")
                .ConfigureAwait(false);
        }

        // parts: <command> tagline <text...|clear>
        internal static async Task TaglineAsync(KmhDiscordMessage raw, string caller, DiscordBoard board, string[] parts, string command)
        {
            if (parts.Length < 3)
            {
                await raw.Channel.SendMessageAsync(
                    $"Usage: `{command} tagline <text>` or `{command} tagline clear` - one line shown in italics at the top.")
                    .ConfigureAwait(false);
                return;
            }
            string second = parts[2].ToLowerInvariant();
            bool clear = second == "clear" || second == "none" || second == "off";
            string text = clear ? "" : Util.KmhSafe.Cap(DiscordCommandUtil.JoinFrom(parts, 2).Trim(), MaxTagline);
            if (!clear && text.Length == 0)
            {
                await raw.Channel.SendMessageAsync("Tagline can't be empty.").ConfigureAwait(false);
                return;
            }
            DiscordUserState.SetBoardTagline(caller, board, text);
            await raw.Channel.SendMessageAsync($"Tagline {(clear ? "cleared" : "updated")}. Run `{command}` to refresh your post.")
                .ConfigureAwait(false);
        }
    }
}

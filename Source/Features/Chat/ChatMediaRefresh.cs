using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Discord;
using KMHServerAddon.Diagnostics;
using KMHServerAddon.SubProtocol;

namespace KMHServerAddon.Features.Chat
{
    internal static class ChatMediaRefresh
    {
        public static void Register()
        {
            KmhRouter.RegisterHandler(KmhProtocol.Kind.ChatMediaRefresh, OnRefresh);
        }

        private static void OnRefresh(ServerClient client, KmhEnvelope env)
        {
            string username = client?.GetData<UserFile>()?.Username;
            if (string.IsNullOrEmpty(username)) return;

            string reference = (env?.GetString("ref") ?? "").Trim();
            if (!ChatDiscordMedia.TryParseRef(reference, out ulong channelId, out ulong messageId, out ulong attachmentId))
            { Reply(client, reference, "", "that media reference is not valid"); return; }

            // This points the server's own bot at a channel, so the caller must already be able to see the message.
            string owningChannel = ChatStore.ChannelOfMediaRef(reference);
            if (string.IsNullOrEmpty(owningChannel) || !ChatHandler.CanUserAccess(username, owningChannel))
            {
                ServerLog.Verbose($"Chat media refresh: refused '{reference}' from {username} - no visible message carries it");
                Reply(client, reference, "", "that media reference is not valid");
                return;
            }

            Task<(string Url, string Reason)> answer = Resolve(username, reference, channelId, messageId, attachmentId, DateTime.UtcNow);
            if (answer == null) { Reply(client, reference, "", "too many media refreshes - wait a moment"); return; }
            _ = answer.ContinueWith(t =>
            {
                (string url, string reason) = t.Status == TaskStatus.RanToCompletion ? t.Result : ("", "could not reach Discord to refresh that media");
                Reply(client, reference, url, reason);
            }, TaskScheduler.Default);
        }

        // With no message cache each refresh is a Discord REST call, so answers are kept, shared and rationed.
        internal const int RefreshesPerMinute = 10, MaxRemembered = 512;
        internal static readonly TimeSpan RememberFor = TimeSpan.FromHours(1);
        private static readonly object _gate = new object();
        private static readonly Dictionary<string, (string Url, DateTime At)> _answers = new Dictionary<string, (string, DateTime)>(StringComparer.Ordinal);
        private static readonly Dictionary<string, Task<(string Url, string Reason)>> _inFlight = new Dictionary<string, Task<(string, string)>>(StringComparer.Ordinal);
        private static readonly Util.KmhRateWindow _perUser = new Util.KmhRateWindow();
        internal static Func<ulong, ulong, ulong, Task<string>> ReacquireForTest;

        // Null when the player is over the fresh-lookup rate; cached or in-flight answers are free.
        internal static Task<(string Url, string Reason)> Resolve(string username, string reference, ulong channelId, ulong messageId,
                                                                 ulong attachmentId, DateTime now)
        {
            lock (_gate)
            {
                if (_answers.TryGetValue(reference, out var known) && now - known.At < RememberFor
                    && !ChatDiscordMedia.IsExpired(known.Url, now))
                    return Task.FromResult((known.Url, ""));
                if (_inFlight.TryGetValue(reference, out var running)) return running;
                if (!_perUser.Allow(username, now.Ticks, RefreshesPerMinute, 60)) return null;
                Task<(string, string)> started = Task.Run(() => FetchAsync(reference, channelId, messageId, attachmentId));
                _inFlight[reference] = started;
                return started;
            }
        }

        private static async Task<(string Url, string Reason)> FetchAsync(string reference, ulong channelId, ulong messageId, ulong attachmentId)
        {
            try
            {
                string fresh = ReacquireForTest != null
                    ? await ReacquireForTest(channelId, messageId, attachmentId).ConfigureAwait(false)
                    : await ReacquireAsync(channelId, messageId, attachmentId).ConfigureAwait(false);
                // A final answer, so the client stops offering a retry that can never succeed.
                if (string.IsNullOrEmpty(fresh)) return ("", "the original Discord message is no longer available");

                // A refreshed link is not privileged, so it faces the same vetting as any other.
                string vetted = ChatImagePolicy.Vet(ChatConfig.Current, fresh, typedByPlayer: false, knownImage: true, out string why);
                if (string.IsNullOrEmpty(vetted)) return ("", $"refused: {why}");

                lock (_gate)
                {
                    if (_answers.Count >= MaxRemembered) _answers.Clear();
                    _answers[reference] = (vetted, DateTime.UtcNow);
                }
                ServerLog.Debug($"Chat media refresh: {reference} -> fresh url");
                return (vetted, "");
            }
            catch (Exception ex)
            {
                ServerLog.Warn($"Chat media refresh failed for {reference}: {ex.Message}");
                return ("", "could not reach Discord to refresh that media");
            }
            finally { lock (_gate) _inFlight.Remove(reference); }
        }

        internal static void ResetForTest() { lock (_gate) { _answers.Clear(); _inFlight.Clear(); _perUser.Clear(); } }

        internal static async Task<string> ReacquireAsync(ulong channelId, ulong messageId, ulong attachmentId)
        {
            IDiscordClient bot = Discord.DiscordBridge.Client;
            if (bot == null) return "";

            if (!(await bot.GetChannelAsync(channelId).ConfigureAwait(false) is IMessageChannel channel)) return "";
            IMessage msg = await channel.GetMessageAsync(messageId).ConfigureAwait(false);
            if (msg == null) return "";

            if (msg.Attachments != null)
                foreach (IAttachment a in msg.Attachments)
                {
                    if (a == null) continue;
                    // A single-attachment message can answer without an id, so a zero is not a failure.
                    if (attachmentId != 0 && a.Id != attachmentId) continue;
                    if (!string.IsNullOrEmpty(a.Url)) return a.Url;
                }

            // The proxy copy is preferred because it is the one Discord keeps re-signing.
            if (msg.Embeds != null)
                foreach (IEmbed e in msg.Embeds)
                {
                    string u = e.Image?.ProxyUrl ?? e.Image?.Url ?? e.Thumbnail?.ProxyUrl ?? e.Thumbnail?.Url;
                    if (!string.IsNullOrEmpty(u)) return u;
                }

            return "";
        }

        private static void Reply(ServerClient client, string reference, string url, string reason)
            => KmhRouter.SendTo(client, KmhProtocol.Kind.ChatMediaRefreshed,
                                new { @ref = reference, url, ok = !string.IsNullOrEmpty(url), reason });
    }
}

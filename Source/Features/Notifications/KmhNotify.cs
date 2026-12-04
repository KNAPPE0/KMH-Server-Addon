using System;
using System.Collections.Generic;
using KMHServerAddon.SubProtocol;

namespace KMHServerAddon.Features.Notifications
{
    // Not Player Mail (Features.Mail): this carries no value and is never player-to-player.
    internal static class KmhNotify
    {
        // Written down first, then delivered: queueing only on a failed send loses notices this path must keep.
        public static void ToUser(string username, string tone, string title, string body)
        {
            if (string.IsNullOrEmpty(username)) return;
            if (_gathering > 0)
            {
                NotificationStore.EnqueueUnsaved(username, tone, title, body);
                if (!_gathered.Exists(u => string.Equals(u, username, StringComparison.OrdinalIgnoreCase))) _gathered.Add(username);
                return;
            }
            NotificationStore.Enqueue(username, tone, title, body);
            NotificationHandler.DeliverQueuedTo(KmhRouter.ResolveClient(username));
        }

        [ThreadStatic] private static int _gathering;
        [ThreadStatic] private static List<string> _gathered;

        // Each notice rewrites the whole queue file, so a sweep settling many writes it once, then delivers.
        internal static Gather GatherOnThisThread()
        {
            _gathered ??= new List<string>();
            _gathering++;
            return new Gather();
        }

        internal readonly struct Gather : IDisposable
        {
            public void Dispose()
            {
                if (--_gathering > 0 || _gathered.Count == 0) return;
                var users = new List<string>(_gathered);
                _gathered.Clear();
                NotificationStore.SaveToDisk();
                foreach (string u in users) NotificationHandler.DeliverQueuedTo(KmhRouter.ResolveClient(u));
            }
        }

        // Unlike ToUser this never queues for the offline, so a player who must not miss it needs ToUser.
        public static void ToEveryoneOnline(string tone, string text)
        {
            foreach (ServerClient c in Network.ServerClients.Keys)
                if (c?.IsVerified == true) KmhRouter.Notify(c, string.IsNullOrEmpty(tone) ? "neutral" : tone, text);
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using KMHServerAddon.Diagnostics;
using KMHServerAddon.SubProtocol;
using Newtonsoft.Json;

namespace KMHServerAddon.Features.Media
{
    // Any video a player clicks - a file link, a Discord attachment or a YouTube page - fetched here, read for what it
    // really is, made into what that player's game decodes, and served from this server's cache.
    internal static class KmhVideoPrepare
    {
        private static readonly TimeSpan ResultLife = TimeSpan.FromHours(2);
        private static readonly TimeSpan JobLife = TimeSpan.FromMinutes(30);
        private static readonly TimeSpan DownloadBudget = TimeSpan.FromMinutes(10);
        internal const int MaxLinkLength = 2048;
        internal const int MaxWaitingJobs = 32;
        internal const int MaxJobsPerPlayer = 3;

        private sealed class Job
        {
            public readonly List<(ServerClient Client, string Link)> Waiting = new List<(ServerClient, string)>();
            public string Key = "", User = "", FetchUrl = "", Ref = "", Identity = "", VideoId = "", Profile = "";
            public int Height, MaxSeconds;
            public DateTime Started = DateTime.UtcNow, Finished;
            public bool Done, Running;
            public Answer Result;
            public string Stage = "";
            public int Percent = -1;
            public DateTime SentAt;
        }

        internal sealed class Answer
        {
            public string Video = "", Thumb = "", Ext = "mp4", Title = "", Reason = "";
            public double Seconds;
            public int Width, Height;
            public bool Audio;
        }

        private sealed class Saved
        {
            [JsonProperty("seconds")] public double Seconds;
            [JsonProperty("width")]   public int Width;
            [JsonProperty("height")]  public int Height;
            [JsonProperty("audio")]   public bool Audio;
            [JsonProperty("title")]   public string Title = "";
        }

        private static readonly object Gate = new object();
        private static readonly Dictionary<string, Job> Jobs = new Dictionary<string, Job>(StringComparer.Ordinal);
        private static readonly Queue<Job> Queue = new Queue<Job>();
        private static int _running;

        public static void Register() => KmhRouter.RegisterHandler(KmhProtocol.Kind.VideoPrepare, OnPrepare);

        // Advertised in the handshake: a client asks only a server that can answer.
        public static bool Available
        {
            get
            {
                MediaConfig cfg = MediaConfig.Current;
                return cfg.Video.ServerEnabled && cfg.Video.ConvertLinks && KmhVideoRelay.Running && KmhVideoTools.ConvertAvailable;
            }
        }

        public static bool YouTubeAvailable => Available && MediaConfig.Current.Watch.PagePlayback && KmhVideoHelper.Available;

        private static void OnPrepare(ServerClient client, KmhEnvelope env)
        {
            string username = client?.GetData<UserFile>()?.Username;
            if (string.IsNullOrEmpty(username)) return;

            MediaConfig cfg = MediaConfig.Current;
            string link = (env?.GetString("link") ?? "").Trim();
            string reference = (env?.GetString("ref") ?? "").Trim();
            string profile = KmhVideoConvert.Profile(env?.GetString("profile") ?? "");

            if (!Available) { Reply(client, link, null, "this server does not convert video right now"); return; }
            if (!KmhVideoConvert.CanMake(profile)) { Reply(client, link, null, "this server cannot make video your game plays"); return; }

            string videoId = KmhVideoHandler.VideoIdOf(link);
            string fetchUrl, identity;
            int maxSeconds;
            if (videoId.Length > 0)
            {
                if (!YouTubeAvailable) { Reply(client, link, null, "this server does not fetch YouTube videos"); return; }
                fetchUrl = KmhVideoHelper.CanonicalWatchUrl(videoId);
                identity = "yt:" + videoId;
                maxSeconds = cfg.Watch.MaxSeconds;
            }
            else
            {
                if (!SafeLink(link, out string why)) { Reply(client, link, null, why); return; }
                fetchUrl = link;
                identity = KmhVideoCache.IdentityOf(link);
                maxSeconds = cfg.Video.MaxSeconds;
            }
            int height = KmhVideoHandler.SnapHeight(env?.GetInt("height", 0) ?? 0, cfg.Watch.MaxHeight);

            string key = identity + "|" + profile + "|" + height;
            Answer answered = null;
            string refused = "";
            bool joined = false;
            var abandoned = new List<(ServerClient Client, string Link)>();
            lock (Gate)
            {
                Sweep();
                if (Jobs.TryGetValue(key, out Job existing))
                {
                    if (existing.Done) answered = existing.Result;
                    else if (existing.Running || DateTime.UtcNow - existing.Started < JobLife) { existing.Waiting.Add((client, link)); joined = true; }
                    else { abandoned.AddRange(existing.Waiting); existing.Waiting.Clear(); Jobs.Remove(key); }
                }
                if (answered == null && !joined)
                {
                    var job = new Job
                    {
                        Key = key, User = username, FetchUrl = fetchUrl, Ref = reference, Identity = identity,
                        VideoId = videoId, Profile = profile, Height = height, MaxSeconds = maxSeconds,
                    };
                    job.Waiting.Add((client, link));
                    TryQueueLocked(job, out refused);
                }
            }
            foreach ((ServerClient stranded, string theirs) in abandoned) Reply(stranded, theirs, null, "that video gave up - try again");
            if (answered != null) { Reply(client, link, answered, ""); return; }
            if (refused.Length > 0) { Reply(client, link, null, refused); return; }
            if (!joined) Pump();
        }

        // https only, no sign-in, nothing a link cannot hold; the fetch then applies the host and address rules per hop.
        internal static bool SafeLink(string link, out string why)
        {
            why = "";
            string raw = link ?? "";
            if (raw.Length == 0) { why = "no link"; return false; }
            if (raw.Length > MaxLinkLength) { why = "that link is far too long"; return false; }
            foreach (char c in raw)
                if (char.IsControl(c) || c == ' ' || c == '"' || c == '\'' || c == '`' || c == '\\' || c == '<' || c == '>')
                { why = "that link contains a character a link cannot hold"; return false; }
            if (!Uri.TryCreate(raw, UriKind.Absolute, out Uri u) || u == null) { why = "that is not a link"; return false; }
            if (u.Scheme != Uri.UriSchemeHttps) { why = "only https video links are fetched"; return false; }
            if (!string.IsNullOrEmpty(u.UserInfo)) { why = "a link carrying a sign-in is not fetched"; return false; }
            return true;
        }

        private static bool TryQueueLocked(Job job, out string refusal)
        {
            refusal = "";
            if (Queue.Count >= MaxWaitingJobs) { refusal = "too many videos are queued right now - try again shortly"; return false; }
            int mine = 0;
            foreach (Job j in Jobs.Values) if (!j.Done && string.Equals(j.User, job.User, StringComparison.Ordinal)) mine++;
            if (mine >= MaxJobsPerPlayer) { refusal = "your other videos are still loading - try again when they are ready"; return false; }
            Jobs[job.Key] = job;
            Queue.Enqueue(job);
            return true;
        }

        internal static string QueueForTest(string key, string user)
        {
            lock (Gate) return TryQueueLocked(new Job { Key = key, User = user }, out string why) ? "" : why;
        }

        internal static void ForgetForTest(string user)
        {
            lock (Gate)
            {
                foreach (string k in new List<string>(Jobs.Keys)) if (Jobs[k].User == user) Jobs.Remove(k);
                Job[] keep = Queue.ToArray();
                Queue.Clear();
                foreach (Job j in keep) if (j.User != user) Queue.Enqueue(j);
            }
        }

        private static void Pump()
        {
            int allowed = Math.Max(1, MediaConfig.Current.Video.MaxConcurrentFetches);
            while (true)
            {
                Job job = null;
                lock (Gate)
                {
                    if (_running >= allowed) return;
                    while (Queue.Count > 0)
                    {
                        Job candidate = Queue.Dequeue();
                        if (Jobs.TryGetValue(candidate.Key, out Job current) && ReferenceEquals(current, candidate)) { job = candidate; break; }
                    }
                    if (job == null) return;
                    job.Running = true;
                    _running++;
                }
                _ = Task.Run(async () =>
                {
                    try { await Work(job).ConfigureAwait(false); }
                    finally
                    {
                        lock (Gate) _running--;
                        Pump();
                    }
                });
            }
        }

        private static async Task Work(Job job)
        {
            Answer answer = null;
            string reason = "";
            string tag = KmhVideoCache.Hash(job.Identity);
            try
            {
                MediaConfig cfg = MediaConfig.Current;
                KmhVideoCache.EnsureFolder();
                string file = KmhVideoCache.PathForMedia(job.Identity, job.Profile, job.Height);
                answer = Cached(file);
                if (answer == null)
                {
                    string title = "";
                    string source = KmhVideoCache.SourcePathFor(job.Identity, job.Profile, job.Height) + (job.VideoId.Length > 0 ? ".mp4" : "");
                    try
                    {
                        Progress(job, "fetching", -1);
                        if (job.VideoId.Length > 0) reason = FetchYouTube(job, source, out title);
                        else reason = await FetchLink(job, source, cfg).ConfigureAwait(false);
                        if (job.VideoId.Length == 0) title = TitleFromLink(job.FetchUrl);

                        if (reason.Length == 0)
                        {
                            Progress(job, "converting", 0);
                            KmhVideoProbe.Facts facts = KmhVideoProbe.Read(source);
                            KmhVideoConvert.Outcome made = KmhVideoConvert.Make(facts, source, file, job.Profile, job.Height,
                                                                                job.MaxSeconds, pc => Progress(job, "converting", pc));
                            if (made.Error.Length > 0) reason = made.Error;
                            else
                            {
                                KmhVideoConvert.Thumbnail(file, KmhVideoCache.ThumbOf(file), made.Made.Seconds);
                                var saved = new Saved { Seconds = made.Made.Seconds, Width = made.Made.Width, Height = made.Made.Height,
                                                        Audio = made.Made.HasAudio, Title = title };
                                try { File.WriteAllText(KmhVideoCache.FactsOf(file), JsonConvert.SerializeObject(saved)); } catch { }
                                answer = Cached(file);
                                if (answer == null) reason = "the video server could not read back what it made";
                                KmhVideoCache.Sweep();
                            }
                        }
                    }
                    finally
                    {
                        TryDelete(source);
                        TryDelete(source + ".part");
                    }
                }

                if (answer != null)
                {
                    KmhVideoCache.Touch(file);
                    answer.Video = KmhVideoRelay.Publish(file, answer.Ext == "mp4" ? "video/mp4" : "video/webm");
                    string thumb = KmhVideoCache.ThumbOf(file);
                    answer.Thumb = File.Exists(thumb) ? KmhVideoRelay.Publish(thumb, "image/jpeg") : "";
                    if (answer.Video.Length == 0) { answer = null; reason = "the video server could not publish that file"; }
                    else ServerLog.Info($"Video server: serving {tag} ({job.Profile}, {job.Height}p) to {job.User}.");
                }
            }
            catch (Exception ex)
            {
                ServerLog.Warn($"Video server: preparing {tag} threw - {ex.Message}");
                answer = null;
                reason = "the video server hit an error";
            }
            if (answer == null && reason.Length == 0) reason = "nothing playable was found";
            if (reason.Length > 0) ServerLog.Info($"Video server: {tag} for {job.User} not played - {reason}");
            Finish(job, answer, reason);
        }

        private static Answer Cached(string file)
        {
            if (!KmhVideoCache.Has(file)) return null;
            Saved s = null;
            try { s = JsonConvert.DeserializeObject<Saved>(File.ReadAllText(KmhVideoCache.FactsOf(file))); } catch { }
            if (s == null) return null;
            return new Answer
            {
                Ext = Path.GetExtension(file).TrimStart('.'), Seconds = s.Seconds, Width = s.Width, Height = s.Height,
                Audio = s.Audio, Title = s.Title ?? "",
            };
        }

        private static string FetchYouTube(Job job, string source, out string title)
        {
            KmhVideoHelper.Facts facts = KmhVideoHelper.Probe(job.FetchUrl);
            title = facts.Title;
            if (facts.Error.Length > 0) return facts.Error;
            if (facts.Seconds <= 0) return "that looks like a live stream - it has no length to fetch";
            if (job.MaxSeconds > 0 && facts.Seconds > job.MaxSeconds)
                // m:ss, as the converter says it: whole minutes read a 45 s limit as "0 min".
                return $"too long to play here - {KmhVideoConvert.Clock(facts.Seconds)}, and this server's limit is {KmhVideoConvert.Clock(job.MaxSeconds)}";
            ServerLog.Info($"Video server: fetching {job.VideoId} at {job.Height}p for {job.User}.");
            string got = KmhVideoHelper.Fetch(job.FetchUrl, job.Height, source, out string error);
            return got.Length == 0 ? (error.Length > 0 ? error : "nothing playable was found") : "";
        }

        // A signed Discord link lives a day; one that has died is re-signed through the bot once, if the player can see it.
        private static async Task<string> FetchLink(Job job, string source, MediaConfig cfg)
        {
            long max = (long)cfg.Video.MaxSourceMegabytes * 1024 * 1024;
            string part = source + ".part";
            string url = job.FetchUrl;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                KmhMediaFetch.FileResult got = await KmhMediaFetch.GetToFileAsync(url, cfg, part, max, DownloadBudget,
                    (read, total) => { if (total > 0) Progress(job, "fetching", (int)(read * 100 / total)); }, CancellationToken.None).ConfigureAwait(false);
                if (got.Ok)
                {
                    TryDelete(source);
                    File.Move(part, source);
                    return "";
                }
                TryDelete(part);
                if (attempt == 0 && (got.Status == 403 || got.Status == 404) && IsDiscord(url) && job.Ref.Length > 0)
                {
                    string fresh = await Refreshed(job).ConfigureAwait(false);
                    if (SameAttachment(fresh, job.Identity)) { url = fresh; continue; }
                    if (fresh.Length > 0)
                    {
                        ServerLog.Warn($"Video server: {job.User} asked for {KmhVideoCache.Hash(job.Identity)} with a reference to a different attachment; refused.");
                        return "that Discord attachment could not be renewed";
                    }
                    return "that Discord attachment has expired and could not be renewed";
                }
                ServerLog.Info($"Video server: fetching {KmhVideoCache.Hash(job.Identity)} failed - {got.Error}");
                return got.Status == 403 || got.Status == 404 ? "that video is no longer there" : Category(got.Error);
            }
            return "that video is no longer there";
        }

        private static async Task<string> Refreshed(Job job)
        {
            if (!Chat.ChatDiscordMedia.TryParseRef(job.Ref, out ulong channelId, out ulong messageId, out ulong attachmentId)) return "";
            string owning = Chat.ChatStore.ChannelOfMediaRef(job.Ref);
            if (string.IsNullOrEmpty(owning) || !Chat.ChatHandler.CanUserAccess(job.User, owning)) return "";
            Task<(string Url, string Reason)> answer = Chat.ChatMediaRefresh.Resolve(job.User, job.Ref, channelId, messageId, attachmentId, DateTime.UtcNow);
            if (answer == null) return "";
            try { (string url, _) = await answer.ConfigureAwait(false); return url ?? ""; }
            catch { return ""; }
        }

        // The re-signed reference may only stand in for the attachment the link itself names; the result is cached under it.
        internal static bool SameAttachment(string fresh, string identity)
            => !string.IsNullOrEmpty(fresh) && IsDiscord(fresh)
               && string.Equals(KmhVideoCache.IdentityOf(fresh), identity ?? "", StringComparison.Ordinal);

        internal static bool IsDiscord(string url)
        {
            if (!Uri.TryCreate(url ?? "", UriKind.Absolute, out Uri u) || u == null) return false;
            string host = u.Host.ToLowerInvariant();
            return host == "cdn.discordapp.com" || host == "media.discordapp.net";
        }

        // Fetch messages can carry addresses and paths; a player gets which kind of failure it was.
        internal static string Category(string error)
        {
            string e = error ?? "";
            if (e.StartsWith("refused", StringComparison.Ordinal) || e.StartsWith("redirect refused", StringComparison.Ordinal)
                || e.StartsWith("destination refused", StringComparison.Ordinal))
                return "this server does not fetch from that site";
            if (e.Contains("MB limit")) return e;
            if (e.Contains("web page")) return e;
            if (e.Contains("stalled") || e.Contains("timed out")) return "the download from that site stalled - try again";
            return "this server could not download that video";
        }

        internal static string TitleFromLink(string link)
        {
            try
            {
                string name = Uri.UnescapeDataString(Path.GetFileName(new Uri(link).AbsolutePath) ?? "");
                return KmhVideoHelper.TitleOf(name);
            }
            catch { return ""; }
        }

        private static void Progress(Job job, string stage, int percent)
        {
            var tell = new List<(ServerClient Client, string Link)>();
            lock (Gate)
            {
                DateTime now = DateTime.UtcNow;
                bool changed = stage != job.Stage;
                if (!changed && (now - job.SentAt < TimeSpan.FromSeconds(1) || percent == job.Percent)) return;
                job.Stage = stage; job.Percent = percent; job.SentAt = now;
                tell.AddRange(job.Waiting);
            }
            foreach ((ServerClient c, string link) in tell)
            {
                try { KmhRouter.SendTo(c, KmhProtocol.Kind.VideoProgress, new { link, stage, percent }); }
                catch { }
            }
        }

        private static void Finish(Job job, Answer answer, string reason)
        {
            var tell = new List<(ServerClient Client, string Link)>();
            lock (Gate)
            {
                job.Running = false;
                tell.AddRange(job.Waiting);
                job.Waiting.Clear();
                if (Jobs.TryGetValue(job.Key, out Job current) && ReferenceEquals(current, job))
                {
                    if (answer == null) Jobs.Remove(job.Key);
                    else { job.Result = answer; job.Finished = DateTime.UtcNow; job.Done = true; }
                }
            }
            foreach ((ServerClient waiter, string theirs) in tell) Reply(waiter, theirs, answer, reason);
        }

        private static void Sweep()
        {
            DateTime cutoff = DateTime.UtcNow - ResultLife;
            foreach (string key in new List<string>(Jobs.Keys))
                if (Jobs[key].Done && Jobs[key].Finished < cutoff) Jobs.Remove(key);
        }

        private static void Reply(ServerClient client, string link, Answer a, string reason)
        {
            try
            {
                KmhRouter.SendTo(client, KmhProtocol.Kind.VideoPrepared, new
                {
                    link,
                    port    = KmhVideoRelay.Port,
                    video   = a?.Video ?? "",
                    thumb   = a?.Thumb ?? "",
                    ext     = a?.Ext ?? "",
                    seconds = a?.Seconds ?? 0,
                    ms      = (long)Math.Round((a?.Seconds ?? 0) * 1000),
                    width   = a?.Width ?? 0,
                    height  = a?.Height ?? 0,
                    audio   = a?.Audio ?? false,
                    title   = a?.Title ?? "",
                    reason  = a == null ? (reason.Length > 0 ? reason : "nothing playable was found") : "",
                });
            }
            catch (Exception ex) { ServerLog.Verbose($"Video server: could not answer a waiting player - {ex.Message}"); }
        }

        private static void TryDelete(string file) { try { if (File.Exists(file)) File.Delete(file); } catch { } }
    }
}

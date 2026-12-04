using System;
using System.Collections.Generic;
using KMH.Sdk.Server;
using KMH.Sdk.Server.Apis;
using KMH.Sdk.Server.Events;
using KMH.Sdk.Server.Hooks;
using KMHServerAddon.Diagnostics;
using KMHServerAddon.SubProtocol;

namespace KMHServerAddon.Extensibility
{
    // One instance per extension rather than a singleton, so the storage scope and log prefix stay extension-specific.
    internal sealed class KmhServerHost : IKmhServerHost
    {
        private readonly string _extensionName;

        public KmhServerHost(string extensionName)
        {
            _extensionName  = extensionName;
            Log             = new ServerLogAdapter(extensionName);
            Treasury        = new TreasuryApiImpl();
            Marketplace     = new MarketplaceApiImpl();
            Quests          = new QuestApiImpl();
            Guilds          = new GuildApiImpl();
            LinkedAccounts  = new LinkedAccountsApiImpl();
            PlayerStats     = new PlayerStatsApiImpl();
            ItemLabels      = new ItemLabelsApiImpl();
            Reputation      = new ReputationApiImpl();
            Sites           = new SitesApiImpl();
            Auctions        = new AuctionApiImpl();
            World           = new WorldApiImpl();
            Events          = new HostEvents(this);
            Hooks           = new HostHooks(this);
        }

        // Held until Register returns, so an extension whose Register throws leaves no hook, handler or command behind.
        private readonly object _pendingLock = new object();
        private List<Action> _pending = new List<Action>();
        // Live at once, so taken back instead of held: what Register subscribed is undone if it throws.
        private List<Action> _unsubscribe = new List<Action>();
        private bool _abandoned;

        private void Defer(Action register)
        {
            lock (_pendingLock)
            {
                if (_abandoned) return;
                if (_pending != null) { _pending.Add(register); return; }
            }
            register();
        }

        private void Subscribe(Action add, Action remove)
        {
            lock (_pendingLock)
            {
                if (_abandoned) return;
                add();
                _unsubscribe?.Add(remove);
            }
        }

        internal void CommitRegistrations()
        {
            List<Action> pending;
            lock (_pendingLock) { pending = _pending; _pending = null; _unsubscribe = null; }
            foreach (Action a in pending ?? new List<Action>()) a();
        }

        // Register threw: its event subscriptions are removed, and the host it kept can subscribe no more.
        internal void AbandonRegistrations()
        {
            List<Action> undo;
            lock (_pendingLock) { _abandoned = true; undo = _unsubscribe; _unsubscribe = null; _pending?.Clear(); }
            for (int i = (undo?.Count ?? 0) - 1; i >= 0; i--) undo[i]();
        }

        public string KmhVersion  => typeof(Main_).Assembly.GetName().Version?.ToString() ?? "0.0.0";
        public string SdkVersion  => typeof(IKmhServerHost).Assembly.GetName().Version?.ToString() ?? "0.0.0";
        public string KmhHarmonyId => Constants.HarmonyId;

        public ITreasuryApi       Treasury        { get; }
        public IMarketplaceApi    Marketplace     { get; }
        public IQuestApi          Quests          { get; }
        public IGuildApi          Guilds          { get; }
        public ILinkedAccountsApi LinkedAccounts  { get; }
        public IPlayerStatsApi    PlayerStats     { get; }
        public IItemLabelsApi     ItemLabels      { get; }
        public IReputationApi     Reputation      { get; }
        public ISitesApi          Sites           { get; }
        public IAuctionApi        Auctions        { get; }
        public IWorldApi          World           { get; }
        public IServerLog         Log             { get; }
        public IKmhEvents         Events          { get; }
        public IKmhHooks          Hooks           { get; }

        public IExtensionStorage StorageFor(string extensionName)
            => new ExtensionStorageImpl(string.IsNullOrEmpty(extensionName) ? _extensionName : extensionName);

        // Core handlers all live under this prefix, so an extension claiming one could hijack treasury or market traffic.
        private const string ReservedKindPrefix = "kmh.";

        public void RegisterHandler(string kind, Action<IKmhClient, IKmhEnvelope> handler) => Defer(() => RegisterHandlerNow(kind, handler));

        private void RegisterHandlerNow(string kind, Action<IKmhClient, IKmhEnvelope> handler)
        {
            if (string.IsNullOrEmpty(kind) || handler == null) return;

            if (kind.StartsWith(ReservedKindPrefix, StringComparison.OrdinalIgnoreCase))
            {
                ServerLog.Warn(
                    $"[ext:{_extensionName}] refused to register reserved kind '{kind}'. " +
                    $"The '{ReservedKindPrefix}' namespace belongs to Colony Nexus core - namespace your own " +
                    $"kinds under your extension name (e.g. '{SafePrefix()}.{kind}').");
                return;
            }

            // First writer wins, and the collision is logged so neither extension silently shadows the other.
            if (KmhRouter.IsRegistered(kind))
            {
                ServerLog.Warn(
                    $"[ext:{_extensionName}] refused to register kind '{kind}' - already claimed by " +
                    $"Colony Nexus or another extension. Pick a kind unique to your extension.");
                return;
            }

            KmhRouter.RegisterHandler(kind, (rwtClient, rwtEnvelope) =>
            {
                try
                {
                    handler(new KmhClientAdapter(rwtClient), new KmhEnvelopeAdapter(rwtEnvelope));
                }
                catch (Exception ex)
                {
                    ServerLog.Error($"[ext:{_extensionName}] handler for '{kind}' threw", ex);
                }
            });
        }

        private string SafePrefix()
        {
            string s = (_extensionName ?? "ext").ToLowerInvariant();
            char[] buf = new char[s.Length];
            for (int i = 0; i < s.Length; i++)
                buf[i] = char.IsLetterOrDigit(s[i]) ? s[i] : '_';
            return new string(buf);
        }

        public bool Send(IKmhClient client, string kind, object data)
        {
            if (!(client is KmhClientAdapter adapter) || adapter.Underlying == null) return false;
            return KmhRouter.SendTo(adapter.Underlying, kind, data);
        }

        public bool SendToUsername(string username, string kind, object data)
            => KmhRouter.SendToUsername(username, kind, data);

        public void RegisterDiscordCommand(string command, Action<IKmhDiscordCommand> handler)
        {
            if (string.IsNullOrWhiteSpace(command) || handler == null) return;
            Defer(() =>
            {
                // Said out loud, or an extension author has no way to tell an inert command from a broken one.
                if (!Features.Discord.DiscordBridge.IsEnabled)
                    ServerLog.Info($"[ext:{_extensionName}] Discord command '{command}' registered, but the Discord bridge is not configured on this server - it will be inert until Discord is enabled.");
                Features.Discord.DiscordExtensionCommands.Register(_extensionName, command, handler);
            });
        }

        // Every verified client, encoded once.
        public void Broadcast(string kind, object data)
        {
            try { KmhRouter.BroadcastToVerified(kind, _ => data); }
            catch (Exception ex) { ServerLog.Verbose($"[ext:{_extensionName}] broadcast send failed: {ex.Message}"); }
        }

        private sealed class HostHooks : IKmhHooks
        {
            private readonly KmhServerHost _h;
            public HostHooks(KmhServerHost h) => _h = h;
            public void OnMarketplaceListing(Func<KmhMarketplaceListingContext, KmhHookVerdict> hook)       => _h.Defer(() => KmhHooks.Instance.OnMarketplaceListing(hook));
            public void OnMarketplaceVisibility(Func<KmhMarketplaceVisibilityContext, KmhHookVerdict> hook) => _h.Defer(() => KmhHooks.Instance.OnMarketplaceVisibility(hook));
            public void OnAuctionListing(Func<KmhAuctionListingContext, KmhHookVerdict> hook)               => _h.Defer(() => KmhHooks.Instance.OnAuctionListing(hook));
            public void OnWant(Func<KmhWantContext, KmhHookVerdict> hook)                                   => _h.Defer(() => KmhHooks.Instance.OnWant(hook));
            public void OnQuestPost(Func<KmhQuestPostContext, KmhHookVerdict> hook)                         => _h.Defer(() => KmhHooks.Instance.OnQuestPost(hook));
            public void OnTreasuryWithdraw(Func<KmhTreasuryWithdrawContext, KmhHookVerdict> hook)           => _h.Defer(() => KmhHooks.Instance.OnTreasuryWithdraw(hook));
        }

        private sealed class HostEvents : IKmhEvents
        {
            private readonly KmhServerHost _h;
            private static KmhEventBus B => KmhEventBus.Instance;
            public HostEvents(KmhServerHost h) => _h = h;
            public event Action<PlayerJoinedEvent>         PlayerJoined         { add => _h.Subscribe(() => B.PlayerJoined += value, () => B.PlayerJoined -= value);                 remove => B.PlayerJoined -= value; }
            public event Action<PlayerLeftEvent>           PlayerLeft           { add => _h.Subscribe(() => B.PlayerLeft += value, () => B.PlayerLeft -= value);                     remove => B.PlayerLeft -= value; }
            public event Action<PlayerLinkedEvent>         PlayerLinked         { add => _h.Subscribe(() => B.PlayerLinked += value, () => B.PlayerLinked -= value);                 remove => B.PlayerLinked -= value; }
            public event Action<PlayerUnlinkedEvent>       PlayerUnlinked       { add => _h.Subscribe(() => B.PlayerUnlinked += value, () => B.PlayerUnlinked -= value);             remove => B.PlayerUnlinked -= value; }
            public event Action<MarketplacePostEvent>      MarketplacePost      { add => _h.Subscribe(() => B.MarketplacePost += value, () => B.MarketplacePost -= value);           remove => B.MarketplacePost -= value; }
            public event Action<MarketplaceBuyEvent>       MarketplaceBuy       { add => _h.Subscribe(() => B.MarketplaceBuy += value, () => B.MarketplaceBuy -= value);             remove => B.MarketplaceBuy -= value; }
            public event Action<MarketplaceCancelEvent>    MarketplaceCancel    { add => _h.Subscribe(() => B.MarketplaceCancel += value, () => B.MarketplaceCancel -= value);       remove => B.MarketplaceCancel -= value; }
            public event Action<QuestPostedEvent>          QuestPosted          { add => _h.Subscribe(() => B.QuestPosted += value, () => B.QuestPosted -= value);                   remove => B.QuestPosted -= value; }
            public event Action<QuestClaimedEvent>         QuestClaimed         { add => _h.Subscribe(() => B.QuestClaimed += value, () => B.QuestClaimed -= value);                 remove => B.QuestClaimed -= value; }
            public event Action<QuestSubmittedEvent>       QuestSubmitted       { add => _h.Subscribe(() => B.QuestSubmitted += value, () => B.QuestSubmitted -= value);             remove => B.QuestSubmitted -= value; }
            public event Action<QuestApprovedEvent>        QuestApproved        { add => _h.Subscribe(() => B.QuestApproved += value, () => B.QuestApproved -= value);               remove => B.QuestApproved -= value; }
            public event Action<QuestCancelledEvent>       QuestCancelled       { add => _h.Subscribe(() => B.QuestCancelled += value, () => B.QuestCancelled -= value);             remove => B.QuestCancelled -= value; }
            public event Action<TreasuryChangedEvent>      TreasuryChanged      { add => _h.Subscribe(() => B.TreasuryChanged += value, () => B.TreasuryChanged -= value);           remove => B.TreasuryChanged -= value; }
            public event Action<GuildChangedEvent>         GuildChanged         { add => _h.Subscribe(() => B.GuildChanged += value, () => B.GuildChanged -= value);                 remove => B.GuildChanged -= value; }
            public event Action<ReputationChangedEvent>    ReputationChanged    { add => _h.Subscribe(() => B.ReputationChanged += value, () => B.ReputationChanged -= value);       remove => B.ReputationChanged -= value; }
            public event Action<SiteChangedEvent>          SiteChanged          { add => _h.Subscribe(() => B.SiteChanged += value, () => B.SiteChanged -= value);                   remove => B.SiteChanged -= value; }
            public event Action<AuctionPostedEvent>        AuctionPosted        { add => _h.Subscribe(() => B.AuctionPosted += value, () => B.AuctionPosted -= value);               remove => B.AuctionPosted -= value; }
            public event Action<AuctionBidEvent>           AuctionBid           { add => _h.Subscribe(() => B.AuctionBid += value, () => B.AuctionBid -= value);                     remove => B.AuctionBid -= value; }
            public event Action<AuctionSettledEvent>       AuctionSettled       { add => _h.Subscribe(() => B.AuctionSettled += value, () => B.AuctionSettled -= value);             remove => B.AuctionSettled -= value; }
            public event Action<WorldEventFiredEvent>      WorldEventFired      { add => _h.Subscribe(() => B.WorldEventFired += value, () => B.WorldEventFired -= value);           remove => B.WorldEventFired -= value; }
            public event Action<WorldEventEndedEvent>      WorldEventEnded      { add => _h.Subscribe(() => B.WorldEventEnded += value, () => B.WorldEventEnded -= value);           remove => B.WorldEventEnded -= value; }
            public event Action<GlobalQuestCreatedEvent>   GlobalQuestCreated   { add => _h.Subscribe(() => B.GlobalQuestCreated += value, () => B.GlobalQuestCreated -= value);     remove => B.GlobalQuestCreated -= value; }
            public event Action<GlobalQuestCompletedEvent> GlobalQuestCompleted { add => _h.Subscribe(() => B.GlobalQuestCompleted += value, () => B.GlobalQuestCompleted -= value); remove => B.GlobalQuestCompleted -= value; }
            public event Action<GlobalQuestExpiredEvent>   GlobalQuestExpired   { add => _h.Subscribe(() => B.GlobalQuestExpired += value, () => B.GlobalQuestExpired -= value);     remove => B.GlobalQuestExpired -= value; }
            public event Action<BackupCreatedEvent>        BackupCreated        { add => _h.Subscribe(() => B.BackupCreated += value, () => B.BackupCreated -= value);               remove => B.BackupCreated -= value; }
            public event Action<RestoreAppliedEvent>       RestoreApplied       { add => _h.Subscribe(() => B.RestoreApplied += value, () => B.RestoreApplied -= value);             remove => B.RestoreApplied -= value; }
            public event Action<SnapshotCreatedEvent>      SnapshotCreated      { add => _h.Subscribe(() => B.SnapshotCreated += value, () => B.SnapshotCreated -= value);           remove => B.SnapshotCreated -= value; }
            public event Action<SeasonRolledEvent>         SeasonRolled         { add => _h.Subscribe(() => B.SeasonRolled += value, () => B.SeasonRolled -= value);                 remove => B.SeasonRolled -= value; }
            public event Action<ChatMessagePostedEvent>    ChatMessagePosted    { add => _h.Subscribe(() => B.ChatMessagePosted += value, () => B.ChatMessagePosted -= value);       remove => B.ChatMessagePosted -= value; }
            public event Action<MailSentEvent>             MailSent             { add => _h.Subscribe(() => B.MailSent += value, () => B.MailSent -= value);                         remove => B.MailSent -= value; }
        }

        private sealed class ServerLogAdapter : IServerLog
        {
            private readonly string _prefix;
            public ServerLogAdapter(string extensionName) => _prefix = $"[ext:{extensionName}]";
            public void Info(string m)                                => ServerLog.Info   ($"{_prefix} {m}");
            public void Verbose(string m)                             => ServerLog.Verbose($"{_prefix} {m}");
            public void Warn(string m)                                => ServerLog.Warn   ($"{_prefix} {m}");
            public void Error(string m)                               => ServerLog.Error  ($"{_prefix} {m}");
            public void Error(string m, Exception ex)                 => ServerLog.Error  ($"{_prefix} {m}", ex);
        }

        internal sealed class KmhClientAdapter : IKmhClient
        {
            internal readonly TCPNetwork.ServerClient Underlying;
            public KmhClientAdapter(TCPNetwork.ServerClient c)
            {
                Underlying = c;
                Username   = c?.GetData<UserFile>()?.Username ?? "";
                Ip         = c?.IP ?? "";
                IsVerified = c?.IsVerified ?? false;
            }
            public string Username   { get; }
            public string Ip         { get; }
            public bool   IsVerified { get; }
        }

        internal sealed class KmhEnvelopeAdapter : IKmhEnvelope
        {
            private readonly KmhEnvelope _env;
            public KmhEnvelopeAdapter(KmhEnvelope env) => _env = env;
            public string Kind                                       => _env?.Kind ?? "";
            public int    Version                                    => _env?.Version ?? 0;
            public int    GetInt(string key, int defaultValue = 0)   => _env?.GetInt   (key, defaultValue) ?? defaultValue;
            public string GetString(string key, string defaultValue = null) => _env?.GetString(key, defaultValue) ?? defaultValue;
            public bool   GetBool(string key, bool defaultValue = false)    => _env?.GetBool  (key, defaultValue) ?? defaultValue;
            public T      DataAs<T>() where T : class                => _env?.DataAs<T>();
        }
    }
}

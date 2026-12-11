# KMH Server Addon - Extensions SDK

A stable public API for writing server-side extensions that plug into
KMH without modifying its source. Extensions get a clean facade over
treasury, marketplace, quests, guilds, linked accounts, player stats,
item labels, lifecycle events, custom wire kinds, and per-extension
persistent storage - and **never** see RWT types directly, so RWT
release upgrades don't break your code.


## Why this exists

If you're maintaining a downstream patch (custom launcher, server
tooling, in-house marketplace UI, Discord integration that wraps KMH
data, etc.), you've probably hit the cycle:
1. New RWT release drops
2. RWT internals shift (renamed types, restructured packets,
   `UserFile` moves to `GetData<UserFile>()`, etc.)
3. Every downstream mod has to chase the change

The SDK absorbs that for you. When KMH ships a new release that
rebases against a new RWT version, the SDK contract stays. Your
extension keeps working - usually with no recompile, definitely
with no source changes.

You also get isolation: a misbehaving extension can't take KMH down,
and extensions can't reach into each other's state.


## At a glance

```csharp
public sealed class MyExtension : IKmhServerExtension
{
    public string Name    => "My Extension";
    public string Version => "1.0.0";

    public void Register(IKmhServerHost host)
    {
        // Subscribe to events (observe what happened)
        host.Events.MarketplaceBuy += e =>
            host.Log.Info($"{e.BuyerUsername} bought x{e.QtyBought} {e.ItemDefName}");

        // Enforce rules with veto hooks (decide what's allowed)
        host.Hooks.OnMarketplaceListing(ctx =>
            ctx.ItemDefName.Contains("Gun_") ? KmhHookVerdict.Deny("No weapons here.") : KmhHookVerdict.Allow);

        // Read live state
        long bal = host.Treasury.GetSilver("alice");

        // Mutate via stable API - from an event, because value moves are refused while Register runs
        host.Events.PlayerJoined += e =>
            host.Treasury.DepositSilver(e.Username, 50, note: "welcome bonus");

        // Register your own wire kinds
        host.RegisterHandler("myname.auction.bid", (client, env) =>
        {
            int amount = env.GetInt("amount");
            host.Log.Info($"{client.Username} bid {amount}");
        });

        // Persist per-extension state
        var storage = host.StorageFor(Name);
        storage.Save("state.json", new { lastSeen = DateTime.UtcNow });
    }

    public void Shutdown() { }
}
```


## Architecture

```
        ┌──────────────────────────────┐
        │   Your extension DLL         │
        │   (referencing only          │
        │    KMH.Sdk.Server.dll)       │
        └──────────────┬───────────────┘
                       │ stable interfaces
                       ▼
        ┌──────────────────────────────┐
        │   KMH.Sdk.Server             │
        │   • IKmhServerExtension      │
        │   • IKmhServerHost           │
        │   • ITreasuryApi, IQuestApi, │
        │     IMarketplaceApi, ...     │
        │   • Records, Events          │
        └──────────────┬───────────────┘
                       │ implementations
                       ▼
        ┌──────────────────────────────┐
        │   KMHServerAddon (internal)  │
        │   • TreasuryStore            │
        │   • MarketplaceStore         │
        │   • Harmony patches          │
        │   • RWT type plumbing        │
        └──────────────┬───────────────┘
                       │ RWT-side API
                       ▼
        ┌──────────────────────────────┐
        │   RimWorld Together server   │
        └──────────────────────────────┘
```

Your extension only ever touches the top two boxes. Everything below
is implementation detail that can change between KMH releases.


## Quick start

### 1. Set up the project

Easiest path - copy the example template:

```
cp -r KMH-Server-Addon/Templates/ServerExtension/ ./my-extension
cd my-extension
```

The example `WelcomeBonus.csproj` references `KMH.Sdk.Server.dll` at
`..\..\Deploy\KMH.Sdk.Server.dll`. Adjust the HintPath to wherever
your local copy of the SDK DLL lives.

```xml
<Reference Include="KMH.Sdk.Server">
  <HintPath>path\to\Deploy\KMH.Sdk.Server.dll</HintPath>
  <Private>False</Private>
</Reference>
```

`Private=False` so your output doesn't redistribute the SDK - the
addon already ships it.

### 2. Implement the entry point

```csharp
using KMH.Sdk.Server;
using KMH.Sdk.Server.Apis;

public sealed class MyExtension : IKmhServerExtension
{
    public string Name    => "My Extension";
    public string Version => "1.0.0";

    public void Register(IKmhServerHost host)
    {
        // wire your handlers / event subscriptions / state load
    }

    public void Shutdown()
    {
        // optional: flush buffers, close async clients, etc.
    }
}
```

### 3. Build + deploy

```
dotnet build -c Debug
cp bin/Debug/net8.0/MyExtension.dll <server-folder>/kmh-extensions/
```

Extensions target net8.0 or later. Restart `KMHServerAddon.exe`. You'll see in the log:

```
[KMH-Addon] Extensions: loaded 'My Extension' v1.0.0 (SDK contract 1, from MyExtension.dll)
```

The `WelcomeBonus` template gives each player 100 silver on their first join and
remembers who it welcomed in `KMH-Data/extensions/Welcome_Bonus/welcomed_users.json`;
a join then logs `[ext:Welcome Bonus] Welcomed <name> with 100 silver.` Its
`ServerExtension-Rules` sibling shows hooks, events and storage together.


## SDK reference

### `IKmhServerExtension`

Implement this. The loader requires:
- A parameterless public constructor
- `Name` (display string, used in logs and `kmh extensions`)
- `Version` (semver string, surfaced in admin commands)
- `Register(IKmhServerHost)` - called once at startup. Wire handlers, Discord
  commands and hooks registered here go live when `Register` returns; if it
  throws, none of them stay (event subscriptions already made do). Value moves
  are refused while it runs.
- `Shutdown()` - called on graceful host exit (best-effort, at most 5 seconds;
  value moves are refused while it runs)

### `IKmhServerHost`

The stable surface you get in `Register`. Holds these members:

- **Identity**: `KmhVersion`, `SdkVersion`, `KmhHarmonyId`
- **Facades**: `Treasury`, `Marketplace`, `Quests`, `Guilds`,
  `LinkedAccounts`, `PlayerStats`, `ItemLabels`, `Reputation`, `Sites`,
  `Auctions`, `World`
- **Logging**: `Log` - prefixed with your extension name
- **Events**: `Events` - see lifecycle subscriptions below
- **Hooks**: `Hooks` - veto hooks, see below
- **Storage**: `StorageFor(name)` - per-extension scope, returns
  `IExtensionStorage`
- **Protocol**: `RegisterHandler(kind, handler)`, `Send`,
  `SendToUsername`, `Broadcast`
- **Discord**: `RegisterDiscordCommand(command, handler)` - add your
  own `!command` to the KMH Discord bot

> **Reserved namespace.** The `kmh.` wire-kind prefix and the `kmh-`
> Discord-command prefix belong to KMH core. `RegisterHandler` /
> `RegisterDiscordCommand` **refuse** (and log) any registration using
> them, and they also refuse a kind/command already claimed by core or
> another extension. First registration wins; everything outside the
> reserved prefixes is yours to claim. Namespace under your extension
> name so two extensions don't collide.

### Facade APIs (`KMH.Sdk.Server.Apis.*`)

| Interface | Surface |
|-----------|---------|
| `ITreasuryApi` | `GetSilver`, `GetItems`, `GetRecentTransactions`, `DepositSilver`, `WithdrawSilver`, `DepositItem`, `WithdrawItem` |
| `IMarketplaceApi` | `GetOpenListings`, `Post`, `Cancel`, `Buy` |
| `IQuestApi` | `GetVisibleQuests`, `PostDeliverItem`, `PostBounty`, `Claim`, `Submit`, `Approve`, `Cancel` |
| `IGuildApi` | read: `GetAll`, `CurrentGuildOf`, `AreAllied` • mutate (system-level, not rank-gated): `CreateGuild`, `AddMember`, `SetMotd` • guild vault: `GetGuildSilver`, `DepositGuildSilver`, `WithdrawGuildSilver` |
| `ILinkedAccountsApi` | `IsLinked`, `DiscordDisplayFor`, `DiscordIdFor`, `UsernameByDiscordId` (who a Discord user may act as, by the server's link rules) • `ConfirmForEconomyAsync` (re-checks with Colony Nexus Global when due; call it before moving value for a Discord user) |
| `IPlayerStatsApi` | `GetAll`, `EnsurePlayer`, `AddSilverDonated`, `AddSalesEarned`, `BumpQuestsCompleted`, `BumpQuestsPosted` |
| `IItemLabelsApi` | `LabelFor`, `HasLabel`, `Count`, `ResolveDefNameByQuery` |
| `IReputationApi` | read-only: `ScoreOf`, `TierOf`, `GetAll` (quest reputation - moves only on quest activity) |
| `ISitesApi` | read-only: `GetAll`, `GetByTile`, `GetByOwner` (custom production sites) |
| `IAuctionApi` | `GetOpenAuctions`, `Post`, `Bid`, `Cancel` (timed bidding on treasury items) |
| `IWorldApi` | read: `GetActiveEvents`, `GetServerQuests`, `IsTaxHoliday`, `MarketPayoutMultiplierFor` • drive: `FireEvent`, `EndEvent`, `CreateQuest`, `EndQuest` (World Engine events + global quests) |

All read methods return immutable record DTOs from
`KMH.Sdk.Server.Records.*`. All mutations return `bool` (false on
invalid input - silver/items aren't moved on partial failure) and
auto-push fresh snapshots to affected clients.

Value moves follow the same rules as a player's:
- They are refused (false, or 0) during maintenance, while `Register` or
  `Shutdown` runs, and for an account that is banned or frozen by staff. The
  log names the real reason, at most once a minute per call site.
- `DepositItem` needs a valid item key and refuses silver as an item and items
  that must keep their full state (gear); use `DepositSilver` for silver.
- `IGuildApi.AddMember` accepts only the ranks member, officer, moderator and
  admin (empty means member); ownership moves only by a transfer in game.
- A sale (`IMarketplaceApi.Buy`), a bid (`IAuctionApi.Bid`) and a quest post
  (`PostDeliverItem`, `PostBounty`) send the same notices and board refreshes
  as a player's, so do not send your own as well. SDK quest posts do not count
  toward the poster's QuestsPosted; call `BumpQuestsPosted` for a post made on a
  player's behalf.

Linked Discord accounts follow the server's link rules, the same ones its own
Discord commands use:
- A player is linked either by a `/kmh link` code (while `LegacyCodeLinking` is
  on) or by a verified link they accepted on this server through Colony Nexus
  Global. `IsLinked`, `DiscordIdFor` and `UsernameByDiscordId` name only a link
  the Discord user may act through right now: a verified link needs a join
  within 7 days and Global's confirmation within 24 hours, and a paused link
  counts as none.
- Before moving value for a Discord user, `await
  ConfirmForEconomyAsync(discordId)`: it re-checks the link with Global when
  the last confirmation is over an hour old, then returns the player it may
  move value as, or null. When Global cannot be reached, a verified link gives
  null rather than an exception.
- `DiscordDisplayFor` returns the Discord name of the link the player acts
  through, verified or code, and null for a player `IsLinked` calls unlinked.

### Events (`IKmhEvents`)

Subscribe with `host.Events.Xyz += handler`.

```csharp
event Action<PlayerJoinedEvent>      PlayerJoined;
event Action<PlayerLeftEvent>        PlayerLeft;
event Action<PlayerLinkedEvent>      PlayerLinked;      // a /kmh link code, or a verified link accepted on this server
event Action<PlayerUnlinkedEvent>    PlayerUnlinked;    // also when Global's unlink clears a verified link
event Action<MarketplacePostEvent>   MarketplacePost;
event Action<MarketplaceBuyEvent>    MarketplaceBuy;    // carries Visibility (public / guild_only) since SDK 1.4.0
event Action<MarketplaceCancelEvent> MarketplaceCancel;
event Action<QuestPostedEvent>       QuestPosted;
event Action<QuestClaimedEvent>      QuestClaimed;
event Action<QuestSubmittedEvent>    QuestSubmitted;
event Action<QuestApprovedEvent>     QuestApproved;     // carries Visibility since SDK 1.4.0
event Action<QuestCancelledEvent>    QuestCancelled;    // also on expiry, with ExpiredAutomatically = true
event Action<TreasuryChangedEvent>   TreasuryChanged;
event Action<GuildChangedEvent>      GuildChanged;   // created / membership / perk / settings / motd / treasury
event Action<ReputationChangedEvent> ReputationChanged; // a player's quest-reputation score moved
event Action<SiteChangedEvent>       SiteChanged;    // see "SiteChanged reasons" below
event Action<AuctionPostedEvent>     AuctionPosted;  // an auction went live (item escrowed)
event Action<AuctionBidEvent>        AuctionBid;     // a bid was accepted (prev high bidder refunded)
event Action<AuctionSettledEvent>    AuctionSettled; // sold to winner, or returned unsold
event Action<WorldEventFiredEvent>   WorldEventFired;   // a world event started
event Action<WorldEventEndedEvent>   WorldEventEnded;   // a world event expired / force-ended
event Action<GlobalQuestCreatedEvent>   GlobalQuestCreated;   // a global quest was created
event Action<GlobalQuestCompletedEvent> GlobalQuestCompleted; // goal met, reward paid out
event Action<GlobalQuestExpiredEvent>   GlobalQuestExpired;   // expired unfinished, reward refunded
event Action<BackupCreatedEvent>        BackupCreated;   // KMH-Data folder backup written (name, UTC, reason)
event Action<RestoreAppliedEvent>       RestoreApplied;  // KMH-Data rolled back to a backup on boot
event Action<SnapshotCreatedEvent>      SnapshotCreated; // versioned player/server snapshot written (kind, player, season, timestamp, dir)
event Action<SeasonRolledEvent>         SeasonRolled;    // season archived + advanced (and whether the economy was wiped)
event Action<MailSentEvent>             MailSent;        // player mail delivered, with what actually escrowed (silver/items/gear)
event Action<ChatMessagePostedEvent>    ChatMessagePosted; // chat line accepted on a channel (server / guild:<name> / dm:<lo>|<hi>)
```

**SiteChanged reasons** (`Reason`, with what `OwnerUsername` names):
`built`, `storage_collected`, `building_added`, `building_removed` and `outpost_configured` name the player who
acted; `worker_joined`, `worker_refreshed` and `worker_left` name the site owner; `stability_changed` names the
site owner, or the player whose action changed it; `rebound` names the guild the site now belongs to; `removed` names the player who removed the site (its owner or an administering officer);
`site_captured` names the new controller (a player or a guild) and sets `PreviousController`; `road_started`
and `road_cancelled` name the road's owner, whoever stopped it; `outpost_spawned` and `outpost_<state>` are
server-driven and leave it blank.

Each payload is an immutable `sealed class` with `init`-only
properties. Handlers fire synchronously on the action's originating
thread; queue to your own background worker for long-running work.

**Subscriber-throw protection:** if your handler throws, the
exception is logged, naming your assembly, at most once a minute per
event (with a count of the ones skipped), and dispatch continues to
other subscribers. One bad handler can't break others. An `async void`
handler is not covered: it returns at its first `await`, so a later
exception escapes to the thread pool and can stop the server - catch
inside it.

**Snapshots for external tooling:** `SnapshotCreated.Dir` points at a
folder holding a versioned `kmh_*_snapshot.json` + checksummed
manifest - copy it beside your matching save/backup the moment the
event fires (KMH prunes its own copies on a retention schedule). To
*request* snapshots, append lines to `KMH-Data/.kmh-snapshot-request`
(`player <user> <YYYY-MM-DD_HH-MM>` / `server <ts>` / `all <ts>`;
consumed within ~60s) or run `kmh snapshot-player/server/all`. Full
format and pairing rules: `SNAPSHOTS.txt`.

### Veto hooks (`IKmhHooks`)

Events tell you what *already happened*. **Hooks let you decide what's *allowed to happen*** — so an extension can enforce custom server rules (item bans, price policy, per-player limits, event-gated markets, bounty caps, withdrawal limits, custom anti-cheat) without forking KMH.

Register with `host.Hooks.OnXyz(ctx => ...)`:

```csharp
void OnMarketplaceListing  (Func<KmhMarketplaceListingContext,   KmhHookVerdict> hook);
void OnMarketplaceVisibility(Func<KmhMarketplaceVisibilityContext, KmhHookVerdict> hook);
void OnAuctionListing      (Func<KmhAuctionListingContext,       KmhHookVerdict> hook);
void OnWant                (Func<KmhWantContext,                 KmhHookVerdict> hook);
void OnQuestPost           (Func<KmhQuestPostContext,            KmhHookVerdict> hook);
void OnTreasuryWithdraw    (Func<KmhTreasuryWithdrawContext,     KmhHookVerdict> hook);
```

Return `KmhHookVerdict.Allow` to permit, or `KmhHookVerdict.Deny("reason")` to block it with a player-facing message.

```csharp
// Ban weapon sales across the marketplace:
host.Hooks.OnMarketplaceListing(ctx =>
    ctx.ItemDefName.Contains("Gun_")
        ? KmhHookVerdict.Deny("No weapons on this server.")
        : KmhHookVerdict.Allow);

// Cap quest bounties:
host.Hooks.OnQuestPost(ctx =>
    ctx.BountySilver > 100000
        ? KmhHookVerdict.Deny("Bounties are capped at 100000 silver.")
        : KmhHookVerdict.Allow);
```

**Contract:**
- **Safe-by-default:** with no hook registered, KMH behaves exactly as stock KMH (the hook path is a zero-cost no-op).
- **First `Deny` wins.** Multiple hooks run in registration order.
- **A hook that throws is treated as `Allow`** (and logged) — a broken extension can never freeze the economy.
- Hooks run **before any escrow/debit**, so a denial is side-effect-free.
- Hooks run synchronously on the action's thread — keep them fast; do bookkeeping from the matching `IKmhEvents` event instead.
- Only **player-initiated** actions reach a hook; KMH's internal escrow moves never do.

`kmh extensions` shows how many hooks each extension has registered per board. See `Templates/ServerExtension-Rules/` for a complete rules extension using hooks + events + storage together.

#### Controlling who *sees* a listing

The creation hooks decide who may **post**. `OnMarketplaceVisibility` decides who may **see** — it runs once per listing per viewer, and denying hides the listing from that player's board *and* blocks them buying it (hiding alone is not enforcement; a crafted client can name a listing id directly).

```csharp
host.Hooks.OnMarketplaceVisibility(ctx =>
    IsUnlockedFor(ctx.Viewer, ctx.ListingId)
        ? KmhHookVerdict.Allow
        : KmhHookVerdict.Deny("Locked."));   // reason is not shown - the listing simply isn't there
```

The hook composes **with** guild visibility rather than replacing it — both must pass, so a hook cannot reveal a `guild_only` listing to someone outside the guild. It can only ever narrow. The seller always sees their own listing.

**Registering any visibility hook turns off snapshot sharing.** Normally KMH builds one marketplace payload per viewing guild and reuses it (roughly 22 ms → 0.7 ms for 30 recipients on a busy board). A hook is opaque — KMH cannot know it answers the same way for two viewers — so it fails closed and gives every recipient their own build. Servers with no visibility hook are unaffected and keep the shared path.

#### Doing async work during a trade

**There is no async transaction hook.** What KMH actually guarantees today:

- Every hook is `Func<Ctx, KmhHookVerdict>` — **synchronous**, no `Task` overload.
- Creation hooks run **outside every store lock** and **before any escrow**, so blocking inside one cannot deadlock the economy or leave a half-finished trade.
- But they run **on the network thread handling that player's request**, so a slow hook stalls *that player's* connection. Blocking I/O in a hook is therefore safe but rude; a visibility hook, which runs per listing per viewer, must never block at all.

Because a hook cannot await, **do not block a hook on a long remote operation.** Decide from state your extension already holds, and do remote work from the matching `IKmhEvents` event after the action has committed. How your extension reconciles a remote system with KMH is its own design decision.

### Custom wire kinds

Register your own kinds for client↔server traffic. Namespace them so
they don't collide with KMH's `kmh.*` kinds or other extensions:

```csharp
host.RegisterHandler("myname.auction.bid", (client, env) =>
{
    int amount = env.GetInt("amount");
    long lot   = env.GetInt("lot_id");
    // ...
});

// Send a response
host.Send(client, "myname.auction.confirmed", new { lot_id = lot, accepted = true });

// Or broadcast to everyone
host.Broadcast("myname.auction.next_round", new { round_number = 5 });
```

The wire envelope is opaque - extensions see `IKmhEnvelope` with
typed accessors (`GetInt`, `GetString`, `GetBool`, `DataAs<T>`) so
your code doesn't depend on Newtonsoft.Json directly. Client JSON is
read with Colony Nexus's own settings: `JsonConvert.DefaultSettings`
does not apply to `DataAs<T>`, type names in the JSON are never
honoured, and nesting deeper than 64 is refused.

`host.Broadcast` encodes the message once for every connected Colony
Nexus client.

### Discord commands

Add your own command to the KMH Discord bot. Core commands are tried
first, so you can never shadow a built-in; the `kmh-` prefix is
reserved (see the namespace note above).

```csharp
host.RegisterDiscordCommand("auction-bid", ctx =>
{
    // ctx.LinkedUsername is the in-game account this Discord user linked,
    // or "" if they haven't linked - authorize account-scoped actions on it.
    if (string.IsNullOrEmpty(ctx.LinkedUsername))
    {
        ctx.Reply("Link your account first with `!kmh-link`.");
        return;
    }
    if (ctx.Args.Count < 2)
    {
        ctx.Reply("Usage: `!auction-bid <lot> <amount>`");
        return;
    }
    ctx.Reply($"{ctx.LinkedUsername} bid {ctx.Args[1]} on lot {ctx.Args[0]}.");
});
```

`IKmhDiscordCommand` gives you `Command`, `Args`, `RawArgs`,
`AuthorDisplay` (the Discord display name - player text, so escape it;
key nothing on it), `AuthorId` (snowflake), `ChannelId`,
`LinkedUsername` and a fire-and-forget `Reply`. `LinkedUsername` is
empty when the author has not linked, or is linked to an account that
is banned or frozen on this server.

The handler runs off the Discord gateway, in the same queue as Colony
Nexus's own commands: one command at a time, in arrival order, and once
64 are waiting, new ones are dropped without a reply. Keep it quick or
hand heavy work to your own thread. Commands posted by other bots and
by webhooks are never run. On a server with no Discord configured the
registration is inert (it logs once) and your extension still loads
fine.

### Per-extension storage (`IExtensionStorage`)

```csharp
var storage = host.StorageFor(Name);

storage.Save("state.json", new { foo = 42 });

if (storage.TryLoad("state.json", out MyState state)) {
    // ...
}

foreach (string filename in storage.ListFiles()) {
    // ...
}

storage.Delete("old.json");
```

Files land in `KMH-Data/extensions/<name>/` beside the server, which
backups include. In `<name>` every character of your extension's `Name`
other than a letter, digit, `-`, `_` or `.` becomes `_` (so
"Welcome Bonus" is `Welcome_Bonus`), outer dots are dropped, and an
empty name is `unnamed`. The folder is created on first use. Writes are
atomic, a `Delete` survives a crash, and a file name that resolves
outside the folder is refused (`false`); on Linux that check is
case-sensitive. A failing extension save is logged but never stops
Colony Nexus's own economy.


## Version compatibility

The SDK uses semantic versioning **independently** from KMH internals.

| Compatibility | Guarantee |
|---------------|-----------|
| KMH.Sdk.Server **1.x** | All `public` members stable. Adding members is fine. Renaming / removing / changing signatures requires a 2.x bump. |
| KMHServerAddon internals | Can roll independently. Extension built against SDK 1.3 keeps working with addon 1.20 as long as both are still on SDK 1.x. |
| RWT releases | When RWT introduces breaking API drift (e.g. namespace moves, signature changes), KMH absorbs it inside the addon. **Extensions don't see RWT types directly**, so RWT upgrades don't ripple into your code. |

You can guard against future SDK bumps by checking `host.SdkVersion`
in `Register`:

```csharp
public void Register(IKmhServerHost host)
{
    if (!host.SdkVersion.StartsWith("1."))
    {
        host.Log.Warn("This extension requires SDK 1.x; refusing to load");
        throw new NotSupportedException("SDK version mismatch");
    }
    // ...
}
```

**SDK contract version (recommended).** Better than string-checking `SdkVersion`, declare the SDK contract you built against so the host can refuse an incompatible pairing *for* you — with a clear "built for a newer/older KMH" message — instead of failing later with a reflection error. Implement the optional `IKmhSdkTargeted` alongside `IKmhServerExtension`:

```csharp
public sealed class MyExtension : IKmhServerExtension, IKmhSdkTargeted
{
    public int TargetSdkContract => KmhSdkContract.Version;   // what you compiled against
    // ... Name / Version / Register / Shutdown ...
}
```

Extensions that don't implement it are assumed to target the baseline (1), so nothing existing breaks. `KmhSdkContract.Version` bumps only on a breaking SDK change (never on additive ones). Run `kmh extensions` to see each loaded extension's contract and the server's current contract.

### Changes in SDK 1.4.0 (Colony Nexus v1.4.0)

`KMH.Sdk.Server` is 1.4.0, still built for net8.0, and `KmhSdkContract.Version`
is still 1. The new members are additive, so an extension built against SDK
1.3.1.x loads on v1.4.0 unchanged. One built against 1.4.0 can fail to bind on
an older server; it is then disabled and the load error logged.

New:
- `MarketplaceBuyEvent.Visibility` and `QuestApprovedEvent.Visibility`
  (`public` or `guild_only`), so a guild-only sale or completion can stay
  private.
- `ILinkedAccountsApi.ConfirmForEconomyAsync(ulong discordId)`, for the Discord
  account link redesign (see "Facade APIs"). Calling it on a server older than
  this release fails to bind.

Behaviour an extension can notice:
- `ILinkedAccountsApi.IsLinked`, `DiscordIdFor` and `UsernameByDiscordId`
  follow the server's link rules: a verified Colony Nexus link counts, a paused
  or stale one does not, and `/kmh link` code links stop counting once the
  owner sets `LegacyCodeLinking` to false. `DiscordDisplayFor` names only those
  same players. `PlayerLinked` and `PlayerUnlinked` are also raised for verified
  links.
- Value moves are refused for banned or frozen accounts, and the log gives the
  real reason (see "Facade APIs").
- `ITreasuryApi.DepositItem` refuses silver as an item and items that need their
  full state; `IGuildApi.AddMember` takes only member, officer, moderator or
  admin.
- SDK sales, bids and quest posts send the same notices and board refreshes as
  a player's. An extension that sent its own refreshes now causes duplicates.
- Wire handlers, Discord commands and hooks registered in `Register` go live
  when it returns; `host.Hooks` is now a proxy for that, with the same
  interface. Event subscriptions are not deferred.
- Extensions load in a fixed order (see "Extension folder"), so on Linux hook
  precedence can differ from v1.3.1.x. `Shutdown` gets 5 seconds.
- `QuestCancelled` also fires when a quest expires (`ExpiredAutomatically`).
  `MailSentEvent` counts what was really escrowed, not what was asked for.
- `IWorldApi.FireEvent` holds a magnitude to the bounds of the server's
  `World.json`.
- `IKmhDiscordCommand.AuthorDisplay` is the Discord display name (it was the
  username); key anything on `AuthorId`. Commands run in the ordered command
  queue, off the gateway.
- `IKmhEnvelope.DataAs<T>` ignores `JsonConvert.DefaultSettings`.
- Storage is `KMH-Data/extensions/<name>/` (older text said `kmh-data`), deletes
  are durable and the scope check is case-sensitive off Windows.
- Throwing event subscribers are logged once a minute per event, with their
  assembly named.

The templates under `Templates/` were updated too: `WelcomeBonus` and
`ServerRules` now guard their state and its save with one lock, because events
can arrive on several threads at once. Copy that if you started from them.

## License - extensions are not modifications

KMH's LICENSE restricts modification of KMH source itself. Extensions
that *consume* the SDK are using it as a library, not modifying it -
same way any RimWorld mod isn't a "modification" of RimWorld. You're
welcome to:

- Write and distribute extensions under any license you choose
- Sell extensions
- Keep extensions closed-source
- Bundle multiple extensions together

You may **not**:

- Modify, fork, or redistribute KMH source itself without
  permission from KNAPPE0 / KMH (see LICENSE). The one exception is the
  v1.4.0.1 code listed in REUSE-MANIFEST.md, which LICENSE section 10
  opens for non-commercial reuse; it is separate from the SDK and does
  not change these extension terms.
- Bundle KMH binaries inside your extension distribution - point
  users at the upstream KMH release instead

If you're not sure whether your use case is an extension or a
modification, ping KNAPPE0 and ask. Better to confirm than guess.


## Extension folder

The addon scans `<server-folder>/kmh-extensions/*.dll` recursively.
Both layouts work:

```
kmh-extensions/                              kmh-extensions/
├── WelcomeBonus.dll                         ├── WelcomeBonus/
└── AuctionHouse.dll                         │   ├── WelcomeBonus.dll
                                             │   └── README.txt
                                             └── AuctionHouse/
                                                 ├── AuctionHouse.dll
                                                 └── third-party-dep.dll
```

DLLs load in a fixed order on every OS: top-level files first, then
by path, ignoring case. That order is also the hook order, so the
"first `Deny` wins" rule picks the same extension on Linux and Windows.
Each DLL loads on its own, so one that fails is logged and skipped
without stopping the rest.

The first time the addon starts it creates an empty
`kmh-extensions/` folder with a `README.txt` so admins see where
extensions go. The addon rewrites that `README.txt` at start whenever
its text is out of date, so do not keep notes in it.


## Troubleshooting

| Symptom | Cause / Fix |
|---------|-------------|
| "Could not load 'MyExt.dll': ..." | Missing transitive dependency. Drop the dep DLL next to yours. |
| "type load failure" with `LoaderExceptions` listed | Same - the listed types are missing assemblies. |
| Extension loads but events never fire | Confirm you subscribed in `Register`, not in the ctor (the ctor runs before `host` exists). |
| `host.Treasury.DepositSilver` returns false | Check the addon log - usually invalid input (empty username, non-positive amount), a banned or frozen account, maintenance, or a call made inside `Register`. |
| A handler or Discord command is not callable during `Register` | Registrations go live when `Register` returns; call it from an event instead. |
| Multiple instances of your extension load | Don't put more than one `IKmhServerExtension`-implementing class in your assembly unless you want them all loaded. |


## Client-side extensions

A matching SDK for KMH-Patch extensions (RimWorld mods that depend on the
client) ships as **KMH.Sdk.Client**, with its own ExtensionLoader and a
complete example under `Templates/ClientExtension-Earnings/`. Client
extensions can subscribe to client-side events — cache-refresh signals for
every feature, plus *actionable* events with payloads: `GrantReceived`
(a payout landed), `NotificationReceived` (an offline notification, not Player Mail), and
`WorldEventFired`/`WorldEventEnded` (a tax holiday/boom started or ended) —
and read the live caches, log, and show toasts through the host, with no
Verse references required. It follows the same contract-stability rules as
this server SDK — see the KMH-Patch repo's EXTENSIONS.md.

Suggestions, missing surfaces, awkward APIs - open an issue or ping
KNAPPE0.

# KMH: Colony Nexus Server Addon

A drop-in addon that gives your **RimWorld Together** server a full player-driven
economy: marketplace, auctions, a want board, personal and guild treasuries, a
seven-kind quest board, guilds with diplomacy, reputation, production sites, a
server-wide event & global-quest engine, a Server Standings hub, player mail and
chat channels, and an optional Discord bridge. Everything is server-authoritative
and crash-safe. Extract it next to your server and that is the whole install.

It pairs with the **[KMH: Colony Nexus](../KMH-Patch)** client mod. Players without it
still connect and play normally; the KMH features simply light up for the
ones who have it.

## RWT version

Colony Nexus v1.4.0 runs next to RWT **26.11.21.1** (what the Steam Workshop gives
players now; both of its server builds), **26.11.2.1** or **26.10.20.1**, which make
it a RimWorld 1.7 server, or RWT **26.10.15.1** for RimWorld 1.6. Players' RWT must
be the same release as the server's. Every v1.3.1 client connects (the protocol is
still v3); an older Colony Nexus client is asked by letter to update.

**Moving a server to RWT 26.11.21.1:** stop it, back it up, put this Colony Nexus in
place, then replace RWT. On its first start Colony Nexus renames each player's save and
each RWT guild file to the names 26.11.21.1 looks for. Never start 26.11.21.1 with a
Colony Nexus older than v1.3.1.2: returning players would be sent to colony creation and
lose their save at the next upload. RWT's second 26.11.21.1 server build ("26.11.21.1 (1)")
finds a player's and a site's RWT guild by a new field; on it, the first start also fills that
field from the guild name. Run that build only with Colony Nexus v1.4.0 or newer, or RWT
guild members play guildless.

It needs .NET 10; the
self-contained packages carry it. The addon auto-detects which RWT it is sitting
next to and loads the matching build — it identifies the RWT server by what the
executable actually contains, so a renamed or panel-mangled server file is still
found.

RWT moved a core network type between 26.4.18.1 and 26.5.24.1, so releases below
26.5.24.1 are a different generation. On those, KMH refuses to start rather than
running half-patched: it reports that it is not operational and leaves your RWT
server running normally.

**On RWT 26.6.23.1 and newer, RWT chat is not a reliable KMH carrier — keep the
KMH API transport enabled (the default since v1.2.0); it's the recommended/required
path there.**

Update the **Colony Nexus Server Addon** and **KMH: Colony Nexus** together so both sides match.
Mixed v1.3.1.x and v1.4.0 versions work in either direction while everyone updates.
From this release on, players must sign in with Steam: a server running it admits only players signed in on the
same release, and asks an older client to update.

## What your players get

- **Marketplace** - escrowed player-to-player trading with search and category
  filters, oversell-safe under concurrent buyers. You set the rules: house tax
  (accrues to a server pool you can award out), price floors and ceilings,
  per-player listing caps, listing lifetimes, and optional demand-based pricing.
  Guilds can layer their own sale tax into the guild vault.
- **Auctions & want board** - timed bidding with buyout, an anti-snipe
  extension, and escrowed bids that refund the instant they're outbid; plus a
  want-to-buy board where buyers escrow silver and any seller can fulfil
  (partial fills allowed) from their treasury. Both settle through the server
  ledger.
- **Living World** - a server event & quest engine: tax holidays, market booms
  and crashes, resource shortages, double worker XP, and house stipends, plus
  co-op (reward split by contribution) and competitive (winner-take-all) global
  quests. Rewards scale to the live economy, are reserved from the house pool,
  and refund automatically if a quest expires. Owner-triggered or auto-rolled.
- **Treasuries** - a personal vault per player and shared guild vaults, with
  full transaction history and crash-safe persistence, each vault in its own
  file. Players deposit silver
  and stored colony goods straight from stockpiles and shelves - no caravan
  required.
- **Quests** - seven kinds (deliver, bounty, escort, defend, hunt, build,
  custom) with server-side escrow so bounties always pay, a proof-and-review
  flow with image links, per-poster caps, and automatic expiry.
- **Reputation** - quest behaviour feeds a trust score with named tiers shown
  as badges across every board; the weights and cutoffs are yours to tune.
- **Guilds** - ranks, invites, buyable perks paid from the guild vault,
  per-rank daily withdraw limits, MOTDs, and alliance/hostility diplomacy that
  gates guild-only visibility.
- **Guild Federation** - guilds on different servers join one
  federation kept by Colony Nexus Global, with renown, weekly objectives and
  small local bonuses (3% at most, `Config/Federation.json`). It uses the
  private, never-listed identity every server registers so that its players can
  sign in with Steam. No silver, items or resources move between servers.
- **Sites** - players build production sites on world tiles, staff them
  together for worker XP, and route the output where they choose.
- **Server Standings** - a full in-game progression hub: player, guild,
  member-contribution, colony, colonist, trade, contract, battle, site, and
  reputation boards, plus player and colonist profiles and a season archive
  that folds each season's leaders into all-time records.
- **Player mail** - self-hosted player-to-player messages that reach someone
  whether they are online or not; recipients are picked from the standings
  roster, never typed. Mail can carry silver, stacked items, and full-state gear:
  the goods escrow out of the sender's treasury and settle exactly once, either
  claimed by the recipient or returned to the sender. Anything left unopened is
  returned automatically, and a sender can recall their own unopened attachment
  at any time, so gifts can never strand.
- **KMH chat** - server-wide, guild, and private channels in one Communications
  window, with unread counts and a glow on the Colony Nexus tab so a message is never
  missed. Recent history survives a reconnect. Players can block someone or mute
  notifications per channel type; staff can remove messages.
- **Offline notifications** - auction, marketplace, and quest outcomes that fire
  while a player is away are queued and delivered as letters on their next login.
  (Separate from Player mail above, which is player-written.)
- **Bug reports & suggestions** - players report from inside the game with an
  optional screenshot and diagnostics they can read before sending. You read them
  with `kmh reports`; `kmh reports forward on` also passes them to the KMH team
  through Colony Nexus Global (off by default).
- **Controls** - a fourth game speed for every player (a fourth button beside
  the time controls, and key 4), which RimWorld otherwise keeps to admins in
  development mode; `FourthSpeed` in `Config/Features.json` turns it off. Key 6
  opens Colony Nexus chat, and the Colony Nexus tab has its own key, unbound
  until a player sets one; players change both in RimWorld's keyboard settings.
  Server timers run on real time, so a faster game earns nothing faster.

## What you control as the owner

- **One folder of config.** Every knob - taxes, caps, quest rules, reputation
  weights, site costs, event tuning, chat and mail limits - lives in
  `KMH-Data/Config/*.json`, generated with sane defaults on first boot.
- **Communication controls.** `Config/Chat.json` and `Config/Mail.json` set
  message length, rate limits, history and retention, inbox size, attachment
  caps, and how long an unopened attachment waits before it goes home. Mail can
  also charge an optional attachment fee (off by default) that flows to the house
  pool. Either system can be switched off entirely from `Config/Features.json`.
- **Discord bridge** *(optional)* - two-way chat, account linking, trading by
  friendly item names, showcase/WTB boards that edit in place, join/leave
  announces, slash commands and a live console feed. Nothing is posted as an
  embed: each leaderboard is one image a day, drawn by the server and edited
  live; the marketplace gets a live market board and a daily activity log; the
  Admin channel gets a live server status and plain-text alerts. KMH chat can
  be bridged to its own Discord channel with each direction toggled
  independently; linked accounts post under the player's
  in-game name, and relayed lines are always tagged as coming from Discord.
  Player IPs and host file paths are scrubbed at the boundary, and each piece
  self-disables when its channel isn't configured. Players link Discord once,
  through Discord's own sign-in on their Colony Nexus account, confirm it in the
  browser and in game, and approve each server they play on; your server learns
  the Discord account only from Colony Nexus Global after that, and a server
  without a bot asks nothing. The older per-server `/kmh link` code stays
  available while `LegacyCodeLinking` is on. Discord's Administrator permission
  makes someone a moderator only where `Roles.TrustGuildAdministrators` is on.
  `kmh doctor` checks the bot, its connection and every configured id;
  `kmh discord test` posts a test line.
- **Config enforcement** *(optional)* - publish your mod configs as the server
  profile from in-game; clients verify, back up, apply, and lock their Mod
  Options to match, with a per-mod safe list, a gameplay-only mode, and admin
  bypass.
- **KMH API transport** *(on by default — the recommended path for newer RWT
  versions)* - a KMH-owned port (default `5099`) so clients talk to the addon
  directly instead of riding RWT chat. Public-ready and locked down by default:
  authentication (one-time token over the verified RWT session), connection
  caps, per-IP caps, failed-auth throttling, idle/auth timeouts, and frame-size
  limits are all required out of the box — a public bind never means an
  unsecured bind. Forward TCP `5099` for remote players; KMH falls back to chat
  if the port is unreachable. Tune in `Config/Transport.json`; verify with
  `kmh transport-test`.
- **Your listing on Colony Nexus** *(optional)* - with Colony Nexus Global set
  up and visibility *Public*, the `Listing` block in `Config/Global.json` is what
  players see on the website and in the in-game browser: description, region,
  languages, tags, a tagline, play style, whether new players are welcome, a
  whitelist and where to apply, rules and Workshop collection links, an
  announcement and a maintenance message. Listing changes pass Colony Nexus
  moderation; a held or refused change is reported in the console in plain words.
- **Admin tools** - the `kmh` command family in console and `/kmh` in chat:
  `doctor` (every health check in one list, worst first, each with its fix),
  `status`, `diag`, `transport`, `perf` (traffic, compression, send queues),
  `reports`, grant silver, drain the house pool, live config reloads, enforcement
  management, fire events / global quests, and season rolls.
- **Reliability & recovery** - automatic backups of `KMH-Data` on boot and
  before any data-format migration, a startup integrity scan, a guard that
  refuses to corrupt data across versions, an append-only economy ledger, and
  recovery commands: `verify`, `backup`/`backups`, `save`, `inspect`, `cancel`
  (refund a stuck auction/want/quest), `ledger`, `rebuild-standings`,
  `treasury-store` (saved-gear use, and the single-file treasury an older build
  reads) and `smoketest` (live health). `kmh selftest` is the build's contract suite and
  runs only in the offline self-test runner - a live server refuses it, because
  its suites seed and clear real stores.
- **Extensions** - drop community DLLs into `kmh-extensions/`; the SDK gives
  authors a stable API plus storage, events, and command hooks. See
  [EXTENSIONS.md](EXTENSIONS.md).

## Install & update

**On Windows, start with `Colony-Nexus-Server-Setup.exe`** from the release page (no administrator rights
needed): download it, open it, give the server a name, and start it. The recommended
settings are filled in and explained; **Show advanced settings** reveals ports, the Discord bridge and the
Windows service. It follows the Windows light or dark theme, scales with the display, and works with
the keyboard (F1 opens its help). It takes the server package from its own folder or downloads it, checks it
against the checksum built into it, and runs the setup wizard below with your answers from one page. With
the server package and RimWorld Together's `Server-win-x64.zip` next to it, it installs offline; when a
download fails it says why and offers to try again or choose a file, keeping what you typed. It lists every server on the
computer, and updates, repairs, backs up, restores and undoes updates for each. It makes desktop and Start
Menu shortcuts or a start at logon. If you want it, it runs the server as a **Windows service**: no window,
starts with Windows, saves on stop and on shutdown, and is restarted by Windows if it stops by itself.
Installing the service asks for administrator permission once. It is not code-signed, so SmartScreen may
ask you to confirm ("More info", "Run anyway"); compare its SHA-256 with the release's `SHA256SUMS` first.
*Windows, the easiest way* and *Windows service* in [SETUP.txt](SETUP.txt) have the details.

**Installing with the wizard** is the easy way on 64-bit Windows or Linux:
download the `-selfcontained` zip for your system (`win-x64` or `linux-x64`),
extract it into an empty folder and run `Setup Colony Nexus Server.cmd`
(Windows) or `bash setup.sh` (Linux). The wizard installs the matching RimWorld
Together server, asks a few questions, writes the settings before the first
start, so nothing is listed publicly unless you say so, and checks the result.
Later, `KMHServerAddon setup check`, `configure`, `backup`, `restore`, `update`
and `rollback` look after the server. *Quick start* in [SETUP.txt](SETUP.txt)
has the details. Everything below still works without it.

Extract the zip next to the official RWT server executable (`GameServer.exe`, or
`RTServer.exe` on newer builds) and run `KMHServerAddon.exe`, not the RWT server.
Keep the whole folder together: the zip also carries `KMH-Data` with its notes
and `Tools` with the media downloaders, and the `-selfcontained` build puts the .NET runtime beside the
executable.

It needs the **.NET 10 runtime** on the server, and it loads RWT's own DLLs from
that folder at runtime — RimWorld Together is never bundled. On Linux the file
is `KMHServerAddon` with no extension, and a zip cannot carry the execute bit,
so `chmod +x KMHServerAddon` once after extracting. Full steps in
[SETUP.txt](SETUP.txt).

On a host without .NET 10 — or one with no internet to fetch a runtime — use the
**`-selfcontained`** zip for your platform. It carries .NET 10 inside it, so
nothing needs installing or downloading on the server. Every architecture has
one: `win-x64`, `win-x86`, `win-arm64`, `linux-x64`, `linux-arm`, `linux-arm64`.
Managed panels (Bisect, Pterodactyl, …) that run a fixed `GameServer` launcher
are covered in the *Managed / panel hosts* section of [SETUP.txt](SETUP.txt).

**In-game video** stays off until you add `yt-dlp` and `ffmpeg`. They belong to
other people under other licences, so KMH fetches them rather than shipping
them: run `Tools\get-media-tools.ps1` (or the `.sh`) from inside the extracted
server and both land where KMH looks. The same scripts are published on their
own as **`KMH-MediaTools-v1.4.0.zip`**. Either one runs on any machine with
internet, so a server without any is fine — fetch elsewhere, copy the `Tools`
folder over. Details in [SETUP.txt](SETUP.txt).

To **update**, replace the extracted KMH files with the new build and restart.
**Back up your server first** (or at least the `KMH-Data` folder) — KMH also
takes an automatic `KMH-Data` backup on boot. All KMH state lives under
`KMH-Data/` (owner config in `KMH-Data/Config/`), kept separate from RWT's own
files, so it carries over across updates with no wipe.

**Updating from v1.3.1.x to v1.4.0:** the first start moves the treasury from
`KMH-Data/Treasury/Treasury.json` to one file per vault and keeps the old file as
a backup. Going back to v1.3.1.x afterwards needs `kmh treasury-store
export-legacy` first; a v1.3.1.x server started on v1.4.0 data refuses every value
move. *Updating to 1.4.0*, *Treasury storage* and *Going back to v1.3.1.1 or
v1.3.1.2* in [SETUP.txt](SETUP.txt) have the steps, and [CHANGELOG.md](CHANGELOG.md)
lists every change.

**Updating to this release:** players now sign in with Steam through Colony Nexus Global, so a server that
was never registered admits nobody until you run `kmh global private` (private, never listed) or `kmh global
setup` (listed). Its boot log says so, and *Players sign in with Steam* in [SETUP.txt](SETUP.txt) explains it.

## Privacy and security

A new server registers privately with Colony Nexus Global, which its players need to sign in with Steam; it
is never listed unless you choose to be. [PRIVACY.md](PRIVACY.md) lists what each
part of Colony Nexus keeps and shares, with whom, for how long, and how to turn it off; its section 8 is
for server owners, who decide what their own server keeps. On the server console, `kmh setup info` shows
field by field what your server sends to Colony Nexus Global. [SECURITY.md](SECURITY.md) says how to
report a security problem privately. The setup program shows both under its window.

## License

Colony Nexus is source-available, not open source. You may run the official
release and read the source for personal, non-commercial study; modifying,
forking or redistributing it needs written permission. Extensions that use the
public SDK are allowed under any licence (LICENSE section 7). Official container
images may be copied, unmodified, into a registry or cache you run privately to
host servers for yourself, your household or your own organisation (section 8).

The RimWorld Together fixes listed in [REUSE-MANIFEST.md](REUSE-MANIFEST.md) may
be reused, changed and shared in non-commercial projects, crediting KNAPPE0 &
Esa — World Splice Studios (section 10). That covers only the listed code, only
as released in v1.4.0.1. See [LICENSE](LICENSE).

Developed by KNAPPE0 & Esa — World Splice Studios.

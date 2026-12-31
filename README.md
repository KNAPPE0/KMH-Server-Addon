<p align="center">
  <img src=".github/assets/readme-banner.png" alt="Colony Nexus: a living, player-driven world for RimWorld Together" width="100%">
</p>

<p align="center">
  <b>Colony Nexus Server Addon</b> turns a RimWorld Together server into a living, player-driven world:<br>
  an economy, guilds, territory, quests and server-wide events, run by your server and saved safely.
</p>

<p align="center">
  <a href="https://github.com/KNAPPE0/KMH-Server-Addon/releases/latest"><b>Download</b></a>
  &nbsp;&middot;&nbsp;
  <a href="#host-a-server"><b>Set up a server</b></a>
  &nbsp;&middot;&nbsp;
  <a href="https://discord.gg/gDwmsy7VVy"><b>Join the Discord</b></a>
  &nbsp;&middot;&nbsp;
  <a href="https://github.com/KNAPPE0/KMH-Patch"><b>The client mod</b></a>
</p>

<p align="center"><sub>
  v1.4.1 &nbsp;&middot;&nbsp; Windows and Linux (x64) &nbsp;&middot;&nbsp; Docker (preview) &nbsp;&middot;&nbsp; RimWorld Together 26.12.31.1
</sub></p>

## Community

| Link | What you'll find |
|:--|:--|
| 💬 **[Discord](https://discord.gg/gDwmsy7VVy)** | The Colony Nexus community: news, help and the official servers |
| 🌐 **[Colony Nexus Global](https://global.knappe0.games)** | Every Colony Nexus server, with live player counts, mod lists and leaderboards |
| 🎮 **[Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3743150682)** | The client mod your players need |
| 🧩 **[Client mod](https://github.com/KNAPPE0/KMH-Patch)** | Its source, releases and player guide |
| 📦 **[Releases](https://github.com/KNAPPE0/KMH-Server-Addon/releases/latest)** | Setup program, server packages, release notes and SHA-256 checksums |

## Official servers

Want to see Colony Nexus in play first? The team runs four servers, all on RimWorld 1.7 with RimWorld Together
26.11.21.1, hosted in North America, open to everyone.

☣️ **Outbreak Protocol**: survive a post-outbreak world of zombies, infection and abandoned cities.<br>
[Server page](https://global.knappe0.games/servers/kmh-outbreak-protocol-3-0) · [Mod collection](https://steamcommunity.com/sharedfiles/filedetails/?id=3830383705)

⚔️ **Medieval-Fantasy**: Magic & Mayhem, with medieval kingdoms, magic and fantasy.<br>
[Server page](https://global.knappe0.games/servers/kmh-medieval-fantasy-magic-mayhem-3-0) · [Mod collection](https://steamcommunity.com/sharedfiles/filedetails/?id=3830382259)

🏛️ **Civilization Reforged**: factions, diplomacy, trade, cities, warfare and long-term growth.<br>
[Server page](https://global.knappe0.games/servers/kmh-civilization-reforged) · [Mod collection](https://steamcommunity.com/sharedfiles/filedetails/?id=3830379998)

🌍 **Vanilla**: RimWorld as Ludeon made it, with all five DLCs and no other content mods.<br>
[Server page](https://global.knappe0.games/servers/kmh-vanilla-official)

## Host a server

v1.4.1 is published for 64-bit Windows and Linux. Its packages carry .NET 10, so nothing else needs installing.
RimWorld Together is never bundled: setup installs the official RimWorld Together server that matches.

🪟 **Windows**: download `Colony-Nexus-Server-Setup.exe`, open it, name the server and start it. No administrator
rights needed.<br>
Guide: *Windows, the easiest way* in [SETUP.txt](SETUP.txt)

🐧 **Linux**: run `colony-nexus-setup.sh`, or extract the `linux-x64-selfcontained` zip into an empty folder and run
`bash setup.sh`.<br>
Guide: *Quick start* in [SETUP.txt](SETUP.txt)

🐳 **Docker** *(preview)*: the official image `ghcr.io/knappe0/kmh-server-addon`, Linux x86-64, built from the
release's Linux package.<br>
Guide: [DOCKER.md](DOCKER.md)

The setup program and the wizard install the matching RimWorld Together server, explain every setting, write it before
the first start and check the result. Later they update, repair, back up, restore and undo updates. On Windows the
server can run as a service that starts with Windows and saves on shutdown. The setup program is not code-signed, so
SmartScreen may ask you to confirm; compare its SHA-256 with the release's `SHA256SUMS` first.

**RimWorld Together:** for RimWorld 1.7, 26.12.31.1 (tested with v1.4.1) and 26.11.21.1 (tested with v1.4.1; what
the official servers run) and 26.11.2.1 (in-process checks), with 26.10.20.1 supported but not tested for
this build; for RimWorld 1.6, 26.10.15.1 (tested). Players need the same release as the server.

**Protocol v4:** Colony Nexus v1.4.1 (exact build rel-318) admits only rel-318 clients and newer; older clients are asked to update through the Steam Workshop. Client and server builds are released as a pair
with one build number. Update the server add-on and tell your players to update the
Colony Nexus mod; saves and `KMH-Data` stay compatible both ways.

**Players connect** on the game port (TCP 25555 by default) and Colony Nexus's own port (TCP 5099). For players on the
internet, forward both on your router. Managed hosting panels are covered in *Managed / panel hosts* in
[SETUP.txt](SETUP.txt).

### Players sign in with Steam

From v1.4.0.1 every player must be signed in with Steam on the v1.4.0.1 client; an older client is asked to update.
Sign-in goes through Colony Nexus Global, so **a server must be registered for anyone to join**:

- A new server registers privately by default (setup program, wizard and Docker). A private server is never listed and
  its numbers are never shown.
- An existing server that never registered admits nobody until you run `kmh global private` once on its console, or
  `kmh global setup` to be listed. The boot log says when this is needed.

### Updating

Players need the v1.4.1 mod first, because an older one is refused. Update with nobody online, using **Update** in the
setup program or `KMHServerAddon setup update`: it takes a full backup and keeps the replaced files for `setup
rollback`. Everything Colony Nexus keeps lives in `KMH-Data/`, separate from RimWorld Together's files, and carries
over with no wipe. *Updating to 1.4.1* in [SETUP.txt](SETUP.txt) has the steps, including going back, and
[CHANGELOG.md](CHANGELOG.md) lists every change.

<details>
<summary><b>Coming from v1.3.1.x, or moving to another RimWorld Together release</b></summary>

- **From v1.3.1.x:** the first start moves the treasury to one file per vault and keeps the old file as a backup. Going
  back to v1.3.1.x afterwards needs `kmh treasury-store export-legacy` first. See *Treasury storage* in
  [SETUP.txt](SETUP.txt).
- **To RimWorld Together 26.12.31.1:** stop, back up, install Colony Nexus 1.4.1, then replace RimWorld Together. Each
  player's save is converted when they next join. An older Colony Nexus must not run with it.
- **To RimWorld Together 26.11.21.1:** stop, back up, install this Colony Nexus, then replace RimWorld Together. The
  first start renames each player's save and guild file to the names 26.11.21.1 expects. Never start 26.11.21.1 with a
  Colony Nexus older than v1.3.1.2, or returning players lose their save at the next upload.
- **Older RimWorld Together:** below 26.5.24.1 Colony Nexus does not start; it says so and leaves RimWorld Together
  running normally.

</details>

## What your players get

The full guide is in the [client mod's README](https://github.com/KNAPPE0/KMH-Patch#features). In short:

- **Economy:** an escrowed marketplace, auctions, a want board, and personal and guild treasuries.
- **Guilds:** ranks, perks, shared vaults, diplomacy, and federations across Colony Nexus servers.
- **The world:** production sites, roads, the Frontier, server events and shared global quests.
- **Quests and records:** a seven-kind quest board, reputation, 22 leaderboards and a season archive.
- **Staying in touch:** chat channels, mail with attachments, letters while away, and an optional Discord link.

## What you control

- **One folder of settings.** Taxes, limits, quest rules, reputation, sites, events, chat and mail all live in
  `KMH-Data/Config/*.json`, created with sensible defaults; `kmh reload` applies changes live. Chat, mail, the Living
  World and the fourth speed can each be switched off in `Config/Features.json`.
- **Discord bridge** *(optional):* two-way chat, trading from Discord, live leaderboard and market boards, server status
  and alerts. Players link Discord once and approve each server.
- **Config enforcement** *(optional):* publish your mod settings as the server profile; players review, apply and can
  restore their own.
- **Your listing** *(optional):* list the server on Colony Nexus Global with a description, tags, rules and Workshop
  collection links. Listings are moderated.
- **Admin tools:** the `kmh` commands on the console and `/kmh` in chat. `kmh doctor` lists every problem worst first,
  each with its fix; others cover status, traffic, player reports, economy freezes, daily deposit limits, events and
  season rolls.
- **Reliability:** a `KMH-Data` backup at every start, every 6 hours and before any data migration, a startup integrity
  scan, an append-only economy ledger and recovery commands. Data a server cannot read is never overwritten: value moves are
  refused until it is sorted out.
- **Extensions:** add community DLLs to `kmh-extensions/` through the SDK ([EXTENSIONS.md](EXTENSIONS.md)).

**In-game video** (links, and videos posted in any chat, converted into a format every game plays) needs `yt-dlp`,
`ffmpeg` and `ffprobe`, which belong to others and are fetched rather than shipped. Setup fetches them unless you say no;
otherwise run `Tools/get-media-tools.ps1` (or `.sh`), also published as `KMH-MediaTools-v1.4.1.zip`.

## Documentation and support

| | |
|:--|:--|
| [SETUP.txt](SETUP.txt) | Installing, updating, rolling back, panel hosts, every console command |
| [DOCKER.md](DOCKER.md) | Running in Docker: settings, ports, updates, backups |
| [Installer/HELP.md](Installer/HELP.md) | The Windows setup program, page by page |
| [CHANGELOG.md](CHANGELOG.md) | Every change, release by release |
| [PRIVACY.md](PRIVACY.md) | What each part keeps and shares; section 8 is for server owners |
| [SECURITY.md](SECURITY.md) | How to report a security problem privately |
| [EXTENSIONS.md](EXTENSIONS.md) | The server SDK for extensions |
| [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) | Third-party components and their licences |

**Need help?** Ask in the [Discord](https://discord.gg/gDwmsy7VVy) or open an
[issue](https://github.com/KNAPPE0/KMH-Server-Addon/issues). On the console, `kmh doctor` checks the whole server and
`kmh setup info` shows field by field what it sends to Colony Nexus Global. Please report security problems privately,
as [SECURITY.md](SECURITY.md) describes.

## Development and licensing

Colony Nexus is made by **KNAPPE0 & Esa — World Splice Studios**. The 1.4 series uses RimWorld Together; future
development is moving toward the Worldweave Engine.

Colony Nexus is source-available, not open source. You may run the official release and read the source for personal,
non-commercial study; modifying, forking or redistributing it needs written permission. Extensions that use the public
SDK are allowed under any licence (LICENSE section 7). Official container images may be copied, unmodified, into a
registry or cache you run privately to host servers for yourself, your household or your own organisation (section 8).

The RimWorld Together fixes listed in [REUSE-MANIFEST.md](REUSE-MANIFEST.md) may be reused, changed and shared in
non-commercial projects, crediting KNAPPE0 & Esa — World Splice Studios (section 10). That covers only the listed code,
only as released in v1.4.0.1. See [LICENSE](LICENSE).

RimWorld Together is a separate project by its own authors and is never bundled. Colony Nexus is not official and is not
endorsed by Ludeon.

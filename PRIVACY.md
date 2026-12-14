# Colony Nexus privacy policy

Last updated: 12 December 2026. Applies to Colony Nexus v1.4.0.1 (build rel-308), the release that makes Steam sign-in required, and later ones: the client mod, the server addon with its setup program, Colony Nexus Global and the official Colony Nexus servers.

## The short version

- **A Colony Nexus server must be registered with Colony Nexus Global before anyone can play on it.** Setup registers it as private by default, and a private server is never shown publicly. Listing it publicly is the owner's choice.
- **Playing on a Colony Nexus server needs a Colony Nexus account, signed in with Steam.** There is no way to play on one without it. The client mod's server browser shows the public server list without knowing who you are; only **Join** asks you to sign in. Linking Discord is optional.
- **Global Chat can be mirrored to the official Colony Nexus Discord channel** once that relay is switched on: what you write there is posted under your Colony Nexus username, and what Discord members write appears in Global Chat (section 5).
- **While you play, your game confirms your session to Colony Nexus Global.** This keeps player numbers, rankings and statistics honest. It cannot be turned off, and it is never shown to other players. Hiding your online status from friends does not stop it. Section 4 lists what it sends.
- **Diagnostics, report sharing, log sharing and public listing are optional.** You can turn each one off at any time, and Colony Nexus works without them.
- **No advertising, no analytics, no tracking across sites, no location detection, and nothing is sold.**
- **Community servers are run by their own owners,** who decide what their servers keep. Section 8 explains what that means for players and owners.

## At a glance: who sees what

| Who | What they can see |
|---|---|
| **Anyone (public)** | The Colony Nexus website and the in-game server browser: each publicly listed server's name, description, mod list, versions and player counts, and its leaderboards if its owner publishes them. Private servers are never shown. |
| **Colony Nexus Global (us)** | Your account (Steam ID, username), friends, direct messages and Global Chat; join tickets and the session check while you play; what each registered server sends (section 3). Never your save files. |
| **Everyone in Global Chat** | Your username and what you write there. |
| **The official Colony Nexus Discord channel** | Once the relay is on: your Colony Nexus username and what you write in Global Chat, readable by everyone who can read that channel. |
| **A community server's owner and staff** | Everything you send to their server, its chat and your IP address (section 8), and what their Discord bot posts. |
| **Other players on a server** | Your RimWorld Together name, chat, leaderboard statistics, and a Discord name linked there with a code. |

## 1. Who we are and what this covers

Colony Nexus is developed by KNAPPE0 & Esa — World Splice Studios ("we", "us"). We run Colony Nexus Global (`global.knappe0.games`) and the official Colony Nexus servers, and we decide how the data they receive is used.

This policy covers:

- the **setup program** (`Colony-Nexus-Server-Setup.exe`) and the setup wizard (`KMHServerAddon setup`);
- the **server addon** on any server;
- the **client mod** in RimWorld;
- **Colony Nexus Global**, including its website;
- the **official servers**.

A **community server** is run by its owner, not by us. That owner is responsible for what their server keeps and shares; section 8 is for them. RimWorld, RimWorld Together, Steam, Discord and GitHub have their own privacy policies.

## 2. The setup program and setup wizard

**Kept on your computer:**

| What | Where | How long |
|---|---|---|
| The list of servers you manage (folder, name, Windows service name) | `%LOCALAPPDATA%\Colony Nexus\Server Setup` | Until you remove the server from the list |
| Your appearance and "Show advanced settings" choices | Same folder, `preferences.json` | Until you delete it |
| Setup logs | Each server's `Logs` folder | Until you delete them |
| Your answers for one run (they can hold the join password or a Discord bot token) | A temporary file | Blanked and deleted when the run ends |

**Sent over the internet:** only downloads.

- The server package and the RimWorld Together server come from GitHub.
- The optional media tools come from GitHub (yt-dlp, FFmpeg) and, on Linux ARM only, from johnvansickle.com.
- Those sites see your IP address and a User-Agent naming the setup version.
- The setup program has no telemetry and never contacts Colony Nexus Global.

**What setup turns on:** nothing that shares data, unless you choose it.

- New servers start with the RimWorld Together server browser listing, RimWorld Together telemetry and UPnP all **off**.
- The Colony Nexus Global identity is **on** by default, because nobody can join an unregistered server. The server registers itself as private, unlisted, when it first starts. Listing it publicly is a separate choice.
- Setup never changes your firewall, router or Windows services on its own. The Windows service option, and its firewall rule for this server's program only, are created only when you tick them.

**Support report.** It is built only when you click **Support report**. It stays on your computer until you save or copy it, and you see the exact text first.

- It contains: your Windows version, display scale, free disk space, the server's version, ports and settings, and the end of the setup log.
- The end of the server log is included only if you tick that box.
- Before you see it, setup removes passwords, tokens, keys, IP addresses, folder paths, Steam IDs, e-mail addresses, long account numbers and your Windows user name.

## 3. The server addon

### Kept on the server

The server's owner keeps this data on their own computer. On an official server, that owner is us.

| What | Why | How long by default |
|---|---|---|
| RimWorld Together usernames, economy, guilds, mail, trades and sites | To run the game features | While the server keeps them. The trade ledger (who moved what to whom, kept as evidence for disputes): no time limit by default; the owner can set `LedgerRetentionDays` in `Maintenance.json`, at least 92 days. Finished trade records: the last 500. History: 3 months. Read mail: 30 days. |
| Server chat, guild chat and direct messages | To show recent chat | 100 messages per channel, up to 168 hours (the owner can set 1 to 720), and cleared each season |
| Chat in the server log | Moderation and troubleshooting | 14 days. **Direct-message text is never written to the log**, only that a message was sent. |
| IP addresses | Connection security, rate limits and bans | Logs: 14 days. Memory: up to 6 hours. The bans file: a permanent ban until it is removed; a ban with an end date until 30 days after it expires. |
| Log files | Troubleshooting | 12 files of up to 8 MB each, at most 14 days |
| Player reports | So staff can act on them | 300 reports or 90 days |
| Player statistics: colony and colonist names, colony wealth, kills, real hours played, active-play time | Leaderboards and Server Standings, which every player on that server can see | No time limit, until the owner removes the player |
| Which Colony Nexus Global id joined under which username, and when this server first saw that account's game running | To recognise signed-in players, and to rank only accounts that have played here | Up to 20,000 entries, oldest removed first |
| Discord links | Discord features. A link made with a code on the server shows that Discord name beside the player's name to everyone on that server, and its Discord bot's `!kmh-whois` tells anyone who asks | Until the player unlinks; a note that they declined stays |
| Backups of all of the above | Recovery | 12 backups of each kind (scheduled, at start, manual, before a reset, other); per-player snapshots for 14 days |
| A player's shared debug log | Troubleshooting, only if the owner turns on debug logging **and** the player agrees | 14 days |

### Sent from the server

**Colony Nexus Global.** A server must be registered before anyone can play on it. Until its owner registers it, it sends nothing. `kmh setup info` on the server console shows exactly what is sent, field by field.

- Once registered, public or private:
  - one registration with the server's name and public key;
  - a heartbeat every 60 seconds with the server's status, player counts and versions;
  - for each signed-in player, a random session tag taken from that player's join ticket, and two clocks (game time and played time) read from the save the player loaded or last uploaded. The save itself is never sent.
  - No player names are sent.
- When the server is listed publicly, also:
  - its listing details and mod list;
  - its leaderboards, but only if "publish leaderboards" is on. While it is off, the server sends one empty set per run,
    naming nobody, so the website stops showing what it published before.
- Only for a guild that an officer federates: activity counts, keyed by the players' Colony Nexus Global ids.
- **Optional, each off by default:**
  - forwarding a report to the developers, only when the player also chooses that;
  - diagnostic counts, when Global asks;
  - a live console session for the developers. This is used on official servers only.
- Colony Nexus Global sees the server's own IP address with every request. The server never sends it player IP addresses, save files or config files.

**Discord.** Only if the owner sets up a Discord bot. Depending on its settings, the bot can post:

- chat, with the speaker's name;
- if the owner turns on `RelayInGame`, in-game chat of players who are not signed in to Global Chat, to a world-chat channel (players signed in to Global post there themselves);
- join and leave announcements naming players;
- report summaries;
- a console feed, with IP addresses and secrets removed.

**Other services:**

- RimWorld Together's own server browser and telemetry, both off unless the owner turns them on.
- Image hosts the owner allows (Discord, Tenor, Giphy, Imgur, Reddit, Wikimedia, Steam) and YouTube, when players share media. These see the server's IP address.
- Third-party server extensions the owner installs. They receive player IP addresses.

## 4. The client mod

### Before you sign in

You need a Colony Nexus account, signed in with Steam, to play on a Colony Nexus server. Without one, the mod still does this:

- **Server list.** At the main menu the mod asks Colony Nexus Global for the public server list about once a minute, and keeps a live connection for updates. These requests carry no account or Steam ID; Global sees your IP address.
- **Preparing to join a server.** The mod may look up Workshop item details on Steam (item ids only) and the RimWorld Together release list on GitHub.
- **Discord status.** It is on by default and is shown only to people who can see your Discord status. It shows what you are doing and on which server, with no names, items or amounts. Turn it off in Mod settings, **Discord status**.
- **Steam "join game".** On a listed Colony Nexus server without a password, Steam friends can see a "join" option. Turning off Discord status turns this off too.
- **Chat images.** These load automatically from the host named in chat, which sees your IP address. Turn it off in Mod settings, **Load chat images automatically**.

### On a Colony Nexus server

The mod sends that server what its features need:

- trades, chat and the other features you use;
- a colony report every 2 minutes: colony and colonist names, traits, health, kills, wealth, real hours played and a save id;
- your active-play time, measured from whether you used the mouse or keyboard. It is not a record of what you typed.

The server shows parts of this on its leaderboards to every player there. There is no setting to stop the colony report; it feeds Server Standings.

### The three connections

| Connection | Carries | Protection |
|---|---|---|
| Your game to **Colony Nexus Global** | Sign-in, join tickets, the session check, friends, direct messages, Global Chat, the server list | HTTPS |
| Your game to the **RimWorld Together server** (its game port) | RimWorld Together's own traffic: login, saves, world, chat; Colony Nexus messages too when its own port is not used | RimWorld Together's own TCP connection, not encrypted by Colony Nexus |
| Your game to the server's **Colony Nexus port** (5099 by default) | Colony Nexus features (economy, guilds, chat and the rest), and videos the server prepared | Plain TCP, opened with a one-time token the server hands out over the RimWorld Together connection; videos over plain HTTP on the same port, by an unguessable link. Not TLS. |

A server owner can read what crosses the last two, as they can read everything their server keeps.

### Kept on your computer

| What | How long |
|---|---|
| Colony Nexus log files. They contain server addresses and your RimWorld Together username, but not the text of chat or mail (a chat link that failed to open can appear). | 10 files of up to 10 MB, 14 days |
| Copies of reports you sent | The newest 20; unsent ones for 30 days |
| Servers you have seen | 60 days or 100 servers |
| Video cache | 7 days or 2 GB |
| Your account link, `account.json`, readable only by your Windows user | Until you unlink or sign out |

### Reports and log sharing

- **Reports** are sent only when you press **Send**.
  - The screenshot and the diagnostics are ticked by default; untick them to leave them out.
  - **See what's sent** shows every character first.
  - You choose the recipients: this server's staff, the Colony Nexus developers, or both.
- **Diagnostics** contain:
  - your Windows and RimWorld versions, mod list, game errors, performance and Colony Nexus settings;
  - the last 300 Colony Nexus log lines;
  - your time-zone offset and game language.
  - Account tokens, your Windows user folder and your Windows user name are removed. IP addresses, server addresses and player names are **not** removed.
- **Log sharing.** A server can ask for your live log while you play. By default you are asked each time (Mod settings, **When a server asks for my log**).

### With your Colony Nexus account

You sign in with **Link Steam** in the Account window. Colony Nexus Global then receives and keeps:

| What | Why | Your controls |
|---|---|---|
| Your Steam ID (from Steam sign-in; Steam gives us nothing else) | To know it is you | Unlink, or Sign out everywhere |
| Your Colony Nexus username, and earlier usernames | To show your name to friends and in chat | Rename or release it |
| Online status and current server, every 60 seconds | So friends can see you | Who sees it and whether the server is shown: Account window, privacy settings. A private server is never shown. |
| **Session check**, while you are on a Colony Nexus server: which server, and every 60 seconds your game's time and played time, answering a random code Global sent | To count a session in player numbers, rankings and statistics only while a real game is running | **Required; no switch.** Never shown to friends or anyone else. Hiding your online status does not stop it. How Global judges it is not published, so that it keeps working. |
| **Steam friend matching**: the Steam IDs of your Steam friends, including friends who do not use Colony Nexus | To find friends who also play. **This is on by default.** | Account window, **Let my Steam friends find me on Colony Nexus**. Turning it off deletes the stored friend list and Steam-made friendships. |
| Friends, blocks, direct messages and Global chat | To deliver them | Friend requests and direct messages each have a privacy setting |
| Discord id, username and display name, if you link Discord | Discord features, on servers you approve one by one, and showing your Global Chat lines from the official Discord channel under your account | Unlink Discord, or revoke one server. Unlinking is refused while you are muted or banned in Global Chat (codes KMH-GCH-903 and KMH-GCH-904), so a ban cannot be walked around by posting from Discord as an unlinked member. |
| Join tickets: the server, the address you dialled, the server address your game actually reached, and your Steam ID | To prove to a server that you are you | Held for 15 minutes |
| Your current session: the server, when you joined, the session check above and its result | One session per account; the session check | Replaced when you join again; deleted 48 hours after you joined, once you have left |

## 5. Colony Nexus Global

| What | How long |
|---|---|
| Your account: Steam ID, username, username history and link records | While the account exists. There is no self-service deletion yet; ask us (section 7). |
| Sign-in tokens | Expire after 30 days unused or 180 days at most. The expired records are kept. |
| Online status | Shown for 3 minutes after the last update |
| Your current session and its session check (section 4) | Deleted 48 hours after you joined, once you have left. Only counts are kept, per server: verified, playing and away players. A public server shows them; a private server's are never shown. |
| Direct messages and Global chat | Kept. A moderator can hide a message; its text stays for moderation. |
| Reports sent to the developers | Deleted 90 days after they are resolved, and after 365 days at most |
| Reports about a server listing (with a weekly-changing code made from the reporter's IP address, not the address itself) | 180 days; evidence for an open case up to 730 days; closed cases 365 days |
| Server records, heartbeats and a server's last observed address | While the server is registered. Activity history: 90 days. |
| A live console session's lines (official servers only) | The newest 5,000 per session; cleared when that server restarts |
| Moderation and ban records | Kept, to keep bans working and decisions accountable |

**Official Global Chat relay to Discord.** Once we switch it on, Global relays Global Chat to and from one fixed channel on the official Colony Nexus Discord server; no server owner can point it elsewhere.

- **Global Chat to Discord:** each line's Colony Nexus username and text. Mentions, formatting and link previews are turned off. It is readable by everyone who can read that channel, under Discord's own rules and retention.
- **Discord to Global Chat:** a member's display name and text, and pictures or videos as Discord links, which stop working after about a day. A member who linked their Colony Nexus account appears as that account; anyone else is marked as an unverified Discord member. Bots and webhooks are never relayed. These lines are kept like any Global Chat line, with a record of which Discord message each came from so it is relayed only once.
- Lines are paced to Discord's limits. After a pause or outage, only lines from the last 15 minutes are carried across; older ones are not. Deleting a line on one side does not delete it on the other.

**Website.** It uses only the cookies needed to keep you signed in. It loads no analytics, no third-party scripts and no third-party fonts.

**IP addresses.** These are used for rate limiting in memory. The web server in front of Global may also record request addresses for security and troubleshooting.

## 6. Who else receives data

| Who | What | When |
|---|---|---|
| Valve (Steam) | Sign-in check; Workshop lookups; your Steam presence | When you link Steam, prepare a join, or play |
| Discord | Your activity status, through the Discord app on your PC; account linking; a server's bot posts; your Global Chat lines in the official channel (section 5) | When those features are on |
| GitHub | Your IP address, when downloading releases or the release list | During setup and join preparation |
| RimWorld Together | What its own mod and server send, under its own settings | Always, as part of RimWorld Together |
| Image hosts and YouTube | Your IP address (client) or the server's IP address (server) | When chat media loads |
| Community server owners | What you send to their server (section 4) | When you play there |

We do not sell data, share it for advertising, or work out your location from your IP address.

## 7. Your choices and rights

**Switches.**

| Switch | Where |
|---|---|
| Discord status, chat images, log sharing | RimWorld, Mod settings, Colony Nexus |
| Online status, server shown, friend requests, direct messages, Steam friend matching | Colony Nexus Account window, privacy settings |
| The session check | No switch: it runs whenever you play on a Colony Nexus server |
| Unlink this PC, Sign out everywhere, release username, unlink Discord (not while muted or banned in Global Chat) | Colony Nexus Account window |
| How long the trade ledger is kept (server owners) | `LedgerRetentionDays` in `KMH-Data/Config/Maintenance.json`: 0 keeps it, any other value is at least 92 days |
| Everything a server sends to Global | Server console: `kmh setup info` shows it; `kmh global disable` stops all of it |
| Listing, telemetry, the Global identity, shortcuts and the Windows service | The setup program: **Change settings...**, **Windows service...**, **Shortcuts and logon start...** |

**Your rights.** Depending on where you live, you can ask us:

- for a copy of your data;
- to correct it or delete it;
- to send it to you in a portable form;
- to stop using it for a purpose you object to.

**How to ask.**

- Use the in-game report window and choose **Colony Nexus developers**, or open an issue on the Colony Nexus GitHub repository.
- In a GitHub issue, say only that you have a privacy request. GitHub issues are public, so do not write personal details there. We will reply with a private way to continue.
- We answer within one month, and tell you if we need longer and why.
- Account deletion and export are not built into Colony Nexus yet, so we handle these requests by hand.
- If we cannot do something, for example because a ban record must stay to keep a ban working, we tell you why.

**Data on a community server** is held by that server's owner. Ask them; we cannot reach it.

You can also complain to the data protection authority where you live.

## 8. Community servers

**For players.** A community server's owner can read everything that server keeps (section 3). That includes chat (server, guild and direct messages on that server), trades, statistics, IP addresses, and anything their Discord bot posts. They do not see your Steam ID, your Global Chat or your direct messages through Global. Their own rules apply.

**For server owners.** You decide what your server keeps and shares.

- A server open to the public is usually not a "purely personal" activity under data protection law, so these rules can apply to you as a server owner.
- Tell your players what you keep and share. You may link to or reuse this policy where it matches your server.
- Keep only what you need:
  - shorten chat retention (`RetentionHours` in the chat settings);
  - limit the trade ledger (`LedgerRetentionDays`, at least 92 days); expired bans already leave the bans file 30 days after they end;
  - leave debug logging off;
  - post to Discord only what your community expects.
- If you run a Discord bot, Discord's developer terms apply to you.
- `kmh wipe-player <user> confirm` removes a player's economy, guild data, mail, sites, statistics and Discord link, after taking a backup. Chat, reports, bans, the trade ledger, logs and backups age out on their own schedules (section 3).
- `kmh setup info` lists everything your server sends to Colony Nexus Global.

## 9. Children

Colony Nexus is not made for children, and we do not knowingly collect data from them. If you believe a child has a Colony Nexus account, tell us (section 7) so we can remove it.

## 10. Security

- Connections to Colony Nexus Global use HTTPS. The connections to a game server (RimWorld Together's port and the Colony Nexus port) are not encrypted by Colony Nexus (section 4, "The three connections").
- On your PC, the account file is set to be readable only by your Windows user where Windows allows it. Global stores only a hash of each token.
- What setup downloads itself is checked before use: the Colony Nexus package and the RimWorld Together server against SHA-256 checksums pinned in setup and the download scripts; the media tools against the checksum list their publishers post beside them (MD5 only for the Linux ARM ffmpeg). A package you supply yourself is checked only when you give its checksum (`--sha256`) or a `SHA256SUMS` file lies beside it; otherwise setup shows its checksum for you to compare.
- Where the law requires it, we tell the authorities and the people affected about a breach.

[SECURITY.md](SECURITY.md) explains how to report a security problem.

## 11. Changes

When this policy changes, the date at the top changes, and the release notes (CHANGELOG.md) say what changed.

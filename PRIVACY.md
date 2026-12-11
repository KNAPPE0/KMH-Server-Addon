# Colony Nexus privacy policy

Last updated: 7 December 2026. Applies to the Colony Nexus release that makes Steam sign-in required, and later ones: the client mod, the server addon with its setup program, Colony Nexus Global and the official Colony Nexus servers.

## The short version

- **A Colony Nexus server must be registered with Colony Nexus Global before anyone can play on it.** Setup registers it as private by default, and a private server is never shown publicly. Listing it publicly is the owner's choice.
- **Playing on a Colony Nexus server needs a Colony Nexus account, signed in with Steam.** The client mod shows the public server list without knowing who you are. Linking Discord is optional.
- **While you play, your game confirms your session to Colony Nexus Global.** This keeps player numbers, rankings and statistics honest. It cannot be turned off, and it is never shown to other players. Hiding your online status from friends does not stop it. Section 4 lists what it sends.
- **Diagnostics, report sharing, log sharing and public listing are optional.** You can turn each one off at any time, and Colony Nexus works without them.
- **No advertising, no analytics, no tracking across sites, no location detection, and nothing is sold.**
- **Community servers are run by their own owners,** who decide what their servers keep. Section 8 explains what that means for players and owners.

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
| RimWorld Together usernames, economy, guilds, mail, trades and sites | To run the game features | While the server keeps them. The trade ledger has no time limit. History: 3 months. Read mail: 30 days. |
| Server chat, guild chat and direct messages | To show recent chat | 100 messages per channel, up to 168 hours (the owner can set 1 to 720), and cleared each season |
| Chat in the server log | Moderation and troubleshooting | 14 days. **Direct-message text is never written to the log**, only that a message was sent. |
| IP addresses | Connection security, rate limits and bans | Logs: 14 days. Memory: up to 6 hours. The bans file: until the ban is removed. |
| Log files | Troubleshooting | 12 files of up to 8 MB each, at most 14 days |
| Player reports | So staff can act on them | 300 reports or 90 days |
| Player statistics: colony and colonist names, colony wealth, kills, real hours played, active-play time | Leaderboards and Server Standings, which every player on that server can see | No time limit, until the owner removes the player |
| Which Colony Nexus Global id joined under which username, and when this server first saw that account's game running | To recognise signed-in players, and to rank only accounts that have played here | Up to 20,000 entries, oldest removed first |
| Discord links | Discord features. A link made with a code on the server shows that Discord name beside the player's name to everyone on that server, and its Discord bot's `!kmh-whois` tells anyone who asks | Until the player unlinks; a note that they declined stays |
| Backups of all of the above | Recovery | 12 backups; per-player snapshots for 14 days |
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
  - its leaderboards, but only if "publish leaderboards" is on.
- Only for a guild that an officer federates: activity counts, keyed by the players' Colony Nexus Global ids.
- **Optional, each off by default:**
  - forwarding a report to the developers, only when the player also chooses that;
  - diagnostic counts, when Global asks;
  - a live console session for the developers. This is used on official servers only.
- Colony Nexus Global sees the server's own IP address with every request. The server never sends it player IP addresses, save files or config files.

**Discord.** Only if the owner sets up a Discord bot. Depending on its settings, the bot can post:

- chat;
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
| Your Steam display name, sent to suggest a username | Only to suggest a name. Global does not store it. | — |
| Online status and current server, every 60 seconds | So friends can see you | Who sees it and whether the server is shown: Account window, privacy settings. A private server is never shown. |
| **Session check**, while you are on a Colony Nexus server: which server, and every 60 seconds your game's time and played time, answering a random code Global sent | To count a session in player numbers, rankings and statistics only while a real game is running | **Required; no switch.** Never shown to friends or anyone else. Hiding your online status does not stop it. How Global judges it is not published, so that it keeps working. |
| **Steam friend matching**: the Steam IDs of your Steam friends, including friends who do not use Colony Nexus | To find friends who also play. **This is on by default.** | Account window, **Let my Steam friends find me on Colony Nexus**. Turning it off deletes the stored friend list and Steam-made friendships. |
| Friends, blocks, direct messages and Global chat | To deliver them | Friend requests and direct messages each have a privacy setting |
| Discord id, username and display name, if you link Discord | Discord features, on servers you approve one by one | Unlink Discord, or revoke one server |
| Join tickets: the server, the address you dialled, and your Steam ID | To prove to a server that you are you | Held for 15 minutes |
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

**Website.** It uses only the cookies needed to keep you signed in. It loads no analytics, no third-party scripts and no third-party fonts.

**IP addresses.** These are used for rate limiting in memory. The web server in front of Global may also record request addresses for security and troubleshooting.

## 6. Who else receives data

| Who | What | When |
|---|---|---|
| Valve (Steam) | Sign-in check; Workshop lookups; your Steam presence | When you link Steam, prepare a join, or play |
| Discord | Your activity status, through the Discord app on your PC; account linking; a server's bot posts | When those features are on |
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
| Unlink this PC, Sign out everywhere, release username, unlink Discord | Colony Nexus Account window |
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

**For players.** A community server's owner can read everything that server keeps (section 3). That includes chat and IP addresses, and anything their Discord bot posts. Their own rules apply.

**For server owners.** You decide what your server keeps and shares.

- A server open to the public is usually not a "purely personal" activity under data protection law, so these rules can apply to you as a server owner.
- Tell your players what you keep and share. You may link to or reuse this policy where it matches your server.
- Keep only what you need:
  - shorten chat retention (`RetentionHours` in the chat settings);
  - leave debug logging off;
  - post to Discord only what your community expects.
- If you run a Discord bot, Discord's developer terms apply to you.
- `kmh wipe-player <user> confirm` removes a player's economy, guild data, mail, sites, statistics and Discord link, after taking a backup. Chat, reports, bans, logs and backups age out on their own schedules (section 3).
- `kmh setup info` lists everything your server sends to Colony Nexus Global.

## 9. Children

Colony Nexus is not made for children, and we do not knowingly collect data from them. If you believe a child has a Colony Nexus account, tell us (section 7) so we can remove it.

## 10. Security

- Connections to Colony Nexus Global use HTTPS.
- On your PC, the account file is set to be readable only by your Windows user where Windows allows it. Global stores only a hash of each token.
- Every package the setup program installs is checked against a SHA-256 checksum before use.
- Where the law requires it, we tell the authorities and the people affected about a breach.

[SECURITY.md](SECURITY.md) explains how to report a security problem.

## 11. Changes

When this policy changes, the date at the top changes, and the release notes (CHANGELOG.md) say what changed.

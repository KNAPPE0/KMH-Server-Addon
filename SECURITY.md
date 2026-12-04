# Security

## Reporting a vulnerability

If you find a security problem in Colony Nexus (the client mod, the server addon, its setup program, or Colony Nexus Global), please tell us privately first, so it can be fixed before it is used against players or servers.

- **Preferred:** GitHub's private vulnerability reporting on this repository: the **Security** tab, then **Report a vulnerability**. Only the repository's maintainers can read it.
- If that option is not available, send a short note through the in-game **Report a bug or idea** window that a security problem exists and how to reach you, without the details. The developers will reply with a private way to send them.

Please do not post the details in public issues, Discord channels or the Steam Workshop comments until a fix is released.

A useful report says which component and version (the setup window and every log show the version), what an attacker can do, and the steps to reproduce it. Never include real passwords, bot tokens or other people's data; a support report from the setup program already has them removed.

## What to expect

- We confirm that we received the report.
- We tell you whether we can reproduce it, and what we plan to do.
- A fix ships as a new version with its own number; the release notes say what was fixed. Tell us whether you want to be credited, and how.

Colony Nexus is a small project, so there is no fixed response time and no bug bounty.

## Supported versions

Only the newest release receives security fixes. Server owners should keep the server addon and the client mod on the same, newest release.

## Keeping a server safe

- Download Colony Nexus only from the official GitHub releases or the official Steam Workshop item, and check the release's SHA256SUMS. The setup program checks every package it uses against the checksum built into it.
- Treat the Discord bot token like a password. Setup stores it only in the server's own settings (KMH-Data/Config/Discord); the KMH_DISCORD_BOT_TOKEN environment variable keeps it off the disk entirely.
- Keep "This computer only" on while testing, and forward only the game port and the Colony Nexus port when the server goes public.
- Keep backups: the server backs up its data at every start, and the setup program can back up and restore the whole server.

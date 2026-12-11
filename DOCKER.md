# Colony Nexus in Docker

> Status: preview. Every release's image is built and tested before it is published, but Docker support is new; please report problems on the issue tracker.

The image `ghcr.io/knappe0/kmh-server-addon` runs a RimWorld Together server with the Colony Nexus server addon. It is built from the same verified Linux release package as the zips on the release page.

- **Platform:** Linux hosts with a 64-bit Intel or AMD processor (x86-64), the only ones this image is built and tested for. RimWorld Together also publishes ARM servers, but there is no ARM image yet.
- **Private by default:** no public listing and no telemetry until you turn them on. The server registers privately with Colony Nexus Global, never listed, because players sign in with Steam through it. [PRIVACY.md](PRIVACY.md) says what each one shares.
- **RimWorld Together is not inside the image.** Its licence does not allow that. At first start, setup downloads the official RimWorld Together server from its GitHub release and checks it against a pinned checksum. To start without internet, see "Offline first start".

## Quick start

```sh
docker run -d --name colony-nexus --restart unless-stopped \
  -p 25555:25555 -p 5099:5099 -v colony-nexus-data:/data \
  -e KMH_SERVER_NAME="My Colony Nexus Server" -e KMH_OWNER="YourRimWorldTogetherName" \
  --stop-signal SIGINT --stop-timeout 120 \
  ghcr.io/knappe0/kmh-server-addon:1.4.0
```

The first start sets the server up, which takes a few minutes. Follow it with `docker logs -f colony-nexus`. The container reports `healthy` once the server is running.

Players join at this computer's address on port 25555 in RimWorld Together. For players on the internet, forward TCP 25555 and 5099 on your router to this computer. Neither Docker nor this image changes your router or firewall rules for you.

## Docker Compose

1. Download `compose.yaml` and `.env.example` from the `docker` folder of the release.
2. Rename `.env.example` to `.env` and set `KMH_SERVER_NAME` and `KMH_OWNER`.
3. Run:

```sh
docker compose up -d
docker compose logs -f
```

`.env` explains every setting. Keep it private if it holds a password or a Discord bot token. For a password or bot token, you can use Docker secrets instead: set `KMH_SERVER_PASSWORD_FILE` or `KMH_DISCORD_BOT_TOKEN_FILE` to the secret's path.

## The server console

```sh
docker exec colony-nexus colony-nexus console kmh status
docker exec colony-nexus colony-nexus console kmh help
```

The command goes to the server console. The reply is printed, and it is also in `docker logs`.

## Settings, ports and storage

| What | Where |
|---|---|
| Game port (RimWorld Together) | TCP 25555 (`KMH_GAME_PORT`) |
| Colony Nexus port | TCP 5099 (`KMH_API_PORT`) |
| Everything the server keeps | The `/data` volume |
| Logs | `docker logs`, plus `/data/Logs` and `/data/KMH-Data/Debug` |

Use the same port number on the host and in the container. Players' games are told these numbers.

The `/data` volume holds everything:

- the server program;
- the world, players, economies and guilds;
- the Colony Nexus settings and server identity;
- extensions;
- logs and backups.

Back up that volume, and nothing else is needed.

**Changing settings.** The `KMH_` settings apply when the server is first set up. To change them later, run the setup wizard on the stopped server:

```sh
docker compose stop
docker compose run --rm colony-nexus setup configure
docker compose up -d
```

Many server settings can also be changed in game, or with `kmh config` in the console.

**What the server keeps, and for how long.** [PRIVACY.md](PRIVACY.md) section 3 lists it, with what you can change. Docker's own logs are capped by the compose file at 5 files of 10 MB.

## Updating

Pull the new image and recreate the container:

```sh
docker compose pull
docker compose up -d
```

At start the container sees that the image is newer than the server in `/data`. Setup then backs the server up and updates it; the world and your settings are kept.

- To update only when you choose, set `KMH_AUTO_UPDATE=false`.
- From this release on, players must sign in with Steam, and the server checks each join with Colony Nexus Global. A server that never registered admits nobody after the update: run `docker exec colony-nexus colony-nexus console kmh global private` once (privately, never listed), then `kmh global status` to check.
- To stay on one exact build, use a tag like `1.4.0.1-rel307`.

| Tag | Follows |
|---|---|
| `1.4.0.1-rel307` | One build, never changes |
| `1.4.0.1` | This version, never changes |
| `1.4.0` | Fixes to 1.4.0 (now 1.4.0.1) |
| `1.4` | 1.4.x releases |
| `latest` | Every stable release |

## Backups and rollback

**Automatic backups.** The server backs up its data at every start and every 6 hours, into `/data/KMH-Data-Backups`.

**A full backup**, with the server stopped:

```sh
docker compose stop
docker compose run --rm colony-nexus setup backup
docker compose up -d
```

**Undo the last update:**

1. Going back from 1.4.0.1 to an older release: first run `docker exec colony-nexus colony-nexus console kmh inspect transfers`. Older releases do not read that journal of gifts, trades and market payments, so roll back only once it lists nothing unsettled. The rollback stops while anything is, unless you add `-e KMH_ROLLBACK_UNSETTLED=true`.
2. Stop the server: `docker compose stop`.
3. Put the program files back: `docker compose run --rm colony-nexus rollback`. Add `-e KMH_ROLLBACK_DATA=true` to put the world back as it was before the update too.
4. Set `KMH_IMAGE_TAG` in `.env` to the tag you ran before.
5. Start it again: `docker compose up -d`.

**A setup backup:** `docker compose run --rm colony-nexus setup restore` lists the backups and puts one back. The current state is set aside first, never deleted.

## Moving an existing server into Docker

Set `KMH_GAME_PORT` and `KMH_API_PORT` in `.env` to the ports the old server used, so players reach it as before.

**From a Linux server:**

1. Stop the server and make a backup of its folder.
2. Create the volume, then copy the whole server folder into it and give it to the container's user:

```sh
docker volume create colony-nexus-data
docker run --rm --user 0 -v colony-nexus-data:/data -v /path/to/old/server:/old:ro \
  --entrypoint sh ghcr.io/knappe0/kmh-server-addon:1.4.0 -c 'cp -a /old/. /data/ && chown -R 10001:10001 /data'
```

3. Start the container. Setup backs the server up, then updates its program files to the image's version. The world and settings are kept.

**From a Windows server.** The program files differ, so only the data moves:

1. Start the container once with the same RimWorld version as the old server, so it sets up a fresh server. Then stop it: `docker compose stop`.
2. Stop the Windows server and make a backup of its folder.
3. Copy the Windows server folder to the Docker host (here `/path/to/windows-copy`). Then copy its `Assets`, `Configs`, `KMH-Data` and `kmh-extensions` folders over the fresh ones:

```sh
docker run --rm --user 0 -v colony-nexus-data:/data -v /path/to/windows-copy:/old:ro \
  --entrypoint sh ghcr.io/knappe0/kmh-server-addon:1.4.0 \
  -c 'for d in Assets Configs KMH-Data kmh-extensions; do [ -d "/old/$d" ] && cp -a "/old/$d" /data/; done; chown -R 10001:10001 /data'
```

4. Check it, then start it:

```sh
docker compose run --rm colony-nexus setup check
docker compose up -d
```

## Hosts

**Linux VPS or dedicated server.**

1. Install Docker Engine from your distribution or docker.com.
2. Use the Quick start or Docker Compose steps.
3. Open TCP 25555 and 5099 in the provider's firewall.

**Portainer.**

1. Go to Stacks, then Add stack, and paste `compose.yaml`.
2. Add the settings from `.env.example` under "Environment variables".
3. Deploy. The console works from the container's "Exec console" with `colony-nexus console kmh status`.

**Unraid.**

1. Go to Docker, then Add Container.
2. Repository: `ghcr.io/knappe0/kmh-server-addon:1.4.0`.
3. Add two TCP ports (25555, 5099) and a path, `/data` to a share folder such as `/mnt/user/appdata/colony-nexus`.
4. Add the `KMH_` variables you need.
5. Set Extra Parameters to `--stop-signal SIGINT --stop-timeout 120`.

The container runs as user 10001, so give the folder to that user first: `chown -R 10001:10001 /mnt/user/appdata/colony-nexus`.

**Synology (DSM 7.2 Container Manager, x86-64 models only).**

1. Create a project from `compose.yaml`.
2. Replace the named volume with a folder such as `/volume1/docker/colony-nexus:/data`.
3. Before starting, give that folder to user 10001, over SSH: `sudo chown -R 10001:10001 /volume1/docker/colony-nexus`.

## Offline first start

Download RimWorld Together's `Server-linux-x64.zip` for your version elsewhere. Then mount it read-only and point `KMH_RWT_ZIP` at it, for example `-v /path/Server-linux-x64.zip:/import/rwt.zip:ro -e KMH_RWT_ZIP=/import/rwt.zip`. Setup checks it against the same pinned checksum.

## Security notes

- The container runs as an ordinary user (10001). It needs no privileged mode, no extra capabilities and no Docker socket. The compose file also drops all capabilities and blocks privilege escalation.
- Nothing in the image holds a password, key or token. A password or bot token you set reaches the server through the environment or a secret file. Setup's answers file holds it only for the duration of setup, readable only by the container user.
- [SECURITY.md](SECURITY.md) says how to report a security problem.
- The image includes the licence, the reuse manifest, the third-party notices, the privacy policy and this guide in `/usr/share/doc/colony-nexus`.

## Licence

Colony Nexus is proprietary, under the [KMH Project Proprietary License](LICENSE). Its Section 8 lets you copy an official image, unmodified, into a container registry or cache that you run privately, and run it from there, to host servers for yourself, your household or your own organisation. You may give it tags of your own.

Section 10 of the licence lets anyone reuse the RimWorld Together fixes listed in `REUSE-MANIFEST.md` in non-commercial projects, with credit to KNAPPE0 & Esa — World Splice Studios. It covers source code from the v1.4.0.1 release only and does not change what you may do with the image.

You may not change the image, offer it to the public or to anyone outside your household or organisation, or use it commercially, unless KNAPPE0 gives you written permission. Third-party software in the image keeps its own licence, listed in `THIRD-PARTY-NOTICES.txt`. RimWorld Together is never part of the image.

## Troubleshooting

| Message | What to do |
|---|---|
| `/data is not writable by user 10001:10001` | Give the folder to that user (`chown -R 10001:10001 <folder>`), or run with `--user` set to the folder's owner |
| `This image runs on 64-bit Intel/AMD (x86-64) only` | Use an x86-64 host |
| `/tmp is mounted noexec` | Mount `/tmp` with `exec`, as `compose.yaml` does (`/tmp:exec,mode=1777,size=256m`), or drop the tmpfs mount |
| `KMH_MAX_PLAYERS must be a whole number...` (or another `KMH_` setting) | Fix that setting in `.env`, then `docker compose up -d` |
| `Setup stopped` | `/data/Logs/setup-*.log` says why. Nothing was deleted. |
| Unhealthy after the first start | `docker logs colony-nexus`. The first start needs internet access to GitHub, unless you use `KMH_RWT_ZIP`. |

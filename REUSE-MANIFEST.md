# Reuse manifest: Colony Nexus server v1.4.0.1

This file names the only source code in this repository that LICENSE Section 10 ("Limited Legacy Source Code
Reuse — Colony Nexus v1.4.0.1") opens for reuse. It applies to the files exactly as they are at the official
`v1.4.0.1` release tag. Nothing at any other tag or branch is designated, and nothing in this repository that is
not listed under "Designated" below is designated.

Under Section 10 you may copy, modify, incorporate and redistribute the designated code for non-commercial
purposes, provided you:
- keep the copyright and attribution notices;
- credit **KNAPPE0 & Esa — World Splice Studios** and keep individual contributor credits;
- link this repository and name the release (`v1.4.0.1`);
- include LICENSE Section 10 with what you redistribute and mark substantial changes;
- keep every third-party license obligation.

A suggested notice for reused code:

```
Based on Colony Nexus v1.4.0.1 by KNAPPE0 & Esa — World Splice Studios
(https://github.com/KNAPPE0/KMH-Server-Addon, tag v1.4.0.1), reused under
LICENSE Section 10. Modified: <what you changed>.
```

## Designated

Paths are relative to the repository root. "Whole class" means every member of that class as it is at the tag.
Where a designated class calls code that is not designated, the "Depends on" column says what it is; replace it
with your own code (a logger, a lock, a session check) when you reuse the class.

### `Source/SubProtocol/Patches/Patch_RwtServerState.cs`

| Class | What it fixes in RimWorld Together | Depends on (not designated) |
|---|---|---|
| `KmhRwtFiles`, `Patch_Serializer_AtomicFiles` | RWT rewrites user, colony, site, map-object and market files in place; a reader or a stop mid-write sees a cut-off file. Writes go to a temp file beside the real (link-resolved) Assets folder, on the same disk and outside RWT's listings, and are moved into place, with a Windows retry. | `Master.AssetsPath` (RWT) |
| `KmhRwtReads`, `Patch_RwtReads_SwapRetry`, `Patch_RwtReads_SwapRetryVoid` | RWT opens files without allowing a replace, so a read during another thread's swap fails and drops a player. Read-only RWT methods, found from their IL, are run again on a sharing violation. | — |
| `Patch_PM_Market_Lock`, `Patch_PM_Market_OwnRemove`, `Patch_PM_Market_Limit` | RWT's own market: two buyers could both take one listing; anyone could remove a listing; the listing limit counted the wrong key. | — |
| `Patch_RwtWorldLists_Lock` | A login serialised the road and river lists while another player's edit changed them. | — |
| `Patch_PM_Handshake_WaitForListener` | RWT stores a new connection's listener only after the listener's read task has started, so a handshake read first found none and the login was dropped. The handshake waits for it, at most 2 s. | — |
| `Patch_ServerNetwork_DropFromReplaced` | Packets from a session RWT already marked as closing (a late save from a replaced session) were applied. | `Patch_ServerNetwork_SkipUnloggedPeers.Leaving` (below), `JoinDiagnostics` |
| `Patch_PM_Chat_LeftAfterRejoin` | "X has left the server!" was broadcast for a player who had already rejoined. | `Patch_PM_Transfers_Journal.Live` (a live-session lookup; not designated) |
| `Patch_BackupManager_KeepUserArchives` | RWT keeps one reset archive per player and deletes it at the next reset, so a second reset lost the first rollback point. | — |

### `Source/SubProtocol/Patches/Patch_RwtWorldSync.cs`

| Class | What it fixes | Depends on (not designated) |
|---|---|---|
| `RwtPackets` | Finds RWT packet managers and paths by name across RWT releases. | — |
| `Patch_PM_WorldObject_Budget` | RWT dropped map-object packets arriving within 250 ms of each other without a word; replaced by a per-player budget. | `KmhRateWindow` |
| `Patch_PM_WorldObject_StampOwner`, `Patch_PM_WorldObject_SiteOwner` | Map-object records carried no owner, and any player could remove another's quest-site record. | `JoinDiagnostics`, `ServerLog` |
| `KmhRwtGhosts` (with its nested `Record`), `Patch_PM_Saves_ResetDropsSiteRecords` | Quest-site records of a reset player stayed for everyone ("ghosts"); they are moved aside, never deleted. **Excluded:** `KmhRwtGhosts.Command` (admin console wiring). | `ServerLog` |
| `Patch_PM_Sites_Workers` | A worker moved inside the site cooldown was refused after the client had already moved the pawn (lost or duplicated), and anyone could write any site's worker. | `JoinDiagnostics` |
| `Patch_PM_Map_AtomicWrite` | Map uploads were written in place, so a stop or full disk mid-write left a cut-off map that every raid then loaded. | `KmhPlayerSaves.WriteAtomically` (designated below) |
| `Patch_PM_Settlements_StaleMap` | RWT kept a removed colony's map, so a raid on the next colony on that tile loaded the previous owner's base. | — |

### `Source/SubProtocol/Patches/Patch_RwtWorldObjects.cs`

| Class | What it fixes | Depends on (not designated) |
|---|---|---|
| `Patch_PM_WorldObject_Steps`, `Patch_ResponseShortcut_NoWorldObjectKick` | RWT keys map-object records by tile alone and dropped a player for adding a held tile or removing a missing record, both caused by records it never cleans up. | `JoinDiagnostics`, `ServerLog` |

### `Source/SubProtocol/Patches/Patch_RwtJoinDiagnostics.cs`

| Class | What it fixes | Depends on (not designated) |
|---|---|---|
| `Patch_PM_WorldObject_KeepConnection` | RWT dropped the player on any error recording a map object. | `JoinDiagnostics` |
| `Patch_ServerNetwork_SkipUnloggedPeers` | A connection that never logged in (a port scan stuck mid-packet) made RWT throw while relaying or looking players up, which dropped the player who asked. | — |
| `Patch_PM_Settlements_StaleRemoval`, `Patch_PM_Settlements_OwnReAdd`, `Patch_PM_Map_OthersTile` | A player was dropped for a stale save re-removing a settlement, for re-adding their own settlement, or for a map upload on another player's tile. | `JoinDiagnostics` |
| `Patch_GuildManagerH_NoGuild` | On RWT 26.11.21.1, once any RWT guild existed, every player in no guild threw at login and was dropped. | — |

### `Source/Maintenance/KmhPlayerSaves.cs`

| Member | What it fixes | Depends on (not designated) |
|---|---|---|
| `KmhPlayerSaves.WriteAtomically`, `Patch_PM_Saves_ReceiveSave` | RWT overwrote a player's save in place; a full disk or a stop mid-write left a truncated save. **Excluded:** the transfer-journal calls: `KmhRwtTransfers.UploadStarted` in the prefix, and `Patch_PM_Transfers_Journal.OnSenderSaved`, `KmhRwtTransfers.OnSaved` and `KmhRwtTransfers.ServerCopyLoaded` in the postfix; and the session-evidence statements: in `WriteAtomically` the save-clock reads (`KmhGameplayEvidence.ReadClock`) and their hand-off to the postfix, and in the postfix the `TakeWrittenClocks` and `KmhGameplayEvidence.NoteSave` calls. | — |
| `KmhPlayerSaves.SaveAllBeforeStop`, `RequestSave`, `ForceSavePacket`, `NoteUpload`, `UploadedSince` | A server stop lost each player's play since their last upload; RWT's own force-save is requested first. | `ServerLog`, `Network.ServerClients` (RWT) |

## Not designated

Everything else in the repository, including in particular:

| Code | Why |
|---|---|
| `Features/Transfers/KmhRwtTransfers.cs`, `SubProtocol/Patches/Patch_PM_Transfers_Journal.cs` | Transaction journal and its persistence (protected). |
| The Colony Nexus sub-protocol (`SubProtocol/Kmh*`, `Patch_PM_Chat_Kmh*`) | Colony Nexus protocol and policy, not an RWT fix. |
| `SubProtocol/Patches/Patch_RwtLargePackets.cs` (both classes) | Security hardening and a Colony Nexus capability negotiation. |
| `JoinDiagnostics`, `Patch_PM_Mods_ModIdentity`, `Patch_PM_Login_DenyDiagnostics`, `Patch_Listener_DropDiagnostics` | Diagnostics and administration infrastructure. |
| `Persistence/`, `Diagnostics/`, `KmhRateWindow`, `KmhIlReader`, `KmhSafe` | Persistence, caching, logging and resource-management infrastructure. |
| Economy, Treasury, Marketplace, Guilds, Sites, Delivery, Leaderboards, Discord, Enforcement, Identity, Global (`Features/`) | Proprietary gameplay and services. |
| Steam sign-in, join tickets and session evidence: `Features/Enforcement/`, `Features/Global/` (with `KmhVerifiedPlayers`), `Features/PlayerStats/KmhGameplayEvidence.cs`, `KmhPlayerSaves.TakeWrittenClocks` and its fields, `RwtCompat.RemoteAddressOf`, and the handshake's `identity_required` and `session_nonce` | Authentication and population-integrity technology (proprietary). |
| Performance optimizations (picker, broadcast, layout and cache work) | Protected technology. |
| Branding, art, `Templates/`, installers, Docker files | Protected assets and packaging. |
| `KMH.Sdk.Server` | Already open to extension authors under LICENSE Section 7; Section 10 does not change it. |
| Colony Nexus v2.0.0, Worldweave Engine, Colony Nexus Global | Excluded by Section 10.5. |

## Audit

- **Authorship.** Every commit in this repository's history is by KNAPPE0. The designated v1.4.0.1 changes were
  made in the release workspace for the same owner. No outside contributions are included.
- **Third-party code.** None of the designated files contains code copied from RimWorld Together, RimWorld,
  Harmony or any other project. They call those projects' public types and methods by name at run time. RimWorld
  Together (CC BY-NC-ND 4.0) and Harmony (MIT) stay under their own licenses; Section 10 grants nothing over them,
  and you need them under their own terms to run the code.
- **Checked:** no license headers, "adapted from" or "copied from" notes in any designated file.

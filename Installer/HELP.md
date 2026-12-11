# Help and troubleshooting

Colony Nexus Server Setup installs, updates and looks after Colony Nexus servers on this computer. Players do not need it: they install Colony Nexus from the Steam Workshop.

## Getting started

1. Choose **Create a server** (or **New server...**). The recommended settings are filled in; give the server a name and choose **Install**.
2. Setup gets the Colony Nexus package and the RimWorld Together server, checks both against their published checksums, and only then unpacks them.
3. When it says the server is ready, choose **Start the server**. The server runs in its own window; press Ctrl+C in that window to stop it (it saves first).

Every player needs the same RimWorld version and the same RimWorld Together release as the server. The server's card in the main window shows the RimWorld version.

## Players cannot connect

- **On this computer:** join at 127.0.0.1 and the game port.
- **On your home network:** join at the address the server's card shows (for example 192.168.1.20) and the game port.
- **Over the internet:** your router must forward both ports (TCP), the game port and the Colony Nexus port, to this computer. Setup never changes your router. Players then join at your public address.
- **Windows Firewall:** the first time the server starts, Windows may ask whether to allow it; allow it on the networks your players use. A server set up as a Windows service can add its own firewall rule when you tick that option; the rule allows only this server's program and is removed with the service.
- **"This computer only"** (advanced settings) blocks everyone else on purpose. Untick it under **Change settings...**.
- Run **Check and repair**: it checks the ports, the files and the settings and says what to fix.

## Windows says the program is unrecognised

Setup is not code-signed, so SmartScreen may ask you to confirm ("More info", then "Run anyway"). Before you do, compare its checksum with the release's SHA256SUMS file. In PowerShell:

```
Get-FileHash .\Colony-Nexus-Server-Setup.exe -Algorithm SHA256
```

## A download failed

The window says why and offers **Try again**, **Choose package file...** and **Back to settings**, and keeps everything you typed. For an install without internet, put the server package (the -win-x64-selfcontained zip) and RimWorld Together's Server-win-x64.zip next to this program; setup uses them and downloads nothing. A file that does not match its checksum is never used.

## A port is already in use

Another program, often another server, already listens on that port. Stop the other server, or choose other ports under advanced settings. Setup suggests free ports for every new server.

## An update went wrong

- If an update stops part-way, setup puts the previous program files back by itself; the world, players and settings are not touched.
- **Undo the last update...** puts back the files the last update replaced, and can also put back the world as it was before the update.
- Undoing 1.4.0.1 stops while a gift, trade or market payment is still unsettled, because older versions cannot deliver it. Type `kmh inspect transfers` in the server console to see them; each settles as its players next play.
- **Restore a backup...** puts the whole server back as it was in a setup backup. The current state is set aside first, never deleted.

## Where things are

- **The server folder** holds the server, its world (Saves), Colony Nexus data (KMH-Data) and logs (Logs).
- **Backups** are in KMH-Data-Backups inside the server folder; setup's own backups are in KMH-Data-Backups\.setup.
- **Setup's list of servers and your appearance choice** are in %LOCALAPPDATA%\Colony Nexus\Server Setup. Removing a server from the list deletes nothing.

## Asking for help

**Support report...** makes a text file someone else can read to help you. Passwords, tokens and keys, network addresses, Steam and Discord ids, e-mail addresses and folder names are removed, and you see the whole report before you save it. Setup never sends it anywhere. The server log is included only if you tick it, because it can name players.

## Keyboard

- **F1** opens this help; **F5** refreshes the list; **Ctrl+N** creates a server.
- **Tab** and **Shift+Tab** move between controls; the arrow keys move in the list; **Delete** removes the selected server from the list (nothing is deleted).
- **Enter** confirms a dialog and **Esc** cancels it.

## Appearance

**Appearance** (top right) chooses Match Windows, Light or Dark. When Windows' high contrast mode is on, setup uses Windows' own colours. Text follows Windows' display scale and "Make text bigger" setting.

KMH media tools - yt-dlp, ffmpeg and ffprobe for the in-game video server
=========================================================================

Players can watch a video link, or a video posted or attached in any chat,
inside the game. The server converts a video their game could not play as
posted into one it can. Three programs do the actual work and KMH does not
ship them:

  yt-dlp   resolves the link
  ffmpeg   converts what comes back into something the game can play
  ffprobe  reads what a file really is (it comes with ffmpeg)

Miss one and the video server stays off. Nothing else changes - the rest
of KMH runs exactly as before, and the boot log tells you which one is missing.


Getting them
------------
Run the script for your platform:

  Windows   .\get-media-tools.ps1
  Linux     bash get-media-tools.sh   (a zip keeps no execute bit)

It downloads them into the Tools folder next to it and marks them executable.

These scripts also come with the server, already in the Tools folder beside
KMHServerAddon. Run them there and the binaries land where KMH looks. Run them
anywhere else and you will need to move the finished Tools folder next to
KMHServerAddon (or into KMH-Data) yourself.

Keeping yt-dlp current: YouTube changes often, and an old yt-dlp stops
fetching from it. 'KMHServerAddon setup check' replaces one older than 14 days
(ffmpeg is kept), or run the script with -YtDlpMaxDays 14 (Windows) or
YT_MAX_DAYS=14 (Linux). The Docker image does this at every start.

Restart the server afterwards. No config edit either way. If you already have
copies you would rather use, put the full path of each executable in HelperPath
and FfmpegPath, in the "Video" block of KMH-Data/Config/Media.json.


No internet on the server
-------------------------
Common enough on a locked-down host, and not a problem. Run the script on a
machine that does have internet, then move the Tools folder across however you
normally move files - SFTP, panel upload, a stick. Nothing reaches out again
once the binaries are in place.

Tell it which machine you are fetching for:

  .\get-media-tools.ps1 -Rid linux-arm64
  bash get-media-tools.sh linux-arm64


What it downloads
-----------------
  yt-dlp    github.com/yt-dlp/yt-dlp      - Unlicense (public domain)
  ffmpeg    github.com/BtbN/FFmpeg-Builds - LGPL build
            (32-bit ARM Linux comes from johnvansickle.com instead - that is
             where the current armhf static builds live. It publishes only an
             MD5 for its moving "release" build, so that download is checked
             against MD5 over HTTPS: enough to catch a broken download, not a
             deliberately swapped file. Fetch it yourself and compare if that
             matters to you.)

The LGPL ffmpeg is a choice, not an accident. A GPL build would carry its own
redistribution terms to whoever you hand the server to next, and KMH only ever
transcodes - none of the GPL-only pieces get used.

All three are somebody else's programs under somebody else's licence. The scripts
fetch the official builds and change nothing about them.

Watch out for one thing: there is no current 32-bit Windows ffmpeg from anyone,
so on win-x86 you get yt-dlp and the video server stays off.


Did it work?
------------
Restart and look for these:

  Video server: using yt-dlp.exe
  Video server: using ffmpeg.exe
  Video server: serving on the Colony Nexus transport port 5099 - no extra port to open.

That last line means there is nothing extra to open on the firewall: video
always shares the Colony Nexus transport port, so the API transport must be on.

Still says "off - yt-dlp and ffmpeg not found"? Then the binaries are somewhere
KMH does not look. It checks these, beside KMHServerAddon and then again inside
KMH-Data:

  the folder itself
  Tools, plus any folder inside Tools, plus that folder's bin
  bin
  any <folder>/bin

So unzipping an ffmpeg archive straight into Tools is fine - you do not have to
dig the binary out first. Dropping it loose in Tools is simpler still.

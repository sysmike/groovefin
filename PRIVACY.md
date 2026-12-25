# Privacy policy

Groovefin is a music player for your own [Jellyfin](https://jellyfin.org) server. It has no account
of its own, no telemetry, no ads and no analytics. The Groovefin project runs no server and receives
no data from the app.

## What Groovefin sends, and to whom

- **Your Jellyfin server.** Groovefin signs in to the server you enter and gets your music, covers
  and lyrics from it. It tells the server what you play, as every Jellyfin client does, so that the
  server can keep your play counts and "Recently played". Privacy mode (the button in the title bar)
  stops this reporting. Your server is run by you or by whoever gave you access to it; its own
  privacy rules apply there.
- **Your local network.** To find Jellyfin servers, the Servers page sends Jellyfin's discovery
  message to your local network. It does not leave your network.
- **GitHub.** The copy from GitHub asks GitHub's public API once a day whether a newer release is
  out. The request carries only the app's name and version. Turn it off in Settings → About. The
  copy from the Microsoft Store never does this: the Store updates it.
- **Discord.** Only if you turn on the Discord setting: Groovefin tells the Discord app on your PC
  what you play, and Discord shows it on your profile. Discord's privacy policy applies to that.
- **Links you open.** Links to Last.fm, MusicBrainz or GitHub open in your browser. Groovefin itself
  sends nothing to those sites.

## What Groovefin keeps on your PC

- Your server's address, your Jellyfin user name and the app's settings, in the app's local folder.
- The sign-in token from your server, in Windows Credential Manager. Groovefin does not keep your
  password.
- The queue, your play history for On repeat and the statistics, downloaded songs, cached covers
  and log files.

All of this stays on your PC. Signing out removes the token. Settings → Listening history clears
the play history. Uninstalling the Store or MSIX copy removes the app's local folder. The portable
ZIP keeps its data in `%LOCALAPPDATA%\Groovefin`: delete that folder yourself. Downloads in a folder
you chose yourself stay there.

## Children

Groovefin is a general-audience app and collects no data from anyone, children included.

## Changes and contact

Changes to this policy are made in this file, and its history shows every one of them. For
questions, open an issue at <https://github.com/sysmike/groovefin/issues>.

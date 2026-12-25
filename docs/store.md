# Microsoft Store

Groovefin's signed release goes through the Microsoft Store (#67, #386). The Store signs the package
itself, so it installs without Developer Mode and without SmartScreen warnings, and the Store
updates it. The GitHub release stays as it is: unsigned MSIX packages and the portable ZIPs.

The two copies are separate apps for Windows: the Store copy has the publisher Partner Center gave
it, the GitHub MSIX has `CN=Groovefin`. They do not upgrade each other and keep separate settings.
Someone who moves to the Store copy signs in again and can then uninstall the other one.

## One-time setup (maintainer)

1. Create a developer account at <https://storedeveloper.microsoft.com> as an individual. It is
   free. Microsoft checks your identity before you can submit; that can take a few days.
2. In [Partner Center](https://partner.microsoft.com/dashboard/apps-and-games/overview), choose
   **New product → MSIX or PWA app** and reserve the name **Groovefin**.
3. Open the app's **Product management → Product identity** page and copy three values into
   repository variables (**Settings → Secrets and variables → Actions → Variables**). They are not
   secret; every Store package shows them.

   | Product identity | Repository variable |
   |---|---|
   | `Package/Identity/Name` | `STORE_IDENTITY_NAME` |
   | `Package/Identity/Publisher` | `STORE_PUBLISHER` |
   | `Package/Properties/PublisherDisplayName` | `STORE_PUBLISHER_DISPLAY_NAME` |

## Each release

1. Tag a final release (`v1.0.0`, not `v1.0.0-beta6`): the Store has no pre-releases. The Store
   package is `1.0.0.0`; the Store keeps the fourth part for itself.
2. When the Release workflow is done, download its `store-bundle` artifact (kept for 30 days). It
   holds `Groovefin_1.0.0_Store.msixbundle`, unsigned, for x64 and ARM64.
3. In Partner Center, start a submission and upload the bundle on **Packages**. Partner Center
   checks the identity and the version before you can go on.
4. Submit. Certification usually takes one to three working days.

The bundle does not install outside the Store: it has the Store's publisher, but no signature yet.

## First submission

Partner Center asks for these once; later submissions copy them.

- **Pricing and availability:** free, all markets.
- **Properties:** category *Music*. Privacy policy URL:
  <https://github.com/sysmike/groovefin/blob/main/PRIVACY.md>. Website:
  <https://github.com/sysmike/groovefin>. Support contact: <https://github.com/sysmike/groovefin/issues>.
- **Age ratings:** the IARC questionnaire. Groovefin has no content of its own and no way for users
  to talk to each other; it plays music from the user's own server.
- **Restricted capability `runFullTrust`:** Partner Center asks why. Answer:
  *Groovefin is a WinUI 3 desktop app built with the Windows App SDK. Packaged desktop apps run with
  full trust; the app needs it for its notification area icon, the media keys and an in-process
  audio effect (the equalizer).*
- **Screenshots:** at least one PNG, 1366 × 768 or larger, for each language. The README's
  screenshot is WebP: take PNGs of Home, an album, the full-screen player and Settings.
- **Store listing**, in English (United States) and German (Germany):

### English (United States)

**Short description:** A native-looking Jellyfin music player for Windows 11.

**Description:**

> Groovefin plays the music on your own Jellyfin server, in an app that looks and feels like
> Windows 11.
>
> Browse albums, artists, genres, playlists and folders, search your library and keep favourites.
> Playback is gapless, with crossfade, even volume across songs and albums, a 10-band equalizer and
> synced lyrics. Download playlists and albums to listen offline.
>
> Groovefin fits into Windows: media keys and the Windows media controls, a full-screen player and
> a mini player, keyboard shortcuts, a notification area icon and a privacy mode that stops
> reporting what you play.
>
> You need a Jellyfin server (10.9 or later for lyrics). Groovefin is free and open source
> (GPL-3.0-or-later) and has no ads or telemetry.

**Features:** Gapless playback and crossfade · 10-band equalizer · Synced lyrics · Offline
downloads · Mini player and full-screen player · Media keys and keyboard shortcuts · Privacy mode

### German (Germany)

**Kurzbeschreibung:** Ein nativ wirkender Jellyfin-Musikplayer für Windows 11.

**Beschreibung:**

> Groovefin spielt die Musik auf deinem eigenen Jellyfin-Server ab, in einer App, die aussieht und
> sich anfühlt wie Windows 11.
>
> Durchstöbere Alben, Interpreten, Genres, Playlists und Ordner, durchsuche deine Bibliothek und
> merke dir Favoriten. Die Wiedergabe ist lückenlos, mit Überblendung, gleicher Lautstärke über
> Songs und Alben, einem 10-Band-Equalizer und synchronen Liedtexten. Lade Playlists und Alben
> herunter, um offline zu hören.
>
> Groovefin passt sich in Windows ein: Medientasten und die Windows-Mediensteuerung, ein
> Vollbild-Player und ein Mini-Player, Tastenkombinationen, ein Symbol im Infobereich und ein
> Privatmodus, der nicht meldet, was du hörst.
>
> Du brauchst einen Jellyfin-Server (für Liedtexte 10.9 oder neuer). Groovefin ist kostenlos und
> Open Source (GPL-3.0-or-later) und hat keine Werbung und keine Telemetrie.

**Funktionen:** Lückenlose Wiedergabe und Überblendung · 10-Band-Equalizer · Synchrone Liedtexte ·
Offline-Downloads · Mini-Player und Vollbild-Player · Medientasten und Tastenkombinationen ·
Privatmodus

## In the app

The Store copy finds out at start that the Store installed it (`AppPaths.IsFromStore`: the
package's signature kind is `Store`). It then never asks GitHub for a newer release, and Settings →
About has no update cards: the Store updates it.

# CI/CD

All automation runs on GitHub Actions. This page describes each workflow, its jobs, and the
variables and secrets it uses.

## Principles

- **Least privilege.** Every workflow sets `permissions: contents: read` at the top. A job gets more
  only when it needs it, and declares it on the job.
- **Pinned actions.** Third-party actions are pinned to a full commit SHA with a version comment
  (`uses: actions/checkout@<sha> # v7.0.1`). Dependabot keeps the SHAs current.
- **Superseded runs are cancelled.** PR runs share a `concurrency` group per PR. A new push cancels
  the old run. Runs on `main` are never cancelled.
- **Reproducible restores.** NuGet lock files (`packages.lock.json`) are committed. On GitHub Actions
  `RestoreLockedMode` is on (see `Directory.Build.props`), so restoring a dependency that is not in
  the lock file fails the build. After changing a package, run `dotnet restore` locally and commit
  the updated lock files.
- **SDK from `global.json`.** `actions/setup-dotnet` reads `global.json`
  (`rollForward: latestFeature`, so CI uses the newest .NET 10 SDK). The NuGet cache key is built
  from `Directory.Packages.props` and all `packages.lock.json` files.

## Runners

| Job type | Runner |
|---|---|
| Format, cross-platform tests | `ubuntu-latest` |
| Windows builds and packaging | `${{ vars.WINDOWS_RUNNER \|\| 'windows-2025' }}` |

To use a self-hosted Windows runner, set the repository variable `WINDOWS_RUNNER` to its label
(Settings → Secrets and variables → Actions → Variables). The workflow files do not change.

## `ci.yml`

Triggers: `pull_request`, `push` to `main`, manual (`workflow_dispatch`).

| Job | Runner | What it does |
|---|---|---|
| `format` | Ubuntu | `dotnet format Groovefin.sln --verify-no-changes`. Fails when code does not match `.editorconfig`. Fix locally with `dotnet format Groovefin.sln`. |
| `test-core` | Ubuntu | Builds and tests `Groovefin.CrossPlatform.slnf` (Core, Jellyfin and their tests) on Microsoft.Testing.Platform. Writes a TRX results table and a Cobertura coverage summary to the job summary, and uploads TRX + coverage as the `test-results` artifact (7 days). |
| `build-windows (x64)`, `build-windows (ARM64)` | Windows | Release build of the full solution for each platform, then packages `Groovefin.App`: an unsigned MSIX (`groovefin-msix-<platform>`) and an unpackaged, self-contained build (`WindowsPackageType=None`, `WindowsAppSDKSelfContained=true`, artifact `groovefin-unpackaged-<platform>`). Artifacts are kept for 7 days so every PR has a testable build; they are uploaded even when a later test fails, as long as the build itself worked. The x64 job then runs `Groovefin.Audio.Effects.Tests.exe`, which sends a tone through the NativeAOT equalizer effect with Media Foundation's transcoder and checks the level with the equalizer off, a band boosted, a band cut and the preamp lowered (#169). The same executable runs `MediaPlayerEngine` on a real `MediaPlayer` with a WAV file of a tone (#437): a file that plays must play or, without a sound card, fail only at the audio output (`0xC00D36FA`); a file that is not there must fail before that. After that it runs the smoke test `.github/scripts/Test-AppStarts.ps1` on the unpackaged app. It must log `Start-up took …` (window shown, session restored) within 30 seconds, and `Equalizer effect is available` (Windows can create the NativeAOT audio effect the manifest registers). It checks that the unpackaged app set up its app identity and that the shell resolves the ID `Groovefin` to the name Groovefin, which the media flyout shows instead of "Unknown application" (#271). It starts Groovefin a second time with a jump list entry's arguments (`--play-pause`): that start must end within 20 seconds with code 0, and the running app must log that it was started again with the command; the log must also show the jump list set with its three tasks (#406). Then, through UI Automation and against a small fake Jellyfin server on `127.0.0.1:8096`, which also answers Jellyfin's network discovery on `127.0.0.1:7359`, it checks that the Servers page found it and offers to add it (#405), adds the server, checks that the sign-in page warns that the plain HTTP server is not encrypted and that signing in asks first whether to send the password unencrypted (#293), signs in, checks that Groovefin asked the server whether the PC is in its home network, for the stream quality limit (#453), opens Home, Folders and Songs (#171; on Songs it checks that the titles start after the album's cover, #452), checks that the home page's random album shows its name as a link and a shuffle button for it, and that "Another album" changes it to the next album (#367), checks that its Recently played and Recently added rows grow their tiles to fill the page's width and that "Show all" opens the Albums page (#376), opens a song's info from its menu (right-click, else Shift+F10 or the Menu key) and checks that it shows the file's details (codec, bit depth, channels) under headings (#282), checks that the home page's album tiles have the cover buttons (#189), checks on Albums, Artists and Genres, and in an artist's albums grid (#263), that the tiles grow to fill their rows, so whole columns reach the right margin (#232); on Albums it sorts by name from A to Z and jumps to the letter A with the A–Z button and checks that the server was asked where A starts and that the focus is on the album it landed on (#390), then presses the view toggle that is already on (Grid view or List view) and checks that it stays on; the artist's 9 albums all show at once, in rows, without the grid scrolling (#263), opens an album and plays it (the fake server streams a generated WAV, #167), checks that its Last.fm link shows the site's icon before its name (#198), that its track list's column header looks like the Songs page's (a 36 px row, labels in normal case, #216, and a divider between its columns, read from the screen, #220), opens the mini player there and leaves it, checking that the album header ends where it did (#218), then follows the album's artist link to the artist page (#172), checks that its top tracks are as wide as its albums and have their hearts (#266), checks that its similar artists fill exactly one row, as many of the 16 as fit with the tiles grown to the right margin, and that their tiles exist before the page is scrolled to them (#264), goes back and forward with the mouse's X buttons and Alt+Left (#176), and follows the artist's genre link to the genre page, checks that its songs are as wide as its albums and have their hearts (#351), and goes back (#265), then scrolls the artist page to its end and checks that it is there again after going to the genre and back with Alt+Left, and after Alt+Right and Alt+Left once more (#284). With the mouse it then plays an album (checking that it is reported to the server, and not with the privacy mode button in the title bar on, #234), a genre (#191; then it switches the Genres page to List view and back and checks that the genres show as rows and then as cards again, #450) and an artist from the buttons on their tiles and a song from an album's songs popup, and checks that none of them also opens the album or artist page (#185), and that the buttons go again once the pointer has left the round artist image, through a corner and after a quick sweep into the gap beside the circle (#187), and that the clicked play button then gives its focus to the tile (#236). With a sound card the position must move and no track may fail. GitHub's runners have none, so there the stream must get past the equalizer effect and fail only at the audio output (`0xC00D36FA`). Either way the log must not show an exception from .NET code inside Media Foundation (`0x8013xxxx`) or the engine taking the effect out, opens Favourites and selects its tabs one after another, checking that each shows its own list (#202) and that its songs are a table like a playlist's, with the titles after the cover and the titles and albums under their column headers (#359), opens On repeat, which has no songs on the runner and says so (#251), opens the statistics with the title bar's Statistics button, between privacy mode and Settings, and checks that the button is then checked, that Year and All time show their periods with no plays yet, that the checked button returns to On repeat and that Ctrl+I opens them again (#382), opens Mixes, which has none yet, makes one with New mix (only a name typed in the editor) and checks that the mix opens with the fake server's two songs, each with its album's cover before the title and the title under the Title label (#451), and is then listed on Mixes (#401), switches the Playlists page to List view and checks that the playlists show as rows (#449), opens a playlist from its row and checks that its tracks are a table like the album's: Title, Artist and Album labels in the header, each row's album under its label, its title after the album's cover and under the Title label (#262), and a divider between the columns (#245), shows it in reverse order with its button, last track first and still numbered as in the playlist, and in order again (#267), selects its second entry as well with a real Ctrl+click and checks that its menu, opened with a right-click and again with Shift+F10, then acts on both (Remove from playlist, Play now, Add to queue and favourites, but no moves and no Play from one entry) that adding both to their own playlist through the menu asks first, because they are in it already, and that Cancel sends nothing to the server (#312), that removing both asks first too and Cancel keeps them, on the server and selected (#319), and that Esc clears the selection (#295), sets the playlist's heart and checks that it then shows in the navigation pane, named, with its track count as details (#299) and after the sections, that it is selected on its own page and not on the search page, that Play in its menu there plays its first track without opening it (#315; the play button on its cover runs the same code, and the test does not point at the item to show it, because WinUI on the runner then logs "Unspecified error" while the window resizes later, which it does not on a PC), and that it is selected again after going back with the title bar's Back button (#301), that the Playlists item no longer expands, that its menu (Shift+F10) has Play, and Move up and Move down, both disabled for the only favourite (#306), and that it leaves the pane when the heart is cleared (#297), opens Settings with the title bar's Settings button and checks that the button is then checked and that the navigation pane has no Settings item (#254), checks that the Keyboard shortcuts link at the top of the page scrolls the page down to that section and moves the focus onto one of its settings, on screen (#404), checks that it shows the Discord setting (hidden in a build without the Discord application ID, #160), and the output device setting (#389), turns on the Playlists download and checks that both songs of the fake playlist arrive as their original files (`/Audio/{id}/stream?static=true`) with the index in the user's download folder, opens the Downloads page from its card there and checks that it lists the playlist with its Remove button and the space used (#388), turns on Work offline with its title bar button and checks that Albums then asks the server for no albums and shows the downloaded playlist's album alone, that the notice saying so sits above the page without covering its heading (#489), and the server's albums again once it is turned off (#400), opens Settings with Ctrl+, and checks that turning the download off deletes them (#327), opens Album 1 from Home and checks that its page's Download toggle downloads its two songs without sending a favourite to the server, and that turning it off deletes them (#387), opens Settings with Ctrl+, again, checks that Start with Windows writes the user's Run entry with `--startup` and deletes it again (#395), expands the equalizer and checks that its band sliders draw something (not one flat colour, #165), turns the equalizer on and checks that playback goes on, gives a keyboard shortcut new keys in the change dialog and resets them (#68), hides Genres in the navigation pane settings and checks that it leaves the pane and comes back when shown again, then moves it above Songs with its arrow and back, checking the pane's order (#255), opens the mini player with Ctrl+M and checks that its client area opens at 420 × 140 (read with `GetClientRect`: the window's bounds also count the invisible resize borders, #222), that its seek bar sits between the transport buttons and the button back to the full window (#406) and that it resizes up to 720 × 200 at most (#181, #183), goes to Albums, where the Settings button is not checked, and opens Settings with Ctrl+, (#254), checks that the checked Settings button then closes it again, back to Albums and unchecked, and later does the same from the Servers page, past Settings (#357), where the page no longer offers the fake server it has added (#405), shrinks the full window far below its minimum and checks that its client area stops at 860 × 600 and that, with the queue open, every button of the title bar, the now playing bar and the queue is whole inside it, the bar's without overlapping (#241), and closes the window. After the clean exit it starts Groovefin twice more as Windows would at sign-in (`--startup`), with Start minimized and Keep playing when the window is closed on (#395): without the notification area icon the window must open minimized and closing it must quit with code 0; with the icon no window may show, a plain start must bring it back, and closing it must hide it while Groovefin keeps running. A screenshot of the settings page is uploaded as `smoke-test-screenshots`; on a manual run (`workflow_dispatch`) it is also printed into the log as base64. On each page it opens (servers, sign-in and its unencrypted-connection dialog, Home, Folders, Songs, an album, an artist, Albums, Genres, Artists, Favourites, On repeat, the statistics, Mixes, the mix editor, a mix, a playlist, the playlist with two entries selected, the question about songs already in a playlist, the question before removing songs from it, the playlist as a favourite in the navigation pane, Settings, and the Downloads page), and with the queue, the lyrics (each opened and closed with its shortcut, the page as wide beside either, #239), the full-screen player (opened and closed with its shortcut; with the queue open in it, the queue must reach the top of the screen, #291, and take half the window, #454), the navigation pane settings expanded (the page scrolled to its top and then to the switch, and scanned once it has stopped moving, so every run scans the same area, #285), the shortcut dialog, a song's info and the mini player open, it runs `tools/Groovefin.AccessibilityScan`, which checks the window with the [Axe.Windows](https://github.com/microsoft/axe-windows) rules, the automated checks of Accessibility Insights FastPass (#51). Each error is printed with the element it was found on; pages with errors also get an `.a11ytest` file in the `accessibility-scans` artifact, which opens in Accessibility Insights for Windows. The test fails at the end if any page had errors. On Home, an album, an artist, Albums, Favourites, the statistics and Settings it also walks the tab order: Tab from the focused element until focus comes back. Every stop must have a name and a place on screen, Tab must not get stuck, and each part of the window (title bar, search box, privacy mode button, Work offline button, Statistics button, Settings button, navigation, page, now playing bar; the page and the bar are found by their landmarks) must be one run of stops; the order is printed to the log. Two errors on elements the Windows App SDK and WinUI create are printed as ignored instead: the hidden Minimize and Maximize buttons of the mini player's title bar (no bounds, not marked offscreen) and a popup host's input pane (exactly its container's size). The app cannot change either. Errors on an element without a control type, which went away while the scan read it (as the queue panel's can just before the lyrics are scanned), are printed as ignored too (#321). It fails if the app exits too early, logs an unhandled exception, or does not exit with code 0 after the window is closed. The test sets `GROOVEFIN_CRASH_ON_XAML_ERROR=1`: a XAML error from native code (a `COMException` without a managed stack, such as the random "Unspecified error" while the window resizes) then ends the app instead of being reported, with a stowed exception that keeps where it came from (#329). Before the test, `.github/scripts/Crash-Dumps.ps1 -Enable` makes Windows Error Reporting write a full dump of `Groovefin.exe` when it crashes; when the test fails, `-Analyze` prints each dump's `!analyze -v` with `cdb` (symbols from Microsoft's symbol server and the app's folder), and the dumps are uploaded as `crash-dumps`. The Release workflow's smoke test does the same. It prints how long each shutdown step took; a step the app skipped after its time limit becomes a warning, a step that failed fails the test (#230), and if the app is still running 20 seconds after closing, the managed stacks of all its threads are printed (`dotnet-stack`, #206). It then prints `%LOCALAPPDATA%\Groovefin\startup-error.log`, which lists every thrown exception because the test sets `GROOVEFIN_TRACE_EXCEPTIONS=1`, plus the app log, the fake server's requests and the Windows error events. |

The unpackaged publish first deletes the App project's `bin` and `obj` folders for the platform. The
MSIX build leaves a `resources.pri` without the Windows App SDK's own resources (packages get them
from the runtime package), and an incremental publish would reuse it, so the unpackaged app could not
find its theme resources and crashed on start (#133).

If the Windows build fails, every MSBuild error (including XAML compiler `WMC…` errors, which the
default problem matcher misses) is also reported as an annotation on the check run, so the cause is
visible in the PR's *Checks* tab and through the API without opening the raw log.

The status check names `format`, `test-core`, `build-windows (x64)` and `build-windows (ARM64)` are
the required checks for `main` (see [contributing.md](contributing.md#branch-protection-for-main)).

### Running the same checks locally

```sh
dotnet format Groovefin.sln --verify-no-changes
dotnet test --solution Groovefin.CrossPlatform.slnf -c Release \
  --report-xunit-trx --coverage --coverage-output-format cobertura \
  --coverage-settings "$PWD/tests/coverage.config"
```

`--coverage-settings` needs an absolute path, because each test application resolves it from its
own working directory.

The accessibility scan runs on Windows against a running Groovefin (any build), with its process id:

```powershell
dotnet run --project tools/Groovefin.AccessibilityScan -- (Get-Process Groovefin).Id home $env:TEMP\a11y
```

## `codeql.yml`

Triggers: `pull_request`, `push` to `main`, weekly (Monday 03:27 UTC), manual.

CodeQL analyses C# with the `security-and-quality` query suite. It uses `build-mode: manual` and
traces a Release x64 build of the full solution on the Windows runner, so the WinUI project is
analysed too. Before the upload, `.github/scripts/Remove-GeneratedResults.ps1` removes the results located in
`obj/`: code from source generators and the XAML compiler, which Groovefin cannot change (#343). Results appear
under Security → Code scanning. A PR must not add new alerts.

The job needs `security-events: write` to upload results; everything else is read-only.

## `release.yml`

Triggers: a pushed tag `v*.*.*` (`v1.2.0`, `v1.3.0-beta.1`). Manual runs (`workflow_dispatch`) and
pull requests that change `release.yml` or `.github/scripts/*.ps1` are dry runs: they build, sign
and checksum everything as artifacts but publish no release (pull requests also skip the
attestations).

| Job | Runner | What it does |
|---|---|---|
| `test` | Ubuntu | Builds `Groovefin.CrossPlatform.slnf` and runs its unit tests, as `test-core` does in CI. The builds wait for it, so a tag on a commit whose tests fail releases nothing (#437). |
| `build (x64)`, `build (ARM64)` | Windows | Builds the MSIX and the unpackaged, self-contained app for the platform, the same way as CI. Zips the unpackaged app and signs the MSIX (if the certificate is set). Artifact `release-<platform>`. For a final release and a dry run it also builds the MSIX for the Microsoft Store (`-p:GroovefinStore=true`, unsigned, with the identity from the `STORE_*` variables; a dry run as `0.0.0`). Artifact `store-msix-<platform>`. |
| `bundle` | Windows | Combines both MSIX into one `.msixbundle` with `.github/scripts/New-Bundle.ps1` (`makeappx`) and signs it. Artifact `release-bundle`. Bundles the Store packages the same way, unsigned, into `Groovefin_<version>_Store.msixbundle`: artifact `store-bundle`, kept for 30 days (7 for a dry run), to upload in Partner Center ([store.md](store.md)). It is not part of the GitHub release. |
| `publish` | Ubuntu | Writes `SHA256SUMS.txt`, creates build provenance attestations for every package, and (tag only) runs `gh release create --generate-notes`. A tag with a pre-release part (`-beta.1`) becomes a pre-release. |

Release files for `v1.2.0`:

| File | What |
|---|---|
| `Groovefin_1.2.0.msixbundle` | Installer for both architectures (recommended) |
| `Groovefin_1.2.0_x64.msix`, `Groovefin_1.2.0_ARM64.msix` | Installer for one architecture |
| `Groovefin_1.2.0_x64_unpackaged.zip`, `Groovefin_1.2.0_ARM64_unpackaged.zip` | Portable app; extract and run `Groovefin.exe` |
| `SHA256SUMS.txt` | Checksums of all files |

The MSIX packages need the Windows App Runtime (a framework package from Microsoft) on the PC. The
unpackaged ZIPs are self-contained and need nothing installed.

Verify a download with `gh attestation verify <file> --repo sysmike/groovefin`.

**Runtime patch level (#432).** The unpackaged ZIP and the NativeAOT audio effect carry the .NET
runtime of the SDK that built them. `global.json` rolls forward to the newest installed 10.0 SDK, and
`setup-dotnet` installs the newest one, so a release gets the patch level of its build day; the release
notes name the SDK. A released package never gets a newer runtime by itself: after a .NET security
advisory that affects the app, publish a new patch release (`v1.2.1`) from the same code. An old tag
may no longer build once NuGet's audit knows an advisory for its compiler package (`NU1903`); build
it with the newest SDK instead of turning the audit off.

**Signing.** The jobs decode `SIGNING_CERT_PFX_BASE64` to a file in the runner's temp folder, sign
with `.github/scripts/Sign-Package.ps1` (signtool, SHA-256, RFC 3161 timestamp) and delete the file
in an `always()` step. Without the secret the workflow still runs: it publishes unsigned packages,
adds a warning annotation, and the release notes say that the packages are unsigned.
`Sign-Package.ps1` is the only place that knows how to sign, so moving to Azure Artifact Signing
means replacing that script and the certificate steps.

The certificate subject must be the Publisher in `Package.appxmanifest` (`CN=Groovefin`). A
self-signed certificate for testing (users must trust it before they can install):

```powershell
$cert = New-SelfSignedCertificate -Type CodeSigningCert -Subject 'CN=Groovefin' `
  -CertStoreLocation Cert:\CurrentUser\My -NotAfter (Get-Date).AddYears(3)
$password = Read-Host -AsSecureString 'PFX password'
Export-PfxCertificate -Cert $cert -FilePath groovefin.pfx -Password $password
[Convert]::ToBase64String([IO.File]::ReadAllBytes('groovefin.pfx')) | Set-Clipboard
```

Paste the clipboard into the `SIGNING_CERT_PFX_BASE64` secret and the password into
`SIGNING_CERT_PASSWORD`. Then delete `groovefin.pfx`.

## Dependabot

`.github/dependabot.yml` checks every Monday:

| Ecosystem | What | Grouping | Labels |
|---|---|---|---|
| `nuget` | `Directory.Packages.props`, lock files, `.config/dotnet-tools.json` | minor + patch in one PR (`nuget-minor-patch`); majors separately | `dependencies`, `type:chore` |
| `github-actions` | Pinned action SHAs in `.github/workflows` | minor + patch in one PR (`actions-minor-patch`) | `dependencies`, `area:ci` |

Dependabot PRs run the normal CI. Merge them like any other PR once green.
### Testing a PR build

- **Unpackaged:** download `groovefin-unpackaged-<platform>`, extract it and run `Groovefin.exe`.
- **MSIX:** the CI package is unsigned. Install it in a PowerShell window started as administrator
  with Developer Mode on: `Add-AppxPackage -AllowUnsigned .\Groovefin_*.msix`.

## Versioning

Versions come from git tags via [MinVer](https://github.com/adamralph/minver) (a global package
reference in `Directory.Packages.props`, tag prefix `v`).

| Situation | Version |
|---|---|
| Commit tagged `v1.2.0` | `1.2.0` |
| Commit tagged `v0.3.0-beta.1` | `0.3.0-beta.1` |
| 5 commits after `v1.2.0` | `1.2.1-alpha.0.5` |
| No tag yet | `0.0.0-alpha.0.<height>` |

- `InformationalVersion` is `<version>+<commit SHA>`. The About page shows the version and the
  short SHA (`AppVersion` in Core).
- `Package.appxmanifest` keeps `0.0.0.0` in source. At build time `Directory.Build.targets` writes
  a copy to `obj/` with a numeric four-part version and packages that copy. Windows refuses to
  install a package whose version it already has with other contents, so the fourth part carries the
  pre-release, and each release upgrades the one before it in place:

  | Version | MSIX version |
  |---|---|
  | `1.2.0-alpha.0.5` | `1.2.0.10005` (10000 + number × 100 + commits since the tag) |
  | `1.2.0-beta9` | `1.2.0.20900` |
  | `1.2.0-rc.1` | `1.2.0.30100` |
  | `1.2.0` | `1.2.0.65535` (above all of its pre-releases) |

  The number and the commit count are capped at 99 each. The bundle gets the version of its packages.

  A package for the Microsoft Store is built with `-p:GroovefinStore=true` and gets `1.2.0.0` (#67): the
  Store keeps the fourth part for itself. That build fails for a pre-release, whose version would be the
  same as its final release's; Store users get final releases only. The Store signs the package as its
  own publisher, so Windows takes it for another app than the one from GitHub: the two never upgrade
  each other, and their versions need not line up. The Release workflow builds it for final releases;
  see [store.md](store.md).
- MinVer needs the full history. Every CI checkout uses `fetch-depth: 0`. In a shallow clone the
  version falls back to `0.0.0-alpha.0`.

To release, push a tag: `git tag v0.1.0 && git push origin v0.1.0` (see [`release.yml`](#releaseyml)).

## Variables and secrets

| Name | Kind | Used by | Purpose |
|---|---|---|---|
| `WINDOWS_RUNNER` | Repository variable (optional) | Windows jobs | Runner label override. Default `windows-2025`. |
| `SIGNING_CERT_PFX_BASE64` | Repository secret | `release.yml` | Base64-encoded PFX for MSIX signing. |
| `SIGNING_CERT_PASSWORD` | Repository secret | `release.yml` | Password of the PFX. |
| `STORE_IDENTITY_NAME`, `STORE_PUBLISHER`, `STORE_PUBLISHER_DISPLAY_NAME` | Repository variables | `release.yml` | The Store package's identity from Partner Center's Product identity page ([store.md](store.md)). Without them the Store package keeps the manifest's identity, with a warning, and Partner Center refuses it. |

The Jellyfin test variables (`JELLYFIN_TEST_URL`, `JELLYFIN_TEST_USER`, `JELLYFIN_TEST_PASSWORD`) are
for local integration testing only. They are never used in CI.

<#
.SYNOPSIS
Starts Groovefin and checks that it finishes starting: the window is shown and the app logs its
"Start-up took ..." line. Then it goes through the first run with UI Automation against a small fake
Jellyfin server: it adds the server, signs in, shows the home page, opens the folders and settings pages
and closes the window. Fails if the app exits too early, does not finish starting in time, cannot create
the equalizer effect, logs an unhandled exception, or does not exit cleanly after the window is closed.

.DESCRIPTION
On failure it prints the start-up error file, the end of the app's log and the latest error events
from the Windows Application log. Either way it closes the app again. The runner must be a clean
profile: the server page only shows on the first run.

The fake server answers the server information and sign-in requests, and returns three albums for
every item query, so the home page shows its lists.
#>
param(
    [Parameter(Mandatory)]
    [string] $Path,

    [int] $Seconds = 30,

    [int] $Port = 8096,

    # Where screenshots of checked pages go (uploaded by CI); none when empty.
    [string] $ScreenshotDir = '',

    # Groovefin.AccessibilityScan.exe (tools/): scans each page with the Axe.Windows rules, the automated
    # checks of Accessibility Insights FastPass (#51). No scans when empty.
    [string] $AccessibilityScanner = '',

    # Where the scans write .a11ytest files for pages with errors (uploaded by CI).
    [string] $AccessibilityDir = ''
)

$ErrorActionPreference = 'Stop'

$data = Join-Path $env:LOCALAPPDATA 'Groovefin'
$logs = Join-Path $data 'Logs'
$started = Get-Date

function Get-AppLog {
    Get-ChildItem $logs -Filter *.log -ErrorAction SilentlyContinue | Sort-Object LastWriteTime | Select-Object -Last 1
}

function Write-Diagnostics {
    Write-Output '--- Start-up error file (with every thrown exception) ---'
    Get-Content (Join-Path $data 'startup-error.log') -Tail 400 -ErrorAction SilentlyContinue
    Write-Output '--- App log ---'
    if ($log = Get-AppLog) { Get-Content $log.FullName -Tail 100 }
    Write-Output '--- Fake server requests ---'
    $server | Receive-Job -ErrorAction SilentlyContinue
    if ($discoveryJob) { $discoveryJob | Receive-Job -ErrorAction SilentlyContinue }
    Write-Output '--- Application event log (errors) ---'
    Get-WinEvent -FilterHashtable @{ LogName = 'Application'; Level = 2; StartTime = $started } -ErrorAction SilentlyContinue |
        Select-Object -First 5 |
        Format-List TimeCreated, ProviderName, Message
}

# The finally block at the end closes the app and the fake server.
function Stop-Test([string] $title, [string] $message) {
    Write-Output "::error title=$title::$message"
    Write-Diagnostics
    exit 1
}

# The fake Jellyfin server. It answers until the listener is stopped and writes one line per request.
$listener = [System.Net.HttpListener]::new()
$listener.Prefixes.Add("http://127.0.0.1:$Port/")
$listener.Start()
$server = Start-ThreadJob -ArgumentList $listener -ScriptBlock {
    param($listener)
    $serverId = '0123456789abcdef0123456789abcdef'
    $genre = @{ Id = 'eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee'; Name = 'Genre'; Type = 'MusicGenre' }
    $artist = @{ Id = 'dddddddddddddddddddddddddddddddd'; Name = 'Artist'; Type = 'MusicArtist'; ImageTags = @{}
                 Genres = @($genre.Name); GenreItems = @(@{ Id = $genre.Id; Name = $genre.Name }) }
    $albums = 1..3 | ForEach-Object {
        @{ Id = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa$_"; Name = "Album $_"; Type = 'MusicAlbum'; AlbumArtist = 'Artist'
           AlbumArtists = @(@{ Id = $artist.Id; Name = $artist.Name }); ImageTags = @{} }
    }
    # The artist's own albums: more than one row of the artist page's grid holds (#263).
    $artistAlbums = 1..9 | ForEach-Object {
        @{ Id = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa$_"; Name = "Album $_"; Type = 'MusicAlbum'; AlbumArtist = 'Artist'
           AlbumArtists = @(@{ Id = $artist.Id; Name = $artist.Name }); ImageTags = @{} }
    }
    $tracks = 1..2 | ForEach-Object {
        @{ Id = "ccccccccccccccccccccccccccccccc$_"; Name = "Track $_"; Type = 'Audio'; MediaType = 'Audio'; IndexNumber = $_
           AlbumId = $albums[0].Id; Album = 'Album 1'; AlbumArtist = 'Artist'; RunTimeTicks = 300000000; ImageTags = @{} }
    }
    # More similar artists than fit in one row of the artist page (#264).
    $similar = 1..16 | ForEach-Object { @{ Id = '5555555555555555555555555555{0:x4}' -f $_; Name = "Similar $_"; Type = 'MusicArtist'; ImageTags = @{} } }
    # One playlist of both tracks (#245); its entries carry their artist and the playlist's own entry IDs.
    $playlist = @{ Id = '99999999999999999999999999999999'; Name = 'Road trip'; Type = 'Playlist'; MediaType = 'Audio'; ChildCount = 2; ImageTags = @{} }
    $playlistEntries = $tracks | ForEach-Object {
        $_ + @{ PlaylistItemId = "e$($_.IndexNumber)"; ArtistItems = @(@{ Id = $artist.Id; Name = $artist.Name }) }
    }

    # Thirty seconds of a quiet 440 Hz tone: 16-bit mono PCM at 22.05 kHz in a WAV file, for every stream.
    $rate = 22050
    $samples = $rate * 30
    $stream = [System.IO.MemoryStream]::new()
    $writer = [System.IO.BinaryWriter]::new($stream)
    $writer.Write([Text.Encoding]::ASCII.GetBytes('RIFF')); $writer.Write([int] (36 + $samples * 2))
    $writer.Write([Text.Encoding]::ASCII.GetBytes('WAVEfmt ')); $writer.Write([int] 16); $writer.Write([int16] 1); $writer.Write([int16] 1)
    $writer.Write([int] $rate); $writer.Write([int] ($rate * 2)); $writer.Write([int16] 2); $writer.Write([int16] 16)
    $writer.Write([Text.Encoding]::ASCII.GetBytes('data')); $writer.Write([int] ($samples * 2))
    for ($i = 0; $i -lt $samples; $i++) { $writer.Write([int16] (3000 * [Math]::Sin(2 * [Math]::PI * 440 * $i / $rate))) }
    $writer.Flush()
    $wav = $stream.ToArray()
    while ($listener.IsListening) {
        try { $context = $listener.GetContext() } catch { break }
        $request = $context.Request
        $path = $request.Url.AbsolutePath.ToLowerInvariant()
        if ($path -eq '/items' -and $request.Url.Query -match 'includeItemTypes=Audio') { $path = '/items/tracks' }
        if ($path -eq '/items' -and $request.Url.Query -match 'includeItemTypes=Playlist') { $path = '/items/playlists' }
        if ($path -eq '/items' -and $request.Url.Query -match '(^|[?&])albumArtistIds=') { $path = '/items/artistalbums' }
        $status = 200
        $raw = $null
        $body = switch -Regex ($path) {
            '^/system/info/public$' { @{ Id = $serverId; ServerName = 'Smoke test'; Version = '10.11.0'; ProductName = 'Jellyfin Server'; StartupWizardCompleted = $true } }
            '^/users/authenticatebyname$' { @{ User = @{ Id = 'fedcba9876543210fedcba9876543210'; Name = 'smoke'; ServerId = $serverId }; AccessToken = 'smoke-test-token'; ServerId = $serverId } }
            '^/quickconnect/enabled$' { $false }
            # Where the client connects from (#453): in the server's network.
            '^/system/endpoint$' { @{ IsLocal = $false; IsInNetwork = $true } }
            '^/userviews$' { @{ Items = @(@{ Id = 'bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb'; Name = 'Music'; Type = 'CollectionFolder'; CollectionType = 'music' }); TotalRecordCount = 1; StartIndex = 0 } }
            '/images/' { $status = 404; $null }
            '^/items/tracks$' { @{ Items = $tracks; TotalRecordCount = $tracks.Count; StartIndex = 0 } }
            '^/items/artistalbums$' { @{ Items = $artistAlbums; TotalRecordCount = $artistAlbums.Count; StartIndex = 0 } }
            '^/items/playlists$' { @{ Items = @($playlist); TotalRecordCount = 1; StartIndex = 0 } }
            '^/playlists/[0-9a-f-]{32,36}/items$' { @{ Items = @($playlistEntries); TotalRecordCount = $playlistEntries.Count; StartIndex = 0 } }
            '^/items/[0-9a-f-]{32,36}/similar$' { @{ Items = @($similar); TotalRecordCount = $similar.Count; StartIndex = 0 } }
            '^/items/[0-9a-f-]{32,36}$' {
                $id = $path.Substring(7) -replace '-', ''
                $track = $tracks | Where-Object { $_.Id -eq $id } | Select-Object -First 1
                $album = $albums | Where-Object { $_.Id -eq $id } | Select-Object -First 1
                if ($id -eq $artist.Id) { $artist } elseif ($id -eq $playlist.Id) { $playlist } elseif ($id -eq $genre.Id) { $genre }
                # A song loaded for its info dialog carries its file's details (#282).
                elseif ($track) { $track + @{ MediaSources = @(@{ Container = 'flac'; Size = 31457280; MediaStreams = @(@{ Type = 'Audio'; Codec = 'flac'; BitDepth = 16; SampleRate = 44100; Channels = 2 }) }) } }
                # The start page's random album changes to the next one (#367).
                elseif ($album) { $album }
                else { $albums[0] }
            }
            '^/audio/[0-9a-f-]{32,36}/universal$' { $raw = $wav; $null }
            # A song's original file, for downloads (#327).
            '^/audio/[0-9a-f-]{32,36}/stream$' { $raw = $wav; $null }
            '^/items$' { @{ Items = $albums; TotalRecordCount = $albums.Count; StartIndex = 0 } }
            '^/artists(/albumartists)?$' { @{ Items = @($artist); TotalRecordCount = 1; StartIndex = 0 } }
            '^/genres$' { @{ Items = @($genre); TotalRecordCount = 1; StartIndex = 0 } }
            default { @{ Items = @(); TotalRecordCount = 0; StartIndex = 0 } }
        }
        "$($request.HttpMethod) $($request.Url.PathAndQuery) -> $status"
        $context.Response.StatusCode = $status
        if ($null -ne $raw) {
            $context.Response.ContentType = 'audio/wav'
            $context.Response.ContentLength64 = $raw.Length
            try { $context.Response.OutputStream.Write($raw, 0, $raw.Length) } catch { }
        }
        elseif ($null -ne $body) {
            $bytes = [System.Text.Encoding]::UTF8.GetBytes((ConvertTo-Json $body -Depth 5 -Compress))
            $context.Response.ContentType = 'application/json'
            $context.Response.OutputStream.Write($bytes, 0, $bytes.Length)
        }
        $context.Response.Close()
    }
}

# Jellyfin's discovery (#405): the fake server also answers "who is JellyfinServer?" on this PC's port 7359,
# which the Servers page asks besides the networks' broadcast addresses.
$discovery = [System.Net.Sockets.UdpClient]::new([System.Net.IPEndPoint]::new([System.Net.IPAddress]::Loopback, 7359))
$discoveryJob = Start-ThreadJob -ArgumentList $discovery, $Port -ScriptBlock {
    param($udp, $port)
    $answer = [System.Text.Encoding]::UTF8.GetBytes((ConvertTo-Json -Compress @{ Address = "http://127.0.0.1:$port"; Id = '0123456789abcdef0123456789abcdef'; Name = 'Smoke test' }))
    while ($true) {
        $from = [System.Net.IPEndPoint]::new([System.Net.IPAddress]::Any, 0)
        try { $question = $udp.Receive([ref] $from) } catch { break }
        if ([System.Text.Encoding]::UTF8.GetString($question) -eq 'who is JellyfinServer?') {
            $null = $udp.Send($answer, $answer.Length, $from)
            "Discovery question from $from"
        }
    }
}

try {
    # The start-up error file then lists every exception thrown, also the ones XAML wraps in its own.
    $env:GROOVEFIN_TRACE_EXCEPTIONS = '1'
    # A XAML error from native code, such as the random "Unspecified error", ends the app instead of being
    # reported, so CI's crash dump keeps where it came from (#329, Crash-Dumps.ps1).
    $env:GROOVEFIN_CRASH_ON_XAML_ERROR = '1'
    $process = Start-Process -FilePath $Path -PassThru
    # Keeps the process handle open, so ExitCode is still known after the process has exited.
    $null = $process.Handle
    $deadline = $started.AddSeconds($Seconds)
    $ready = $null

    while ((Get-Date) -lt $deadline -and -not $process.HasExited) {
        Start-Sleep -Seconds 1
        if ($log = Get-AppLog) {
            $ready = Select-String -Path $log.FullName -Pattern 'Start-up took' -SimpleMatch | Select-Object -Last 1
            if ($ready) { break }
        }
    }

    if ($process.HasExited) {
        Stop-Test 'Start-up crash' "Groovefin exited with code $($process.ExitCode) while starting."
    }

    if (-not $ready) {
        Stop-Test 'Start-up incomplete' "Groovefin is running but did not finish starting within $Seconds seconds."
    }

    Write-Output "Groovefin started: $($ready.Line)"

    # The equalizer's audio effect: a native DLL that both manifests register (#65). The playback engine asks
    # Windows whether it can create it and logs the answer when it is created.
    $until = (Get-Date).AddSeconds(10)
    do {
        $equalizer = Select-String -Path $log.FullName -Pattern 'Equalizer effect is' -SimpleMatch | Select-Object -Last 1
        if (-not $equalizer) { Start-Sleep -Milliseconds 500 }
    } while (-not $equalizer -and (Get-Date) -lt $until)
    if (-not $equalizer -or $equalizer.Line -notmatch 'Equalizer effect is available') {
        Stop-Test 'Equalizer' "Windows could not create the equalizer effect: $($equalizer.Line)"
    }
    Write-Output 'The equalizer effect is registered.'

    # The unpackaged app's identity (#271): it sets its own AppUserModelID and a Start menu shortcut carries
    # it, so the shell resolves the ID to the name the media flyout shows instead of "Unknown application".
    $identity = Select-String -Path $log.FullName -Pattern 'app identity' | Select-Object -Last 1
    if (-not $identity -or $identity.Line -notmatch 'App identity Groovefin;') {
        Stop-Test 'App identity' "Groovefin did not set up its app identity: $($identity.Line)"
    }
    $until = (Get-Date).AddSeconds(15)
    do {
        $app = (New-Object -ComObject Shell.Application).NameSpace('shell:AppsFolder').Items() |
            Where-Object { $_.Path -eq 'Groovefin' } | Select-Object -First 1
        if (-not $app) { Start-Sleep -Milliseconds 500 }
    } while (-not $app -and (Get-Date) -lt $until)
    if (-not $app -or $app.Name -ne 'Groovefin') {
        Stop-Test 'App identity' "The shell does not resolve the app ID 'Groovefin' to the name 'Groovefin' (found: '$($app.Name)'). $($identity.Line)"
    }
    Write-Output "The shell knows the app ID 'Groovefin' as '$($app.Name)'."

    # Groovefin runs once (#406): a second start, here with a jump list entry's arguments, hands them to the
    # running app and ends at once; the running app logs that it was started again, with the command.
    $second = Start-Process -FilePath $Path -ArgumentList '--play-pause' -PassThru
    $null = $second.Handle
    if (-not $second.WaitForExit(20000)) {
        Stop-Process -Id $second.Id -Force
        Stop-Test 'Single instance' 'A second start of Groovefin did not end within 20 seconds: it may have opened a second app.'
    }
    if ($second.ExitCode -ne 0) { Stop-Test 'Single instance' "A second start of Groovefin ended with code $($second.ExitCode)." }
    $until = (Get-Date).AddSeconds(10)
    do {
        $again = Select-String -Path $log.FullName -Pattern 'was started again' -SimpleMatch | Select-Object -Last 1
        if (-not $again) { Start-Sleep -Milliseconds 300 }
    } while (-not $again -and (Get-Date) -lt $until)
    if (-not $again -or $again.Line -notmatch 'PlayPause') { Stop-Test 'Single instance' "The running Groovefin did not get the second start's jump list command: $($again.Line)" }
    if ($process.HasExited) { Stop-Test 'Single instance' 'Groovefin exited after a second start.' }
    Write-Output "A second start went to the running app: $($again.Line)"
    # The jump list (#406): its three tasks are set at start-up.
    $jump = Select-String -Path $log.FullName -Pattern 'Jump list updated|jump list could not be updated' | Select-Object -Last 1
    if (-not $jump -or $jump.Line -notmatch 'Jump list updated with 3 tasks') { Stop-Test 'Jump list' "The jump list was not set: $($jump.Line)" }
    Write-Output "The jump list is set: $($jump.Line)"

    Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
    $automation = [System.Windows.Automation.AutomationElement]
    $scope = [System.Windows.Automation.TreeScope]
    $window = $automation::RootElement.FindFirst($scope::Children,
        [System.Windows.Automation.PropertyCondition]::new($automation::ProcessIdProperty, $process.Id))

    # Waits for an element of the window (pages appear after navigation) and returns it.
    function Find-Element([System.Windows.Automation.Condition] $condition, [string] $description) {
        $until = (Get-Date).AddSeconds(10)
        do {
            if ($element = $window.FindFirst($scope::Descendants, $condition)) { return $element }
            Start-Sleep -Milliseconds 500
        } while ((Get-Date) -lt $until -and -not $process.HasExited)
        Stop-Test 'Smoke test' "The $description was not found."
    }

    # An element's place on screen. One just found may not be laid out yet (its bounds are empty or NaN):
    # wait for that, at most 5 seconds.
    function Get-Bounds([System.Windows.Automation.AutomationElement] $element) {
        $until = (Get-Date).AddSeconds(5)
        do {
            $bounds = $element.Current.BoundingRectangle
            if (-not $bounds.IsEmpty -and -not [double]::IsNaN($bounds.X) -and $bounds.Width -gt 0) { return $bounds }
            Start-Sleep -Milliseconds 200
        } while ((Get-Date) -lt $until)
        Stop-Test 'Smoke test' "The element '$($element.Current.Name)' has no place on screen."
    }

    function Find-ById([string] $id) {
        Find-Element ([System.Windows.Automation.PropertyCondition]::new($automation::AutomationIdProperty, $id)) "element '$id'"
    }

    # By name and control type: the sign-in page's heading and button are both called "Sign in".
    function Find-Button([string] $name) {
        $condition = [System.Windows.Automation.AndCondition]::new(
            [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, $name),
            [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button))
        Find-Element $condition "button '$name'"
    }

    # A page's content is centred in the page area (#347): as far from its left edge as from its right, and
    # whole inside the window. The Servers page was once laid out wider than its area, so its content sat
    # to the right and ran past the window edge.
    function Test-Centred([string] $page, [System.Windows.Automation.AutomationElement] $content, [switch] $Report) {
        # After the page's entrance animation.
        Start-Sleep -Seconds 1
        $area = Get-Bounds (Find-ById 'MainContent')
        $windowBounds = $window.Current.BoundingRectangle
        $r = Get-Bounds $content
        $left = $r.Left - $area.Left
        $right = $area.Right - $r.Right
        Write-Output ("{0}: the page area spans {1:0} to {2:0} (window {3:0} to {4:0}), the content {5:0} to {6:0}: {7:0} px on the left, {8:0} px on the right." -f $page, $area.Left, $area.Right, $windowBounds.Left, $windowBounds.Right, $r.Left, $r.Right, $left, $right)
        if ([Math]::Abs($left - $right) -gt 2 -or $r.Right -gt $windowBounds.Right + 1) {
            Save-Screenshot "not-centred-$page"
            # Where it went wrong: the content's ancestors up to the page area, and how the page's scroll
            # view sees its content.
            $tree = [System.Windows.Automation.TreeWalker]::RawViewWalker
            for ($node = $tree.GetParent($content); $node; $node = $tree.GetParent($node)) {
                $b = $node.Current.BoundingRectangle
                $line = "  {0} #{1} ({2}): {3:0} to {4:0}" -f $node.Current.ControlType.ProgrammaticName, $node.Current.AutomationId, $node.Current.ClassName, $b.Left, $b.Right
                $scrollPattern = $null
                if ($node.TryGetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern, [ref] $scrollPattern)) {
                    $line += "; scrolls horizontally: {0}, view {1:0.0}% at {2:0.0}%" -f $scrollPattern.Current.HorizontallyScrollable, $scrollPattern.Current.HorizontalViewSize, $scrollPattern.Current.HorizontalScrollPercent
                }
                Write-Output $line
                if ($node.Current.AutomationId -eq 'MainContent') { break }
            }
            $message = "The {0} page is not centred: {1:0} px from the left of the page area, {2:0} px from the right." -f $page, $left, $right
            if ($Report) { $centringFailures.Add($message); Write-Output $message }
            else { Stop-Test 'Centred pages' $message }
        }
    }
    $centringFailures = [System.Collections.Generic.List[string]]::new()

    # The tiles of a grid fill its rows (#232): they grow until whole columns reach the right margin, so the
    # gap on the right is as wide as on the left (36 px each, the list's padding). The row need not be full:
    # the width of one tile and the spacing give the columns.
    # A grid without a name of its own is found by its automation ID.
    function Test-TilesFillRows([string] $list, [double] $spacing, [string] $id = '') {
        $view = if ($id) { Find-ById $id } else {
            Find-Element ([System.Windows.Automation.AndCondition]::new(
                    [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, $list),
                    [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::List))) "list '$list'"
        }
        $tile = $view.FindFirst($scope::Descendants, [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem))
        if (-not $tile) { Stop-Test 'Tile grid' "The list '$list' has no tiles." }
        $inner = (Get-Bounds $view).Width - 72
        $width = (Get-Bounds $tile).Width
        $columns = [Math]::Max(1, [Math]::Floor(($inner + $spacing) / ($width + $spacing)))
        $row = $columns * ($width + $spacing) - $spacing
        if ([Math]::Abs($inner - $row) -gt $columns + 2) {
            Stop-Test 'Tile grid' ("The tiles of '{0}' do not fill the row: {1} columns of {2:0} px make {3:0} px of {4:0} px." -f $list, $columns, $width, $row, $inner)
        }
        Write-Output ("The tiles of '{0}' fill the row: {1} columns of {2:0} px in {3:0} px." -f $list, $columns, $width, $inner)
    }

    # Selects a page in the navigation pane by its name.
    function Select-Navigation([string] $name) {
        $item = Find-Element ([System.Windows.Automation.AndCondition]::new(
                [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, $name),
                [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem))) "navigation item '$name'"
        $selection = $null
        if ($item.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref] $selection)) { $selection.Select() }
        else { $item.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }
    }

    # After the checked Settings button was clicked (#357): Albums is shown again and the button is unchecked.
    function Test-SettingsLeft([string] $from) {
        $toggle = (Find-ById 'SettingsButton').GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
        $albums = Find-Element ([System.Windows.Automation.AndCondition]::new(
                [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Albums'),
                [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem))) "navigation item 'Albums'"
        $selected = $albums.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected
        if (-not $selected -or $toggle.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::Off) {
            Stop-Test 'Settings' "The checked Settings button on the $from page did not return to Albums (Albums selected: $selected, button: $($toggle.Current.ToggleState))."
        }
        Write-Output "The checked Settings button on the $from page returned to Albums and is unchecked."
    }

    # GitHub's Windows runners have no sound card: Media Foundation then fails at the audio output
    # (0xC00D36FA, "failed to create mediasink"), after the equalizer effect has been negotiated.
    $hasAudio = [bool] (Get-CimInstance Win32_SoundDevice -ErrorAction SilentlyContinue)

    # With an audio device, the position slider must move by at least two seconds within 15 seconds and no
    # track may fail. Without one, the only failure allowed is the missing audio output: the stream got past
    # the equalizer effect. Either way the log must not show an exception from .NET code inside Media
    # Foundation (0x8013xxxx, the effect) or the engine taking the effect out (#167).
    function Test-Playing([string] $step) {
        $range = $position.GetCurrentPattern([System.Windows.Automation.RangeValuePattern]::Pattern)
        $start = $range.Current.Value
        $until = (Get-Date).AddSeconds(15)
        do {
            Start-Sleep -Milliseconds 500
            $text = Get-Content (Get-AppLog).FullName -Raw
            $done = $range.Current.Value -ge $start + 2 -or (-not $hasAudio -and $text -match '0xC00D36FA')
        } while (-not $done -and (Get-Date) -lt $until -and -not $process.HasExited)

        if ($text -match '\(0x8013[0-9A-F]{4}\)' -or $text -match 'Equalizer effect failed') {
            Stop-Test 'Playback' "The equalizer effect failed $step`: $(($text -split "`n" | Select-String '0x8013|Equalizer effect failed' | Select-Object -First 1).Line)"
        }
        if ($hasAudio) {
            $failed = Select-String -Path (Get-AppLog).FullName -Pattern 'Playback of' -SimpleMatch
            if ($failed) { Stop-Test 'Playback' "Playback failed $step`: $($failed[0].Line)" }
            if ($range.Current.Value -lt $start + 2) { Stop-Test 'Playback' "The position did not move $step (at $($range.Current.Value) s)." }
        }
        elseif ($text -notmatch '0xC00D36FA') {
            Stop-Test 'Playback' "No sound card here, so playback should fail at the audio output (0xC00D36FA) $step, but the log does not show it."
        }
        Test-Running $step
    }

    function Test-Running([string] $step) {
        $unhandled = Select-String -Path (Get-AppLog).FullName -Pattern 'Unhandled' -SimpleMatch
        if ($process.HasExited -or $unhandled) {
            $state = if ($process.HasExited) { "exited with code $($process.ExitCode)" } else { 'logged an unhandled exception' }
            Stop-Test 'Smoke test' "Groovefin $state $step."
        }
    }

    $invoke = [System.Windows.Automation.InvokePattern]::Pattern

    # Counts the colours on screen within an element: one flat colour means it draws nothing.
    function Get-ColourCount([System.Windows.Automation.AutomationElement] $element) {
        Add-Type -AssemblyName System.Drawing
        $r = Get-Bounds $element
        $bitmap = [System.Drawing.Bitmap]::new([int] $r.Width, [int] $r.Height)
        $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
        $graphics.CopyFromScreen([int] $r.X, [int] $r.Y, 0, 0, $bitmap.Size)
        $colours = [System.Collections.Generic.HashSet[int]]::new()
        for ($x = 0; $x -lt $bitmap.Width; $x += 2) {
            for ($y = 0; $y -lt $bitmap.Height; $y += 2) { $null = $colours.Add($bitmap.GetPixel($x, $y).ToArgb()) }
        }
        $graphics.Dispose()
        $bitmap.Dispose()
        $colours.Count
    }

    # Saves the window as it is on screen to $ScreenshotDir\<name>.png, for a look at the layout.
    function Save-Screenshot([string] $name) {
        if (-not $ScreenshotDir) { return }
        try {
            Add-Type -AssemblyName System.Drawing
            $null = New-Item -ItemType Directory -Force -Path $ScreenshotDir
            $r = $window.Current.BoundingRectangle
            $bitmap = [System.Drawing.Bitmap]::new([int] $r.Width, [int] $r.Height)
            $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
            $graphics.CopyFromScreen([int] $r.X, [int] $r.Y, 0, 0, $bitmap.Size)
            $file = Join-Path $ScreenshotDir "$name.png"
            $bitmap.Save($file, [System.Drawing.Imaging.ImageFormat]::Png)
            $graphics.Dispose()
            $bitmap.Dispose()
            Write-Output "Saved screenshot $name.png"
            if ($env:GROOVEFIN_SCREENSHOT_TO_LOG -eq '1') {
                # For a look without downloading the artifact.
                $text = [Convert]::ToBase64String([IO.File]::ReadAllBytes($file))
                for ($i = 0; $i -lt $text.Length; $i += 4000) {
                    Write-Output "SCREENSHOT $name $($text.Substring($i, [Math]::Min(4000, $text.Length - $i)))"
                }
            }
        }
        catch {
            Write-Output "No screenshot ${name}: $($_.Exception.Message)"
        }
    }

    # Scans the window with the Axe.Windows rules (#51) and prints what fails. The test goes on; it fails
    # at the end if any page had errors, so one run lists them all.
    $accessibilityFailures = [System.Collections.Generic.List[string]]::new()
    function Test-Accessibility([string] $scanId) {
        if (-not $AccessibilityScanner) { return }
        $output = & $AccessibilityScanner $process.Id $scanId $AccessibilityDir 2>&1
        $code = $LASTEXITCODE
        $output | ForEach-Object { Write-Output "  $_" }
        if ($code -eq 1) { $accessibilityFailures.Add($scanId) }
        elseif ($code -ne 0) { Stop-Test 'Accessibility' "The accessibility scan of '$scanId' did not run (exit code $code)." }
        else { Write-Output "No accessibility errors on '$scanId'." }
    }

    # Tab order (#51): Tab from the focused element until focus comes back to it. Every stop must have a name
    # and a place on screen, Tab must not get stuck, and each part of the window (title bar, search box,
    # navigation, page, now playing bar) must be one run of stops, not visited in pieces. The order is printed.
    # The landmarks MainContent (the page) and NowPlaying come before NavView, which holds the page too.
    $regions = 'SearchBox', 'PrivacyButton', 'WorkOfflineButton', 'StatisticsButton', 'SettingsButton', 'MainContent', 'NowPlaying', 'NavView'
    function Get-Region([System.Windows.Automation.AutomationElement] $element) {
        $walker = [System.Windows.Automation.TreeWalker]::RawViewWalker
        for ($e = $element; $e; $e = $walker.GetParent($e)) {
            if ($regions -contains $e.Current.AutomationId) { return $e.Current.AutomationId }
        }
        'Window'
    }
    function Test-TabOrder([string] $page) {
        Add-Type -AssemblyName System.Windows.Forms
        $windowBounds = $window.Current.BoundingRectangle
        $stops = [System.Collections.Generic.List[object]]::new()
        $problems = [System.Collections.Generic.List[string]]::new()
        function Add-Stop([System.Windows.Automation.AutomationElement] $focused) {
            $current = $focused.Current
            $stop = [pscustomobject]@{ Name = $current.Name; Type = $current.ControlType.ProgrammaticName -replace '^ControlType\.', ''; Region = Get-Region $focused; Element = $focused }
            $stops.Add($stop)
            $r = $current.BoundingRectangle
            if (-not $stop.Name) { $problems.Add("stop $($stops.Count) ($($stop.Type) in $($stop.Region)) has no name") }
            if ($r.IsEmpty -or $r.Width -le 0 -or $current.IsOffscreen -or -not $windowBounds.IntersectsWith($r)) {
                $problems.Add("stop $($stops.Count) ('$($stop.Name)') is not on screen")
            }
        }
        $start = [System.Windows.Automation.AutomationElement]::FocusedElement
        if (-not $start -or $start.Current.ControlType -eq [System.Windows.Automation.ControlType]::Window) {
            [System.Windows.Forms.SendKeys]::SendWait('{TAB}')
            Start-Sleep -Milliseconds 200
            $start = [System.Windows.Automation.AutomationElement]::FocusedElement
        }
        Add-Stop $start
        for ($i = 0; $i -lt 150; $i++) {
            [System.Windows.Forms.SendKeys]::SendWait('{TAB}')
            Start-Sleep -Milliseconds 120
            $focused = [System.Windows.Automation.AutomationElement]::FocusedElement
            if (-not $focused) { $problems.Add("after stop $($stops.Count) nothing has focus"); continue }
            if ([System.Windows.Automation.Automation]::Compare($focused, $start)) { break }
            Add-Stop $focused
        }
        if ($i -ge 150) { $problems.Add('Tab did not come back to where it started within 150 stops') }
        Write-Output "Tab order on '$page' ($($stops.Count) stops):"
        $stops | ForEach-Object { Write-Output "  $($_.Region): $($_.Type) '$($_.Name)'" }

        # Runs of the same region, counted round the cycle: one per region when each part is visited at once.
        $runs = @($stops | ForEach-Object Region)
        if ($runs.Count -gt 1) {
            $changes = @(for ($k = 0; $k -lt $runs.Count; $k++) { if ($runs[$k] -ne $runs[($k + 1) % $runs.Count]) { $runs[$k] } })
            $split = @($changes | Group-Object | Where-Object Count -gt 1 | ForEach-Object Name)
            if ($split) { $problems.Add("Tab visits these parts in pieces: $($split -join ', ')") }
        }
        if ($problems.Count -gt 0) { Stop-Test 'Tab order' "On '$page': $($problems -join '; ')." }

        # Tabbing scrolls the page. Focus is back on the first stop: tab on to the page's first stop after the
        # navigation, which brings the top of the page back into view for the steps that follow (focus set
        # through UI Automation does not scroll).
        $afterNavigation = $false
        for ($k = 0; $k -lt 2 * $stops.Count; $k++) {
            $stop = $stops[$k % $stops.Count]
            if ($stop.Region -eq 'NavView') { $afterNavigation = $true }
            elseif ($afterNavigation -and $stop.Region -eq 'MainContent') {
                for ($n = 0; $n -lt $k % $stops.Count; $n++) { [System.Windows.Forms.SendKeys]::SendWait('{TAB}'); Start-Sleep -Milliseconds 60 }
                Start-Sleep -Milliseconds 500
                break
            }
        }
    }

    # Sets the text of a text box. A page that is still being shown may not offer the value pattern yet;
    # if it never does, the text is typed into the focused box.
    function Set-Text([System.Windows.Automation.AutomationElement] $element, [string] $text) {
        $pattern = $null
        $until = (Get-Date).AddSeconds(10)
        while (-not $element.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref] $pattern) -and (Get-Date) -lt $until) {
            Start-Sleep -Milliseconds 500
        }
        if ($pattern) {
            $pattern.SetValue($text)
        }
        else {
            Add-Type -AssemblyName System.Windows.Forms
            $element.SetFocus()
            [System.Windows.Forms.SendKeys]::SendWait($text)
        }
    }

    # First run: the page finds the fake server on this PC (#405) and offers to add it. The test still types
    # the address, which opens the sign-in page.
    $null = Find-ById 'AddressBox'
    $null = Find-Button 'Add Smoke test'
    Write-Output 'The Servers page found the fake server on the network.'
    Test-Accessibility 'servers'
    Set-Text (Find-ById 'AddressBox') "http://127.0.0.1:$Port"
    (Find-Button 'Add server').GetCurrentPattern($invoke).Invoke()
    $userName = Find-ById 'UserNameBox'
    Test-Running 'while adding a server'
    Write-Output 'Added the fake server.'
    Test-Accessibility 'sign-in'
    # The sign-in form (at most 440 px, narrower than the page area here) is centred like the Servers page (#347).
    Test-Centred 'sign-in' $userName

    # The fake server is plain HTTP (#293): the sign-in page says so, and the first sign-in asks whether
    # to send the password unencrypted. "Sign in anyway" goes ahead.
    $null = Find-ById 'SignInUnencryptedWarning'
    Write-Output 'The sign-in page warns that the server is not encrypted.'

    # The fake server accepts any user; the password may be empty.
    Set-Text $userName 'smoke'
    (Find-Button 'Sign in').GetCurrentPattern($invoke).Invoke()
    $signInAnyway = Find-Button 'Sign in anyway'
    Test-Accessibility 'unencrypted-dialog'
    $signInAnyway.GetCurrentPattern($invoke).Invoke()
    Write-Output 'Signing in asked first whether to send the password unencrypted.'
    $null = Find-Button 'Refresh'
    Start-Sleep -Seconds 5
    Test-Running 'on the home page after signing in'
    Write-Output 'Signed in; the home page shows its lists.'
    Test-Accessibility 'home'
    Test-TabOrder 'home'

    # The home page's random album (#367): a card with the album's name as a link, play and shuffle for it,
    # and "Another album", which shows the next one. The fake server's random albums come in order.
    $hyperlink = [System.Windows.Automation.ControlType]::Hyperlink
    function Find-Link([string] $name) {
        Find-Element ([System.Windows.Automation.AndCondition]::new(
                [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, $name),
                [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, $hyperlink))) "link '$name'"
    }
    $null = Find-Link 'Album 1'
    $null = Find-Button 'Shuffle Album 1'
    Save-Screenshot 'home'
    (Find-Button 'Another album').GetCurrentPattern($invoke).Invoke()
    $null = Find-Link 'Album 2'
    $null = Find-Button 'Shuffle Album 2'
    Test-Running 'after showing another album on the home page'
    Write-Output "The home page's random album changed from 'Album 1' to 'Album 2'."

    # The home page's rows (#376): one row each of as many albums as fit, grown to fill the page's width, no
    # sideways scrolling. "Show all" opens the Albums page in the row's order.
    Test-TilesFillRows 'Recently played' 16
    Test-TilesFillRows 'Recently added' 16
    $null = Find-Link 'Show all: Recently played'
    (Find-Link 'Show all: Recently added').GetCurrentPattern($invoke).Invoke()
    $null = Find-Element ([System.Windows.Automation.AndCondition]::new(
            [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Sort by'),
            [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::ComboBox))) "the Albums page's 'Sort by'"
    $albumsItem = Find-Element ([System.Windows.Automation.AndCondition]::new(
            [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Albums'),
            [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem))) "navigation item 'Albums'"
    if (-not $albumsItem.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected) {
        Stop-Test 'Home page' "'Show all: Recently added' opened a page, but Albums is not selected in the navigation pane."
    }
    Test-Running "after 'Show all' on the home page"
    Write-Output "The home page's rows fill its width, and 'Show all' opened the Albums page."

    # Folders: its breadcrumb once crashed the app (#144).
    $folders = Find-Element ([System.Windows.Automation.AndCondition]::new(
            [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Folders'),
            [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem))) "navigation item 'Folders'"
    $selection = $null
    if ($folders.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref] $selection)) { $selection.Select() }
    else { $folders.GetCurrentPattern($invoke).Invoke() }
    $null = Find-Button 'Up one folder'
    Start-Sleep -Seconds 2
    Test-Running 'on the folders page'
    Write-Output 'The folders page opened.'
    Test-Accessibility 'folders'

    # Songs: its header buttons once could not find their style and the page did not open (#171).
    Select-Navigation 'Songs'
    $null = Find-Button 'Columns'
    Start-Sleep -Seconds 2
    Test-Running 'on the songs page'
    Write-Output 'The songs page opened.'
    Test-Accessibility 'songs'

    # Song info (#282): "Show info" in a song's menu (right-click) loads the song from the server and shows
    # its tags and file details under headings. Each value is named with its label for Narrator.
    $until = (Get-Date).AddSeconds(10)
    do {
        $songRow = @($window.FindAll($scope::Descendants, [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem))) |
            Where-Object { $_.Current.Name -like 'Track 1*' } | Select-Object -First 1
        if (-not $songRow) { Start-Sleep -Milliseconds 500 }
    } while (-not $songRow -and (Get-Date) -lt $until)
    if (-not $songRow) { Stop-Test 'Smoke test' "The song 'Track 1' was not found on the songs page." }
    # Each song shows its album's cover before the title (#452): after the # column (48 px) and the cover,
    # the title starts more than 90 px into the row; without the cover it would start at 56 px.
    $songTitle = $songRow.FindFirst($scope::Descendants, [System.Windows.Automation.AndCondition]::new(
            [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Track 1'),
            [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text)))
    if (-not $songTitle) { Stop-Test 'Songs covers' "The songs page's row 'Track 1' shows no title." }
    $songTitleInset = (Get-Bounds $songTitle).Left - (Get-Bounds $songRow).Left
    if ($songTitleInset -lt 90) { Stop-Test 'Songs covers' "The songs page's titles start $songTitleInset px into the row: no room for the cover before them." }
    Write-Output "The songs page's titles start $songTitleInset px into the row, after the cover."
    # The menu: a right-click on the row, else Shift+F10 or the Menu key on it. A menu can open in a popup
    # window of its own, beside the main window, so every window of the app is searched; each try that finds
    # nothing prints what UI Automation sees.
    Add-Type -AssemblyName System.Windows.Forms
    Add-Type -Namespace Smoke -Name Input -MemberDefinition @'
[DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
[DllImport("user32.dll")] public static extern void mouse_event(uint flags, int dx, int dy, uint data, System.UIntPtr extra);
[DllImport("user32.dll")] public static extern void keybd_event(byte key, byte scan, uint flags, System.UIntPtr extra);
'@
    $showInfoItem = [System.Windows.Automation.AndCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Show info'),
        [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::MenuItem))
    $appWindows = [System.Windows.Automation.PropertyCondition]::new($automation::ProcessIdProperty, $process.Id)
    function Find-ShowInfo {
        $until = (Get-Date).AddSeconds(5)
        do {
            foreach ($appWindow in $automation::RootElement.FindAll($scope::Children, $appWindows)) {
                if ($found = $appWindow.FindFirst($scope::Descendants, $showInfoItem)) { return $found }
            }
            Start-Sleep -Milliseconds 250
        } while ((Get-Date) -lt $until)
        $null
    }
    function Write-MenuDiagnostics([string] $try) {
        $raw = [System.Windows.Automation.TreeWalker]::RawViewWalker
        $tops = @()
        for ($node = $raw.GetFirstChild($automation::RootElement); $node; $node = $raw.GetNextSibling($node)) {
            if ($node.Current.ProcessId -eq $process.Id) { $tops += "$($node.Current.ClassName) '$($node.Current.Name)'" }
        }
        $menus = @($window.FindAll($scope::Descendants, [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::MenuItem)) | ForEach-Object { $_.Current.Name })
        $focused = [System.Windows.Automation.AutomationElement]::FocusedElement
        Write-Output "  After $try no 'Show info': the app's windows $($tops -join ', '); menu items in the window: $($menus -join ', '); focus on $($focused.Current.ControlType.ProgrammaticName) '$($focused.Current.Name)'."
    }
    $rowBounds = Get-Bounds $songRow
    $null = [Smoke.Input]::SetCursorPos([int] ($rowBounds.X + $rowBounds.Width / 2), [int] ($rowBounds.Y + $rowBounds.Height / 2))
    Start-Sleep -Milliseconds 200
    [Smoke.Input]::mouse_event(0x0008, 0, 0, 0, [UIntPtr]::Zero) # RIGHTDOWN
    Start-Sleep -Milliseconds 50
    [Smoke.Input]::mouse_event(0x0010, 0, 0, 0, [UIntPtr]::Zero) # RIGHTUP
    $showInfo = Find-ShowInfo
    if (-not $showInfo) {
        Write-MenuDiagnostics 'a right-click'
        [System.Windows.Forms.SendKeys]::SendWait('{ESC}')
        $songRow.SetFocus()
        [System.Windows.Forms.SendKeys]::SendWait('+{F10}')
        $showInfo = Find-ShowInfo
    }
    if (-not $showInfo) {
        Write-MenuDiagnostics 'Shift+F10'
        $songRow.SetFocus()
        [Smoke.Input]::keybd_event(0x5D, 0, 0, [UIntPtr]::Zero) # VK_APPS down
        [Smoke.Input]::keybd_event(0x5D, 0, 2, [UIntPtr]::Zero) # up
        $showInfo = Find-ShowInfo
    }
    if (-not $showInfo) {
        Write-MenuDiagnostics 'the Menu key'
        Stop-Test 'Smoke test' "Neither a right-click, Shift+F10 nor the Menu key on the song opened a menu with 'Show info'."
    }
    $showInfo.GetCurrentPattern($invoke).Invoke()
    foreach ($name in 'File', 'Codec: FLAC', 'Bit depth: 16-bit', 'Channels: Stereo') {
        $null = Find-Element ([System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, $name)) "'$name' in the song's info"
    }
    Test-Accessibility 'song-info'
    [System.Windows.Forms.SendKeys]::SendWait('{ESC}')
    $until = (Get-Date).AddSeconds(5)
    while ($window.FindFirst($scope::Descendants, [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Codec: FLAC')) -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 200 }
    if ($window.FindFirst($scope::Descendants, [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Codec: FLAC'))) { Stop-Test 'Smoke test' "The song's info did not close on Esc." }
    Write-Output "The song's info shows its file details (codec, bit depth, channels) under headings."

    # Playback (#167): an album from Home, played through the equalizer effect. The position must move,
    # and no track may fail, nor may the engine have to take the effect out to play it.
    Select-Navigation 'Home'
    $until = (Get-Date).AddSeconds(10)
    do {
        $album = @($window.FindAll($scope::Descendants, [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem))) |
            Where-Object { $_.Current.Name -like 'Album 1*' } | Select-Object -First 1
        if (-not $album) { Start-Sleep -Milliseconds 500 }
    } while (-not $album -and (Get-Date) -lt $until)
    if (-not $album) { Stop-Test 'Smoke test' "The album 'Album 1' was not found on the home page." }
    # The home page's tiles have the cover buttons too (#189); the Albums page step below clicks them.
    $null = Find-Button 'Play Album 1'
    $null = Find-Button 'Show the songs of Album 1'
    $pattern = $null
    if ($album.TryGetCurrentPattern($invoke, [ref] $pattern)) { $pattern.Invoke() }
    else {
        Add-Type -AssemblyName System.Windows.Forms
        $album.SetFocus()
        [System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
    }
    (Find-Button 'Play album').GetCurrentPattern($invoke).Invoke()
    $position = Find-Element ([System.Windows.Automation.AndCondition]::new(
            [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Position'),
            [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::Slider))) "position slider"
    Test-Playing 'after pressing Play album'
    if ($hasAudio) { Write-Output 'Playback runs through the equalizer effect.' }
    else { Write-Output 'No sound card: the stream passed the equalizer effect and stopped only at the audio output.' }

    # The Last.fm link shows the site's icon before its name (#198): the icon and its spacing (24 px)
    # put the name that much further from the link's left edge than from its right edge. Without the
    # icon both are the button's padding.
    $lastFm = Find-Element ([System.Windows.Automation.AndCondition]::new(
            [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Open on Last.fm'),
            [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::Hyperlink))) "Last.fm link on the album page"
    $lastFmName = $lastFm.FindFirst([System.Windows.Automation.TreeScope]::Descendants,
        [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Last.fm'))
    if (-not $lastFmName) { Stop-Test 'Smoke test' "The Last.fm link on the album page doesn't show its name." }
    $linkBounds = Get-Bounds $lastFm
    $nameBounds = Get-Bounds $lastFmName
    $icon = ($nameBounds.Left - $linkBounds.Left) - ($linkBounds.Right - $nameBounds.Right)
    if ($icon -lt 16) { Stop-Test 'Smoke test' "The Last.fm link on the album page has no icon: its name is only $icon px further from the left edge than from the right." }
    Write-Output "The Last.fm link shows its icon ($icon px before its name)."

    # The track list's header looks like the Songs page's (#216): a 36 px row (35 inside its divider)
    # of labels in normal case, not small capitals.
    $titleHeader = Find-Element ([System.Windows.Automation.AndCondition]::new(
            [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Sort by Title'),
            [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button))) "album title column header"
    $titleLabel = $titleHeader.FindFirst([System.Windows.Automation.TreeScope]::Descendants,
        [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text))
    $headerHeight = (Get-Bounds $titleHeader).Height
    if ($headerHeight -lt 32 -or -not $titleLabel -or $titleLabel.Current.Name -cne 'Title') {
        Stop-Test 'Smoke test' "The album's column header doesn't look like the Songs header: $headerHeight px high, label '$($titleLabel.Current.Name)'."
    }
    Write-Output "The album's column header is $headerHeight px high and says '$($titleLabel.Current.Name)'."

    # A vertical divider between the header's columns, as on the Songs page (#220). Lines have no automation
    # element, so one row of pixels across the gap between the title and favourite columns is read from the
    # screen, 4 px clear of either button (a focus rectangle reaches 3 px out): a divider is a pixel unlike
    # the background next to it.
    Add-Type -AssemblyName System.Drawing
    $titleBounds = Get-Bounds $titleHeader
    $favouriteBounds = Get-Bounds (Find-Button 'Sort by Favourite')
    $gapWidth = [int] ($favouriteBounds.Left - $titleBounds.Right) - 8
    $contrast = 0
    if ($gapWidth -gt 1) {
        $gap = [System.Drawing.Bitmap]::new($gapWidth, 1)
        $graphics = [System.Drawing.Graphics]::FromImage($gap)
        $graphics.CopyFromScreen([int] $titleBounds.Right + 4, [int] ($titleBounds.Top + $titleBounds.Height / 2), 0, 0, $gap.Size)
        $graphics.Dispose()
        $background = $gap.GetPixel(0, 0)
        for ($x = 1; $x -lt $gap.Width; $x++) {
            $pixel = $gap.GetPixel($x, 0)
            $contrast = [Math]::Max($contrast, [Math]::Max([Math]::Abs($pixel.R - $background.R),
                    [Math]::Max([Math]::Abs($pixel.G - $background.G), [Math]::Abs($pixel.B - $background.B))))
        }
        $gap.Dispose()
    }
    if ($contrast -lt 6) {
        Stop-Test 'Smoke test' "The album's column header has no divider between the title and favourite columns (contrast $contrast in a $gapWidth px strip)."
    }
    Write-Output "The album's column header has a divider between its columns ($contrast levels against the background)."
    Test-Accessibility 'album'
    Test-TabOrder 'album'

    # After the mini player the album header is as high as before (#218). The mini player lays the page
    # out 420 px wide, where the header grows; a header that could only grow kept that height. Measured
    # with the page scrolled to the top: the tab walk above and the narrow layout can each scroll it a bit.
    function Get-AlbumHeaderEnd {
        $page = (Find-ById 'MainContent').FindFirst($scope::Descendants,
            [System.Windows.Automation.PropertyCondition]::new($automation::IsScrollPatternAvailableProperty, $true))
        if ($page) {
            $scroll = $page.GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern)
            if ($scroll.Current.VerticallyScrollable) {
                $scroll.SetScrollPercent([System.Windows.Automation.ScrollPattern]::NoScroll, 0)
                Start-Sleep -Milliseconds 500
            }
        }
        (Get-Bounds (Find-Button 'Play album')).Bottom - $window.Current.BoundingRectangle.Top
    }
    $headerBefore = Get-AlbumHeaderEnd
    [System.Windows.Forms.SendKeys]::SendWait('^m')
    $null = Find-Button 'Back to the full window'
    Start-Sleep -Seconds 1
    [System.Windows.Forms.SendKeys]::SendWait('{ESC}')
    Start-Sleep -Seconds 1
    $headerAfter = Get-AlbumHeaderEnd
    if ([Math]::Abs($headerAfter - $headerBefore) -gt 4) {
        Stop-Test 'Smoke test' ("After the mini player the album header ends {0:0} px down instead of {1:0}." -f $headerAfter, $headerBefore)
    }
    Write-Output ("After the mini player the album header ends where it did ({0:0} px down)." -f $headerAfter)

    # The album's artist link opens the artist page (#172).
    $artistLink = Find-Element ([System.Windows.Automation.AndCondition]::new(
            [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Artist'),
            [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::Hyperlink))) "artist link on the album page"
    $artistLink.GetCurrentPattern($invoke).Invoke()
    $null = Find-ById 'ArtistPlayButton'
    Test-Running 'on the artist page'
    Write-Output "The album's artist link opened the artist page."
    Test-Accessibility 'artist'
    Test-TabOrder 'artist'

    # The top tracks are as wide as the albums below them (#266), not a column on the left, and each row
    # has its heart like the album and playlist tables.
    $topTracks = Find-ById 'ArtistTopTracks'
    $tracksBounds = Get-Bounds $topTracks
    $shelfBounds = Get-Bounds (Find-ById 'ArtistAlbums')
    if ([Math]::Abs($tracksBounds.Left - $shelfBounds.Left) -gt 2 -or [Math]::Abs($tracksBounds.Right - $shelfBounds.Right) -gt 2) {
        Stop-Test 'Artist page' ("The top tracks span {0:0}-{1:0} px, the albums below {2:0}-{3:0} px." -f $tracksBounds.Left, $tracksBounds.Right, $shelfBounds.Left, $shelfBounds.Right)
    }
    $heart = [System.Windows.Automation.AndCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Favourite'),
        [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button))
    $until = (Get-Date).AddSeconds(5)
    do {
        $hearts = $topTracks.FindAll($scope::Descendants, $heart)
        if ($hearts.Count -lt 2) { Start-Sleep -Milliseconds 200 }
    } while ($hearts.Count -lt 2 -and (Get-Date) -lt $until)
    if ($hearts.Count -lt 2) { Stop-Test 'Artist page' "The top tracks show $($hearts.Count) hearts for 2 tracks." }
    Write-Output ("The top tracks span the page like the albums ({0:0}-{1:0} px), each with its heart." -f $tracksBounds.Left, $tracksBounds.Right)

    # The artist's albums are a grid like the Albums page's (#263): its tiles grow to fill the row. They exist
    # while the grid is still below the visible part of the page, so Tab reaches them.
    $albumsGrid = Find-ById 'ArtistAlbums'
    $tileCondition = [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)
    $until = (Get-Date).AddSeconds(5)
    while (-not $albumsGrid.FindFirst($scope::Descendants, $tileCondition) -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 200 }
    if (-not $albumsGrid.FindFirst($scope::Descendants, $tileCondition)) {
        Stop-Test 'Artist page' "The artist's albums grid has no tiles where it is (off screen: $($albumsGrid.Current.IsOffscreen))."
    }
    Test-TilesFillRows "the artist's albums" 16 'ArtistAlbums'
    # All 9 at once, in as many rows as they need (#263): the grid is as high as its rows and doesn't scroll.
    $artistAlbumCount = 9 # the fake server's $artistAlbums
    $albumTiles = @($albumsGrid.FindAll($scope::Descendants, $tileCondition))
    if ($albumTiles.Count -ne $artistAlbumCount) {
        Stop-Test 'Artist page' "The artist's albums grid shows $($albumTiles.Count) of the artist's $artistAlbumCount albums."
    }
    $gridScroll = $null
    foreach ($node in @($albumsGrid) + @($albumsGrid.FindAll($scope::Descendants, [System.Windows.Automation.Condition]::TrueCondition))) {
        $pattern = $null
        if ($node.TryGetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern, [ref] $pattern)) { $gridScroll = $pattern; break }
    }
    if ($gridScroll -and $gridScroll.Current.VerticalViewSize -lt 99.5) {
        Stop-Test 'Artist page' ("The artist's albums grid shows {0:0} % of its rows and scrolls for the rest." -f $gridScroll.Current.VerticalViewSize)
    }
    Write-Output ("The artist's albums grid shows all {0} albums at once{1}." -f $albumTiles.Count, $(if ($gridScroll) { ' and does not scroll' } else { '' }))

    # The similar artists fill one row (#264): of the 16, as many as fit in the width, the tiles grown so that
    # the row reaches the right margin, and none in a second row or cut off. The row is at the page's end:
    # scroll there first, and back afterwards.
    $similarList = Find-ById 'ArtistSimilar'
    # Off screen too, the tiles exist, so Tab reaches them before the page is scrolled there.
    $listItem = [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)
    $until = (Get-Date).AddSeconds(5)
    while (-not $similarList.FindFirst($scope::Descendants, $listItem) -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 200 }
    if (-not $similarList.FindFirst($scope::Descendants, $listItem)) {
        Stop-Test 'Artist page' "The similar artists have no tiles before the page is scrolled to them (off screen: $($similarList.Current.IsOffscreen))."
    }
    $parents = [System.Windows.Automation.TreeWalker]::ControlViewWalker
    $pageScroll = $null
    for ($node = $parents.GetParent($similarList); $node -and -not $pageScroll; $node = $parents.GetParent($node)) {
        $pattern = $null
        if ($node.TryGetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern, [ref] $pattern) -and $pattern.Current.VerticallyScrollable) { $pageScroll = $pattern }
    }
    if ($pageScroll) { $pageScroll.SetScrollPercent([System.Windows.Automation.ScrollPattern]::NoScroll, 100); Start-Sleep -Seconds 1 }
    $until = (Get-Date).AddSeconds(5)
    do {
        $tiles = @($similarList.FindAll($scope::Descendants, $listItem))
        if ($tiles.Count -eq 0) { Start-Sleep -Milliseconds 200 }
    } while ($tiles.Count -eq 0 -and (Get-Date) -lt $until)
    if ($tiles.Count -eq 0) { Stop-Test 'Artist page' 'The similar artists show no tiles.' }
    $listBounds = Get-Bounds $similarList
    $inner = $listBounds.Width - 72
    $tileWidth = (Get-Bounds $tiles[0]).Width
    $columns = [Math]::Max(1, [Math]::Floor(($inner + 16) / ($tileWidth + 16)))
    $rows = @($tiles | ForEach-Object { [Math]::Round((Get-Bounds $_).Top) } | Sort-Object -Unique)
    $lastRight = ($tiles | ForEach-Object { (Get-Bounds $_).Right } | Measure-Object -Maximum).Maximum
    $row = $columns * ($tileWidth + 16) - 16
    if ($tiles.Count -ne [Math]::Min($columns, 16) -or $rows.Count -ne 1 -or $lastRight -gt $listBounds.Right - 36 + 1 -or [Math]::Abs($inner - $row) -gt $columns + 2) {
        Stop-Test 'Artist page' ("The similar artists show {0} tiles of {1:0} px in {2} rows for {3} columns; the row ends at {4:0} px of {5:0} px." -f $tiles.Count, $tileWidth, $rows.Count, $columns, $lastRight, ($listBounds.Right - 36))
    }
    Write-Output ("The similar artists fill one row: {0} of 16 tiles of {1:0} px in {2:0} px." -f $tiles.Count, $tileWidth, $inner)
    if ($pageScroll) { $pageScroll.SetScrollPercent([System.Windows.Automation.ScrollPattern]::NoScroll, 0); Start-Sleep -Milliseconds 500 }

    # Back and forward (#176): the mouse's back button over the artist page's Play button (a control that
    # handles presses itself), its forward button, then Alt+Left.
    Add-Type -Namespace Smoke -Name Mouse -MemberDefinition @'
[DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
[DllImport("user32.dll")] public static extern void mouse_event(uint flags, int dx, int dy, uint data, System.UIntPtr extra);
'@
    function Send-MouseButton([System.Windows.Automation.AutomationElement] $over, [uint32] $button) {
        $r = Get-Bounds $over
        $null = [Smoke.Mouse]::SetCursorPos([int] ($r.X + $r.Width / 2), [int] ($r.Y + $r.Height / 2))
        [Smoke.Mouse]::mouse_event(0x0080, 0, 0, $button, [UIntPtr]::Zero) # XDOWN
        [Smoke.Mouse]::mouse_event(0x0100, 0, 0, $button, [UIntPtr]::Zero) # XUP
    }
    Send-MouseButton (Find-ById 'ArtistPlayButton') 1
    $playAlbum = Find-Button 'Play album'
    Send-MouseButton $playAlbum 2
    $null = Find-ById 'ArtistPlayButton'
    Add-Type -AssemblyName System.Windows.Forms
    [System.Windows.Forms.SendKeys]::SendWait('%{LEFT}')
    $null = Find-Button 'Play album'
    Test-Running 'after going back and forward'
    Write-Output 'The mouse back and forward buttons and Alt+Left move through the pages.'

    # The artist's genre is a link to its page (#265); back returns to the artist.
    Send-MouseButton (Find-Button 'Play album') 2
    $null = Find-ById 'ArtistPlayButton'
    $genreLink = Find-Element ([System.Windows.Automation.AndCondition]::new(
            [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Genre'),
            [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::Hyperlink))) "genre link on the artist page"
    $genreLink.GetCurrentPattern($invoke).Invoke()
    $null = Find-Button 'Play the genre'
    # The genre's songs are as wide as its albums (#351), like the artist page's top tracks (#266), and each
    # row has its heart.
    # The songs are below the window's bottom on the runner: the albums are measured first, then the page
    # is scrolled to its end (which moves the songs up, not sideways).
    $genreShelf = Get-Bounds (Find-ById 'GenreAlbums')
    $genreSongs = Find-ById 'GenreSongs'
    $genreScroll = $null
    for ($node = [System.Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($genreSongs); $node -and -not $genreScroll; $node = [System.Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($node)) {
        $pattern = $null
        if ($node.TryGetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern, [ref] $pattern) -and $pattern.Current.VerticallyScrollable) { $genreScroll = $pattern }
    }
    if ($genreScroll) { $genreScroll.SetScrollPercent([System.Windows.Automation.ScrollPattern]::NoScroll, 100); Start-Sleep -Milliseconds 500 }
    $songsBounds = Get-Bounds $genreSongs
    if ([Math]::Abs($songsBounds.Left - $genreShelf.Left) -gt 2 -or [Math]::Abs($songsBounds.Right - $genreShelf.Right) -gt 2) {
        Stop-Test 'Genre page' ("The songs span {0:0}-{1:0} px, the albums above {2:0}-{3:0} px." -f $songsBounds.Left, $songsBounds.Right, $genreShelf.Left, $genreShelf.Right)
    }
    $songHeart = [System.Windows.Automation.AndCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Favourite'),
        [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button))
    $until = (Get-Date).AddSeconds(5)
    do {
        $songHearts = $genreSongs.FindAll($scope::Descendants, $songHeart)
        if ($songHearts.Count -lt 1) { Start-Sleep -Milliseconds 200 }
    } while ($songHearts.Count -lt 1 -and (Get-Date) -lt $until)
    if ($songHearts.Count -lt 1) { Stop-Test 'Genre page' 'The songs show no hearts.' }
    Write-Output ("The genre's songs span the page like its albums ({0:0}-{1:0} px), {2} of them with a heart." -f $songsBounds.Left, $songsBounds.Right, $songHearts.Count)
    [System.Windows.Forms.SendKeys]::SendWait('%{LEFT}')
    $null = Find-ById 'ArtistPlayButton'
    Test-Running 'after following the genre link on the artist page'
    Write-Output "The artist's genre link opened the genre page."

    # Back and Forward return to the scroll position (#284): the artist page, scrolled to its end, is there
    # again after going to its genre and back with Alt+Left, and after Alt+Right and Alt+Left once more.
    function Get-ArtistPageScroll {
        $walker = [System.Windows.Automation.TreeWalker]::ControlViewWalker
        for ($node = $walker.GetParent((Find-ById 'ArtistSimilar')); $node; $node = $walker.GetParent($node)) {
            $pattern = $null
            if ($node.TryGetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern, [ref] $pattern) -and $pattern.Current.VerticallyScrollable) { return $pattern }
        }
        Stop-Test 'Scroll position' 'The artist page does not scroll in the test window.'
    }
    function Wait-ArtistPageAtEnd([string] $what) {
        $until = (Get-Date).AddSeconds(10)
        do {
            $percent = (Get-ArtistPageScroll).Current.VerticalScrollPercent
            if ($percent -ge 98) { return }
            Start-Sleep -Milliseconds 250
        } while ((Get-Date) -lt $until)
        Stop-Test 'Scroll position' ("The artist page is scrolled to {0:0}% {1}, not to its end." -f $percent, $what)
    }
    (Get-ArtistPageScroll).SetScrollPercent([System.Windows.Automation.ScrollPattern]::NoScroll, 100)
    Wait-ArtistPageAtEnd 'after scrolling it there'
    (Find-Element ([System.Windows.Automation.AndCondition]::new(
            [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Genre'),
            [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::Hyperlink))) "genre link on the artist page").GetCurrentPattern($invoke).Invoke()
    $null = Find-Button 'Play the genre'
    [System.Windows.Forms.SendKeys]::SendWait('%{LEFT}')
    $null = Find-ById 'ArtistPlayButton'
    Wait-ArtistPageAtEnd 'after going back to it'
    [System.Windows.Forms.SendKeys]::SendWait('%{RIGHT}')
    $null = Find-Button 'Play the genre'
    [System.Windows.Forms.SendKeys]::SendWait('%{LEFT}')
    $null = Find-ById 'ArtistPlayButton'
    Wait-ArtistPageAtEnd 'after going forward and back again'
    (Get-ArtistPageScroll).SetScrollPercent([System.Windows.Automation.ScrollPattern]::NoScroll, 0)
    Start-Sleep -Milliseconds 500
    Test-Running 'after going back to the scrolled artist page'
    Write-Output 'Back and Forward return the artist page to where it was scrolled.'

    # The buttons on the covers (#185), clicked with the mouse: pointing at a cover shows them, and a click on
    # one must not open the album or artist as well. Requests to the fake server show what was played.
    function Get-RequestCount([string] $pattern) {
        @($server | Receive-Job -Keep -ErrorAction SilentlyContinue | ForEach-Object { "$_" -replace '-', '' } | Where-Object { $_ -match $pattern }).Count
    }
    function Send-Click([System.Windows.Automation.AutomationElement] $element) {
        $r = Get-Bounds $element
        # SetCursorPos alone is no pointer input for WinUI, so the cover would not see the pointer come in:
        # start beside the target and move onto it with mouse input, as a hand on the mouse does.
        $null = [Smoke.Mouse]::SetCursorPos([int] ($r.X + $r.Width / 2) - 10, [int] ($r.Y + $r.Height / 2))
        for ($i = 0; $i -lt 10; $i++) {
            [Smoke.Mouse]::mouse_event(0x0001, 1, 0, 0, [UIntPtr]::Zero) # MOVE one pixel to the right
            Start-Sleep -Milliseconds 20
        }
        $null = [Smoke.Mouse]::SetCursorPos([int] ($r.X + $r.Width / 2), [int] ($r.Y + $r.Height / 2))
        Start-Sleep -Milliseconds 500
        [Smoke.Mouse]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero) # LEFTDOWN
        [Smoke.Mouse]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero) # LEFTUP
    }
    function Wait-Request([string] $pattern, [int] $before, [string] $what) {
        $until = (Get-Date).AddSeconds(10)
        while ((Get-RequestCount $pattern) -le $before -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 500 }
        if ((Get-RequestCount $pattern) -le $before) { Stop-Test 'Cover buttons' "$what, but Groovefin did not ask the server for it." }
    }

    # At home or away (#453): after signing in, Groovefin asked the server whether the PC is in its network.
    if ((Get-RequestCount '^GET /System/Endpoint') -lt 1) { Stop-Test 'Home network' 'After signing in, Groovefin did not ask the server whether this PC is in its home network (/System/Endpoint).' }
    Write-Output 'After signing in, Groovefin asked the server whether this PC is in its home network.'
    function Test-StayedOnList([System.Windows.Automation.Condition] $detailPage, [string] $what) {
        Start-Sleep -Seconds 2
        if ($window.FindFirst($scope::Descendants, $detailPage)) { Stop-Test 'Cover buttons' "$what also opened its page." }
    }
    $albumPage = [System.Windows.Automation.AndCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Play album'),
        [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button))
    $artistPage = [System.Windows.Automation.PropertyCondition]::new($automation::AutomationIdProperty, 'ArtistPlayButton')

    Select-Navigation 'Albums'
    Start-Sleep -Seconds 2
    Test-Accessibility 'albums'
    Test-TabOrder 'albums'
    Test-TilesFillRows 'Albums' 16
    # A letter jump (#390): the A–Z button offers the letters, and "A" asks the server where A starts. The fake
    # server counts all three albums before it, so the jump lands on the last one, with the focus on it.
    # Albums still has the order "Show all: Recently added" opened it in (#376), newest first; the A–Z button
    # shows only sorted by name from A to Z, so that order is chosen first.
    $sortBox = Find-Element ([System.Windows.Automation.AndCondition]::new(
            [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Sort by'),
            [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::ComboBox))) 'Albums sort box'
    $sortBox.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Start-Sleep -Milliseconds 500
    $byName = Find-Element ([System.Windows.Automation.AndCondition]::new(
            [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Name'),
            [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem))) 'Name sort option'
    $byName.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Start-Sleep -Milliseconds 500
    $sortExpand = $sortBox.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
    if ($sortExpand.Current.ExpandCollapseState -eq [System.Windows.Automation.ExpandCollapseState]::Expanded) { $sortExpand.Collapse() }
    $descendingToggle = (Find-Element ([System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Descending order')) 'descending order button').GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    if ($descendingToggle.Current.ToggleState -eq [System.Windows.Automation.ToggleState]::On) { $descendingToggle.Toggle() }
    Start-Sleep -Seconds 2
    $lettersBefore = Get-RequestCount 'nameLessThan=a'
    (Find-ById 'AlbumsLetterJump').GetCurrentPattern($invoke).Invoke()
    (Find-ById 'Letter_A').GetCurrentPattern($invoke).Invoke()
    Wait-Request 'nameLessThan=a' $lettersBefore 'The letter A was chosen on the Albums page'
    Start-Sleep -Seconds 1
    $jumped = [System.Windows.Automation.AutomationElement]::FocusedElement
    if ($jumped.Current.Name -notlike '*Album 3*') { Stop-Test 'Letter jump' "After the letter A the focus is on '$($jumped.Current.Name)', not on Album 3." }
    Write-Output "The letter A asked the server where A starts and focused '$($jumped.Current.Name)'."
    # Pressing the view toggle that is already on keeps it on, and the view stays: it used to turn off.
    $toggleState = [System.Windows.Automation.TogglePattern]::Pattern
    $viewToggles = foreach ($name in 'Grid view', 'List view') {
        Find-Element ([System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, $name)) "$name button"
    }
    $onToggle = $viewToggles | Where-Object { $_.GetCurrentPattern($toggleState).Current.ToggleState -eq [System.Windows.Automation.ToggleState]::On } | Select-Object -First 1
    if (-not $onToggle) { Stop-Test 'View toggle' 'On the Albums page neither Grid view nor List view is on.' }
    Add-Type -AssemblyName System.Windows.Forms
    $onToggle.SetFocus()
    [System.Windows.Forms.SendKeys]::SendWait(' ')
    Start-Sleep -Milliseconds 500
    if ($onToggle.GetCurrentPattern($toggleState).Current.ToggleState -ne [System.Windows.Automation.ToggleState]::On) {
        Stop-Test 'View toggle' "On the Albums page, pressing '$($onToggle.Current.Name)', which was already on, turned it off."
    }
    Write-Output "Pressing '$($onToggle.Current.Name)' again on the Albums page kept it on."
    $album2 = 'parentId=a{31}2'
    $reports = 'POST /Sessions/Playing'
    $reportsBefore = Get-RequestCount $reports
    $before = Get-RequestCount $album2
    Send-Click (Find-Button 'Play Album 2')
    Wait-Request $album2 $before 'The play button on the cover of Album 2 was clicked'
    Test-StayedOnList $albumPage 'The play button on the cover of Album 2'
    Test-Running 'after playing an album from its cover'
    if ((Get-RequestCount $reports) -le $reportsBefore) { Stop-Test 'Privacy mode' 'Playing Album 2 sent no report to the server, so the check in privacy mode below would prove nothing.' }


    # The song's title in a list row: the now playing bar may show the same title (as a link to the album).
    Send-Click (Find-Button 'Show the songs of Album 2')
    $titleCondition = [System.Windows.Automation.AndCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Track 2'),
        [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text))
    # A popup may have a window of its own, beside the main window: search all of Groovefin's windows.
    $walker = [System.Windows.Automation.TreeWalker]::ControlViewWalker
    $ownWindows = [System.Windows.Automation.PropertyCondition]::new($automation::ProcessIdProperty, $process.Id)
    $until = (Get-Date).AddSeconds(10)
    do {
        $titles = @($automation::RootElement.FindAll($scope::Children, $ownWindows) | ForEach-Object { $_.FindAll($scope::Descendants, $titleCondition) })
        # In a list row: the title's parent is the row's named group, and that one's the list item.
        $song = $titles | Where-Object { $walker.GetParent($walker.GetParent($_)).Current.ControlType -eq [System.Windows.Automation.ControlType]::ListItem } | Select-Object -First 1
        if (-not $song) { Start-Sleep -Milliseconds 500 }
    } while (-not $song -and (Get-Date) -lt $until)
    Save-Screenshot 'album-songs-popup'
    if (-not $song) {
        $found = ($titles | ForEach-Object { "in $($walker.GetParent($_).Current.ControlType.ProgrammaticName) '$($walker.GetParent($_).Current.Name)'" }) -join '; '
        Stop-Test 'Cover buttons' "The songs popup of Album 2 did not open or does not list 'Track 2' (found 'Track 2' $(if ($found) { $found } else { 'nowhere' }))."
    }
    $track2 = '/audio/c{31}2/universal'
    $before = Get-RequestCount $track2
    Send-Click $song
    Wait-Request $track2 $before "'Track 2' was clicked in the songs popup"
    [System.Windows.Forms.SendKeys]::SendWait('{ESC}')
    Test-StayedOnList $albumPage 'The songs popup of Album 2'
    Test-Running 'after playing a song from the songs popup'

    # Moves the pointer to x, y in small steps. Each step puts the cursor a pixel short and makes a real
    # one-pixel move onto the spot: SetCursorPos alone, or a pixel there and back, is no pointer input
    # for WinUI (see Send-Click).
    function Move-Pointer([int] $x, [int] $y, [int] $steps = 20) {
        $from = [System.Windows.Forms.Cursor]::Position
        for ($i = 1; $i -le $steps; $i++) {
            $null = [Smoke.Mouse]::SetCursorPos([int] ($from.X + ($x - $from.X) * $i / $steps) - 1, [int] ($from.Y + ($y - $from.Y) * $i / $steps))
            [Smoke.Mouse]::mouse_event(0x0001, 1, 0, 0, [UIntPtr]::Zero) # MOVE
            Start-Sleep -Milliseconds 20
        }
        Start-Sleep -Milliseconds 500
    }
    # The colours on screen within an element, every other pixel, and the share of them two such lists differ in.
    function Get-Pixels([System.Windows.Automation.AutomationElement] $element) {
        Add-Type -AssemblyName System.Drawing
        $r = Get-Bounds $element
        $bitmap = [System.Drawing.Bitmap]::new([int] $r.Width, [int] $r.Height)
        $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
        $graphics.CopyFromScreen([int] $r.X, [int] $r.Y, 0, 0, $bitmap.Size)
        $pixels = for ($x = 0; $x -lt $bitmap.Width; $x += 2) { for ($y = 0; $y -lt $bitmap.Height; $y += 2) { $bitmap.GetPixel($x, $y).ToArgb() } }
        $graphics.Dispose()
        $bitmap.Dispose()
        , $pixels
    }
    # The share of strongly blue pixels: the accent-coloured play button has them in every state (normal,
    # pointed at, pressed), the grey cover behind it and the tile's hover tint have none.
    function Get-BlueShare([int[]] $pixels) {
        @($pixels | Where-Object { ($_ -band 0xFF) -gt 120 -and (($_ -band 0xFF) - (($_ -shr 16) -band 0xFF)) -gt 60 }).Count / [Math]::Max(1, $pixels.Count)
    }

    # A genre from the play button on its card (#191).
    Select-Navigation 'Genres'
    Start-Sleep -Seconds 2
    Test-Accessibility 'genres'
    Test-TilesFillRows 'Genres' 12
    $genreTracks = 'genreIds=e{32}'
    $before = Get-RequestCount $genreTracks
    Send-Click (Find-Button 'Play Genre')
    Wait-Request $genreTracks $before 'The play button on the card of Genre was clicked'
    Test-StayedOnList ([System.Windows.Automation.AndCondition]::new(
            [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Play the genre'),
            [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button))) 'The play button on the card of Genre'
    Test-Running 'after playing a genre from its card'

    # The genres show as a list too (#450): List view turns the 88 px cards into rows, Grid view brings them
    # back. Pressed with the keyboard, as a user does, so the Click handlers run.
    function Get-GenreItemHeight {
        $item = @($window.FindAll($scope::Descendants, [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem))) |
            Where-Object { $_.Current.Name -eq 'Genre' } | Select-Object -First 1
        if ($item) { (Get-Bounds $item).Height } else { 0 }
    }
    function Switch-GenresView([string] $id, [scriptblock] $done, [string] $what) {
        Add-Type -AssemblyName System.Windows.Forms
        (Find-ById $id).SetFocus()
        [System.Windows.Forms.SendKeys]::SendWait(' ')
        $until = (Get-Date).AddSeconds(10)
        do { Start-Sleep -Milliseconds 300; $height = Get-GenreItemHeight } while (-not (& $done $height) -and (Get-Date) -lt $until)
        if (-not (& $done $height)) { Stop-Test 'Genres list view' "After $what was pressed, the item 'Genre' is $height px high." }
        $height
    }
    $cardHeight = Get-GenreItemHeight
    $rowHeight = Switch-GenresView 'ListViewToggle' { param($h) $h -gt 0 -and $h -lt 70 } 'List view'
    $null = Switch-GenresView 'GridViewToggle' { param($h) $h -ge 80 } 'Grid view'
    Write-Output "List view shows the genres as rows ('Genre': $rowHeight px high, $cardHeight px as a card), and Grid view shows the cards again."

    Select-Navigation 'Artists'
    Start-Sleep -Seconds 2
    Test-Accessibility 'artists'
    Test-TilesFillRows 'Artists' 16
    $playArtist = Find-Button 'Play Artist'
    $artistTile = Find-Element ([System.Windows.Automation.AndCondition]::new(
            [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Artist'),
            [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem))) "tile of Artist"
    $tile = Get-Bounds $artistTile
    Move-Pointer ([int] ($tile.X + $tile.Width / 2)) ([int] $tile.Y - 40)
    $untouched = Get-BlueShare (Get-Pixels $playArtist)
    if ($untouched -gt 0.05) { Stop-Test 'Cover buttons' "The play button showed on the image of Artist before the pointer was on it (blue on $('{0:P0}' -f $untouched))." }
    $artistTracks = 'artistIds=d{32}'
    $before = Get-RequestCount $artistTracks
    Send-Click $playArtist
    Wait-Request $artistTracks $before 'The play button on the image of Artist was clicked'
    Test-StayedOnList $artistPage 'The play button on the image of Artist'
    Test-Running 'after playing an artist from its image'

    # The buttons go again once the pointer has left the cover, also through a corner of the round image,
    # which is still inside the cover's square bounds (#187).
    $showing = Get-BlueShare (Get-Pixels $playArtist)
    Move-Pointer ([int] $tile.X - 30) ([int] $tile.Y - 30)
    Start-Sleep -Milliseconds 700 # the button's tooltip fades out
    $remaining = Get-BlueShare (Get-Pixels $playArtist)
    Save-Screenshot 'artist-after-hover'
    $at = [System.Windows.Forms.Cursor]::Position
    Write-Output "Pointer at $($at.X),$($at.Y); the artist tile is at $($tile.X),$($tile.Y), $($tile.Width)x$($tile.Height)."
    Write-Output ('Play button on the artist image: blue on {0:P0} of it on hover and {1:P0} once the pointer has left.' -f $showing, $remaining)
    if ($showing -lt 0.3) { Stop-Test 'Cover buttons' 'The play button did not show while the pointer was on the image of Artist.' }
    if ($remaining -gt 0.05) { Stop-Test 'Cover buttons' 'The play button stayed visible after the pointer left the image of Artist through a corner.' }
    # The clicked play button hides with the others and gives focus to its tile. A hidden button that keeps
    # focus shows them all again once that focus turns into keyboard focus, wherever the pointer is (#236).
    if ($playArtist.Current.HasKeyboardFocus) { Stop-Test 'Cover buttons' 'The hidden play button of Artist kept the focus after the pointer left the image.' }

    # First let the artist's tracks finish: on the runner each fails at the audio output a few seconds after
    # the last, and one failing during the sweep kept the button showing (#238). Done once no new failure
    # was logged for 5 seconds (at once with a sound card), at most 20.
    $settle = (Get-Date).AddSeconds(20)
    $failures = -1
    do {
        $count = @(Select-String -Path (Get-AppLog).FullName -Pattern 'Playback of .* failed' -ErrorAction SilentlyContinue).Count
        if ($count -eq $failures) { break }
        $failures = $count
        Start-Sleep -Seconds 5
    } while ((Get-Date) -lt $settle)
    Write-Output "Playback settled before the sweep ($failures failed tracks in the log)."

    # A quick sweep, as across a row of artists: back onto the image, then in a few big steps into the gap
    # between the circle and its square bounds, beside the top right. The button must be gone there already.
    # The page may have moved since (the playback error's InfoBar): take the tile's place again. The image is
    # as wide as the tile, which grows to fill the row (#232): the points are fractions of its width.
    $tile = Get-Bounds $artistTile
    Move-Pointer ([int] ($tile.X + $tile.Width / 2)) ([int] ($tile.Y + $tile.Width / 2))
    $back = Get-BlueShare (Get-Pixels $playArtist)
    $at = [System.Windows.Forms.Cursor]::Position
    $button = Get-Bounds $playArtist
    try {
        Add-Type -AssemblyName WindowsBase
        $under = $automation::FromPoint([System.Windows.Point]::new($at.X, $at.Y))
        $what = "$($under.Current.ControlType.ProgrammaticName) '$($under.Current.Name)' ($($under.Current.ClassName))"
    }
    catch { $what = "nothing known ($($_.Exception.Message))" }
    Write-Output "Back on the image: pointer at $($at.X),$($at.Y) over $what; tile at $($tile.X),$($tile.Y); play button at $($button.X),$($button.Y), $($button.Width)x$($button.Height)."
    Save-Screenshot 'artist-back-on-image'
    Move-Pointer ([int] ($tile.X + $tile.Width * 0.94)) ([int] ($tile.Y + $tile.Width * 0.11)) 3
    # The button must go by itself; the bug (#187) kept it for good. Allow 2 seconds: on the runner the
    # artist's second track fails about now, and handling that can hold the UI thread past a fixed wait,
    # before the pointer's last moves arrive (#234).
    $swept = Get-Date
    do {
        Start-Sleep -Milliseconds 250
        $inGap = Get-BlueShare (Get-Pixels $playArtist)
    } while ($inGap -gt 0.05 -and ((Get-Date) - $swept).TotalSeconds -lt 2)
    Write-Output ('Watched the play button for {0:0.0} s after the sweep.' -f ((Get-Date) - $swept).TotalSeconds)
    Write-Output ('Play button after a quick sweep: {0:P0} back on the image, {1:P0} with the pointer beside the circle.' -f $back, $inGap)
    if ($back -lt 0.3) { Stop-Test 'Cover buttons' 'The play button did not show again when the pointer came back onto the image of Artist.' }
    if ($inGap -gt 0.05) {
        # Why it stays: the buttons also show while one has keyboard focus.
        $focused = [System.Windows.Automation.AutomationElement]::FocusedElement
        Write-Output ("Keyboard focus: on the play button {0}; focused element {1} '{2}' ({3})." -f $playArtist.Current.HasKeyboardFocus, $focused.Current.ControlType.ProgrammaticName, $focused.Current.Name, $focused.Current.AutomationId)
        Save-Screenshot 'artist-after-sweep'
        Stop-Test 'Cover buttons' 'The play button stayed visible with the pointer beside the round image of Artist, after a quick sweep.'
    }
    Move-Pointer ([int] ($tile.X + 150)) ([int] $tile.Y - 40)
    Write-Output 'The cover buttons play an album, a genre and an artist, and the songs popup plays a song, without opening their pages; they go once the pointer has left.'

    # Privacy mode (#234): with the title bar button on, playing sends no report to the server. Turning it on
    # ends the current track's report; counted from after that. After the cover buttons' checks: done before
    # them, the artist's play button stayed after the sweep (#238).
    Select-Navigation 'Albums'
    Start-Sleep -Seconds 2
    $privacyToggle = (Find-ById 'PrivacyButton').GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    $privacyToggle.Toggle()
    if ($privacyToggle.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::On) { Stop-Test 'Privacy mode' 'The privacy mode button did not turn on.' }
    Start-Sleep -Seconds 1
    $reportsBefore = Get-RequestCount $reports
    $before = Get-RequestCount $album2
    Send-Click (Find-Button 'Play Album 2')
    Wait-Request $album2 $before 'The play button on the cover of Album 2 was clicked in privacy mode'
    Start-Sleep -Seconds 3
    $reported = (Get-RequestCount $reports) - $reportsBefore
    $privacyToggle.Toggle()
    if ($reported -gt 0) { Stop-Test 'Privacy mode' "In privacy mode, playing Album 2 still sent $reported report(s) to the server." }
    Write-Output 'Playing an album is reported to the server, and in privacy mode it is not.'

    # Favourites (#202): each tab shows its own list, also after other tabs. The fake server has a favourite
    # of each kind; a hidden list is not in the automation tree. The tabs are selected through UI Automation:
    # on the runner a mouse click on a SelectorBarItem selects nothing (three clicks in a row did not). The
    # bar raises SelectionChanged the same way for both.
    Select-Navigation 'Favourites'
    $favouriteLists = [ordered] @{ Songs = 'Favourite songs'; Albums = 'Favourite albums'; Artists = 'Favourite artists' }
    $null = Find-Element ([System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, $favouriteLists.Songs)) 'list of favourite songs'
    foreach ($tab in 'Albums', 'Artists', 'Songs', 'Artists', 'Albums', 'Songs') {
        (Find-ById "Favourites$($tab)Tab").GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
        $until = (Get-Date).AddSeconds(5)
        do {
            Start-Sleep -Milliseconds 300
            $shown = @($favouriteLists.Keys | Where-Object {
                    $window.FindFirst($scope::Descendants, [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, $favouriteLists[$_]))
                })
        } while (($shown.Count -ne 1 -or $shown[0] -ne $tab) -and (Get-Date) -lt $until)
        if ($shown.Count -ne 1 -or $shown[0] -ne $tab) {
            Stop-Test 'Favourites' "The $tab tab of the favourites shows: $(if ($shown) { $shown -join ', ' } else { 'no list' })."
        }
    }
    Write-Output 'Each favourites tab shows its own list.'
    # The Songs tab is a table like a playlist's (#359): Title, Artist and Album labels, each row's title after
    # the cover and under the Title label, its album under the Album label. Searched in the list only: the now
    # playing bar may show the same title.
    Start-Sleep -Seconds 1
    $favouriteSongs = Find-ById 'FavouritesSongs'
    $favouriteLabels = [ordered] @{}
    foreach ($column in 'Title', 'Artist', 'Album') {
        $favouriteLabels[$column] = (Find-ById 'MainContent').FindFirst($scope::Descendants,
            [System.Windows.Automation.PropertyCondition]::new($automation::AutomationIdProperty, "FavouritesColumn$column"))
        if (-not $favouriteLabels[$column] -or $favouriteLabels[$column].Current.Name -cne $column) {
            Stop-Test 'Favourites columns' "The favourite songs have no '$column' column header."
        }
    }
    foreach ($cell in @(@{ Column = 'Title'; Text = 'Track 1' }, @{ Column = 'Album'; Text = 'Album 1' })) {
        $text = $favouriteSongs.FindFirst($scope::Descendants, [System.Windows.Automation.AndCondition]::new(
                [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, $cell.Text),
                [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text)))
        $labelLeft = (Get-Bounds $favouriteLabels[$cell.Column]).Left
        if (-not $text -or [Math]::Abs((Get-Bounds $text).Left - $labelLeft) -gt 2) {
            Stop-Test 'Favourites columns' "The favourite songs don't show '$($cell.Text)' under the $($cell.Column) header (header at $labelLeft px, text at $(if ($text) { (Get-Bounds $text).Left } else { 'none' }))."
        }
    }
    $favouriteTitleInset = (Get-Bounds $favouriteLabels.Title).Left - (Get-Bounds $favouriteSongs).Left
    if ($favouriteTitleInset -lt 80) {
        Stop-Test 'Favourites columns' "The favourite songs' titles start $favouriteTitleInset px into the list: no room for the cover before them."
    }
    Write-Output "The favourite songs are a table: titles and albums under their headers, the titles after the cover ($favouriteTitleInset px into the list)."
    Save-Screenshot 'favourites'
    Test-Accessibility 'favourites'
    Test-TabOrder 'favourites'

    # On repeat (#251): the runner plays nothing to the end (no sound card) and the fake server's tracks have
    # no play counts, so the page loads, reads the plays from the server and says it has none yet.
    Select-Navigation 'On repeat'
    $null = Find-ById 'OnRepeatEmpty'
    Write-Output 'On repeat opens and says it has no songs yet.'
    Test-Accessibility 'on-repeat'

    # Statistics (#382): the title bar's button between privacy mode and Settings opens them and is checked there.
    # The runner's plays do not count (no sound card) and the fake server's songs have no play counts, so each
    # period says it has none. Year and All time show their periods; the checked button returns to On repeat,
    # and Ctrl+I opens the statistics again.
    $statisticsToggle = (Find-ById 'StatisticsButton').GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    $statisticsToggle.Toggle()
    $null = Find-ById 'StatisticsRanges'
    Start-Sleep -Seconds 1
    if ($statisticsToggle.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::On) { Stop-Test 'Statistics' 'The title bar''s Statistics button is not checked on the statistics page.' }
    function Test-StatisticsPeriod([string] $rangeId, [string] $expected) {
        (Find-ById $rangeId).GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
        $until = (Get-Date).AddSeconds(10)
        do {
            Start-Sleep -Milliseconds 250
            $period = (Find-ById 'StatisticsPeriod').Current.Name
        } while ($period -ne $expected -and (Get-Date) -lt $until)
        if ($period -ne $expected) { Stop-Test 'Statistics' "After choosing $rangeId the period is '$period', not '$expected'." }
        $null = Find-ById 'StatisticsEmpty'
    }
    $null = Find-ById 'StatisticsEmpty'
    Test-StatisticsPeriod 'StatisticsYearRange' ((Get-Date).Year.ToString())
    Save-Screenshot 'statistics'
    Test-Accessibility 'statistics'
    Test-TabOrder 'statistics'
    Test-StatisticsPeriod 'StatisticsAllTimeRange' 'All time'
    Write-Output 'The Statistics button opened the statistics and is checked; Year and All time show their periods, with no plays yet.'
    $statisticsToggle.Toggle()
    $null = Find-ById 'OnRepeatEmpty'
    Start-Sleep -Seconds 1
    if ($statisticsToggle.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::Off) { Stop-Test 'Statistics' 'The checked Statistics button did not return to On repeat, or is still checked there.' }
    [System.Windows.Forms.SendKeys]::SendWait('^i')
    $null = Find-ById 'StatisticsRanges'
    Start-Sleep -Seconds 1
    if ($statisticsToggle.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::On) { Stop-Test 'Statistics' 'Ctrl+I did not open the statistics, or their button is not checked.' }
    Write-Output 'The checked Statistics button returned to On repeat, unchecked, and Ctrl+I opened the statistics again.'

    # Mixes (#401): the runner has none at first. New mix opens the editor, where a name is enough; Save opens
    # the mix, whose rules (every song, random) pick the fake server's two songs. Back on Mixes it is listed.
    Select-Navigation 'Mixes'
    $null = Find-ById 'MixesEmpty'
    Test-Accessibility 'mixes'
    (Find-ById 'MixesNewButton').GetCurrentPattern($invoke).Invoke()
    $mixName = Find-ById 'MixNameBox'
    Start-Sleep -Milliseconds 500
    Test-Accessibility 'mix-editor'
    Set-Text $mixName 'Smoke mix'
    Start-Sleep -Milliseconds 300
    (Find-Button 'Save').GetCurrentPattern($invoke).Invoke()
    $mixEntries = Find-ById 'MixEntries'
    $listItem = [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)
    $until = (Get-Date).AddSeconds(10)
    do {
        $mixRows = @($mixEntries.FindAll($scope::Descendants, $listItem))
        if ($mixRows.Count -lt 2) { Start-Sleep -Milliseconds 300 }
    } while ($mixRows.Count -lt 2 -and (Get-Date) -lt $until)
    if ($mixRows.Count -ne 2) { Stop-Test 'Mixes' "The new mix shows $($mixRows.Count) songs, not the fake server's 2." }
    $mixSummary = (Find-ById 'MixSummary').Current.Name
    Test-Running 'after making a mix'
    Write-Output "A new mix picked the fake server's 2 songs ($mixSummary)."
    # Each song shows its album's cover before the title (#451), as in a playlist: the Title label starts where
    # the titles do, with the rank and the cover before them.
    $mixTitleLabel = Find-ById 'MixColumnTitle'
    $mixRowTitle = @($mixEntries.FindAll($scope::Descendants, [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text))) |
        Where-Object { $_.Current.Name -like 'Track *' } | Select-Object -First 1
    if (-not $mixRowTitle) { Stop-Test 'Mix covers' "The mix's rows show no song title." }
    $mixLabelLeft = (Get-Bounds $mixTitleLabel).Left
    $mixTitleLeft = (Get-Bounds $mixRowTitle).Left
    if ([Math]::Abs($mixTitleLeft - $mixLabelLeft) -gt 2) {
        Stop-Test 'Mix covers' "The mix's titles don't start under the Title header (header at $mixLabelLeft px, title at $mixTitleLeft px)."
    }
    $coverRoom = $mixTitleLeft - (Get-Bounds $mixRows[0]).Left
    if ($coverRoom -lt 90) { Stop-Test 'Mix covers' "The mix's titles start $coverRoom px into the row: no room for the cover before them." }
    Write-Output "The mix's titles start $coverRoom px into the row, after the cover, under the Title header."
    Test-Accessibility 'mix'
    Select-Navigation 'Mixes'
    $null = Find-Button 'Play Smoke mix'
    Write-Output 'The Mixes page lists the new mix.'

    # A playlist's tracks are a table like the album's (#245): a header with the Title, Artist and Album
    # labels, each row's album under the Album label, and a divider between the Title and Artist columns,
    # read from the screen as for the album (#220).
    Select-Navigation 'Playlists'
    $until = (Get-Date).AddSeconds(10)
    do {
        $playlistTile = @($window.FindAll($scope::Descendants, [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem))) |
            Where-Object { $_.Current.Name -like 'Road trip*' } | Select-Object -First 1
        if (-not $playlistTile) { Start-Sleep -Milliseconds 500 }
    } while (-not $playlistTile -and (Get-Date) -lt $until)
    if (-not $playlistTile) { Stop-Test 'Playlist columns' "The playlist 'Road trip' was not found on the playlists page." }

    # The playlists show as a list too (#449): the List view toggle turns the tiles into rows, and the row
    # opens the playlist below. Pressed with the keyboard, as a user does, so its Click handler runs.
    $tileHeight = (Get-Bounds $playlistTile).Height
    Add-Type -AssemblyName System.Windows.Forms
    (Find-ById 'ListViewToggle').SetFocus()
    [System.Windows.Forms.SendKeys]::SendWait(' ')
    $until = (Get-Date).AddSeconds(10)
    do {
        Start-Sleep -Milliseconds 300
        $playlistTile = @($window.FindAll($scope::Descendants, [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem))) |
            Where-Object { $_.Current.Name -like 'Road trip*' } | Select-Object -First 1
        $rowHeight = if ($playlistTile) { (Get-Bounds $playlistTile).Height } else { $tileHeight }
    } while ($rowHeight -ge 100 -and (Get-Date) -lt $until)
    if ($rowHeight -ge 100) {
        Stop-Test 'Playlists list view' "After List view was pressed, 'Road trip' is still $rowHeight px high (as a tile: $tileHeight px), not a row."
    }
    Write-Output "List view shows the playlists as rows ('Road trip': $rowHeight px high, $tileHeight px as a tile)."

    $pattern = $null
    if ($playlistTile.TryGetCurrentPattern($invoke, [ref] $pattern)) { $pattern.Invoke() }
    else {
        Add-Type -AssemblyName System.Windows.Forms
        $playlistTile.SetFocus()
        [System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
    }
    # The header shows once the tracks have loaded; the page with its old list never shows one.
    $until = (Get-Date).AddSeconds(10)
    do {
        $titleLabel = (Find-ById 'MainContent').FindFirst($scope::Descendants,
            [System.Windows.Automation.PropertyCondition]::new($automation::AutomationIdProperty, 'PlaylistColumnTitle'))
        if (-not $titleLabel -or $titleLabel.Current.IsOffscreen) { Start-Sleep -Milliseconds 500 }
    } while ((-not $titleLabel -or $titleLabel.Current.IsOffscreen) -and (Get-Date) -lt $until)
    Start-Sleep -Seconds 1
    $columnLabels = [ordered] @{}
    foreach ($column in 'Title', 'Artist', 'Album') {
        $columnLabels[$column] = (Find-ById 'MainContent').FindFirst($scope::Descendants,
            [System.Windows.Automation.PropertyCondition]::new($automation::AutomationIdProperty, "PlaylistColumn$column"))
        if (-not $columnLabels[$column] -or $columnLabels[$column].Current.Name -cne $column) {
            Stop-Test 'Playlist columns' "The playlist's track list has no '$column' column header."
        }
    }
    $rowAlbum = (Find-ById 'MainContent').FindFirst($scope::Descendants, [System.Windows.Automation.AndCondition]::new(
            [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Album 1'),
            [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text)))
    $albumLabelLeft = (Get-Bounds $columnLabels.Album).Left
    if (-not $rowAlbum -or [Math]::Abs((Get-Bounds $rowAlbum).Left - $albumLabelLeft) -gt 2) {
        Stop-Test 'Playlist columns' "The playlist's rows don't show their album under the Album header (header at $albumLabelLeft px, album at $(if ($rowAlbum) { (Get-Bounds $rowAlbum).Left } else { 'none' }))."
    }
    # Each row shows its album's cover before the title (#262); the Title label starts where the titles do.
    # Searched in the list only: the now playing bar may show the same title.
    $rowTitle = (Find-ById 'PlaylistEntries').FindFirst($scope::Descendants, [System.Windows.Automation.AndCondition]::new(
            [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Track 1'),
            [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text)))
    $titleLabelLeft = (Get-Bounds $columnLabels.Title).Left
    if (-not $rowTitle -or [Math]::Abs((Get-Bounds $rowTitle).Left - $titleLabelLeft) -gt 2) {
        Stop-Test 'Playlist columns' "The playlist's titles don't start under the Title header (header at $titleLabelLeft px, title at $(if ($rowTitle) { (Get-Bounds $rowTitle).Left } else { 'none' }))."
    }
    $listLeft = (Get-Bounds (Find-ById 'PlaylistEntries')).Left
    if ((Get-Bounds $rowTitle).Left - $listLeft -lt 100) {
        Stop-Test 'Playlist columns' "The playlist's titles start $((Get-Bounds $rowTitle).Left - $listLeft) px into the list: no room for the cover before them."
    }
    Write-Output "The playlist's titles start under their header, after the cover ($((Get-Bounds $rowTitle).Left - $listLeft) px into the list)."
    Add-Type -AssemblyName System.Drawing
    $titleLabelBounds = Get-Bounds $columnLabels.Title
    $artistLabelBounds = Get-Bounds $columnLabels.Artist
    $gapWidth = [int] ($artistLabelBounds.Left - $titleLabelBounds.Right) - 8
    $contrast = 0
    if ($gapWidth -gt 1) {
        $gap = [System.Drawing.Bitmap]::new($gapWidth, 1)
        $graphics = [System.Drawing.Graphics]::FromImage($gap)
        $graphics.CopyFromScreen([int] $titleLabelBounds.Right + 4, [int] ($titleLabelBounds.Top + $titleLabelBounds.Height / 2), 0, 0, $gap.Size)
        $graphics.Dispose()
        $background = $gap.GetPixel(0, 0)
        for ($x = 1; $x -lt $gap.Width; $x++) {
            $pixel = $gap.GetPixel($x, 0)
            $contrast = [Math]::Max($contrast, [Math]::Max([Math]::Abs($pixel.R - $background.R),
                    [Math]::Max([Math]::Abs($pixel.G - $background.G), [Math]::Abs($pixel.B - $background.B))))
        }
        $gap.Dispose()
    }
    if ($contrast -lt 6) {
        Stop-Test 'Playlist columns' "The playlist's column header has no divider between the Title and Artist columns (contrast $contrast in a $gapWidth px strip)."
    }
    Write-Output "The playlist's tracks have the album's columns, with a divider between them ($contrast levels against the background)."
    Test-Accessibility 'playlist'

    # Reverse order (#267): the button shows the playlist last entry first, numbered as in the playlist's own
    # order ("2, Track 2, ..." on top), and again in order when pressed once more. Each row's named group
    # inside its list item reads its number first.
    function Get-FirstEntry {
        $list = Find-ById 'PlaylistEntries'
        $row = @($list.FindAll($scope::Descendants, [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::Group))) |
            Where-Object { $_.Current.Name -match '^\d+, ' } | Select-Object -First 1
        if ($row) { $row.Current.Name } else { '' }
    }
    function Test-FirstEntry([string] $prefix, [string] $what) {
        $until = (Get-Date).AddSeconds(10)
        while (-not (Get-FirstEntry).StartsWith($prefix) -and (Get-Date) -lt $until -and -not $process.HasExited) { Start-Sleep -Milliseconds 300 }
        if (-not (Get-FirstEntry).StartsWith($prefix)) { Stop-Test 'Playlist order' "The playlist's first row is '$(Get-FirstEntry)' $what, not '$prefix...'." }
    }
    Test-FirstEntry '1, Track 1' 'at first'
    $reverse = Find-ById 'PlaylistReverseButton'
    $reverse.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()
    Test-FirstEntry '2, Track 2' 'in reverse order'
    $reverse.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()
    Test-FirstEntry '1, Track 1' 'back in order'
    Test-Running 'after reversing the playlist'
    Write-Output 'The playlist showed its last track first in reverse order, and in order again.'

    # Several entries (#295): a real Ctrl+click on the second entry adds it to the selection, the menu then acts
    # on both (removing them, queueing, favourites; no moves and no "Play" from one entry), and Esc clears it.
    $selectionItem = [System.Windows.Automation.SelectionItemPattern]::Pattern
    function Get-EntryRows {
        @((Find-ById 'PlaylistEntries').FindAll($scope::Descendants,
                [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)))
    }
    function Get-SelectedCount { @(Get-EntryRows | Where-Object { $_.GetCurrentPattern($selectionItem).Current.IsSelected }).Count }
    function Find-MenuItem([string] $name) {
        $condition = [System.Windows.Automation.AndCondition]::new(
            [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, $name),
            [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::MenuItem))
        foreach ($appWindow in $automation::RootElement.FindAll($scope::Children, $appWindows)) {
            if ($found = $appWindow.FindFirst($scope::Descendants, $condition)) { return $found }
        }
        $null
    }
    $rows = Get-EntryRows
    if ($rows.Count -lt 2) { Stop-Test 'Playlist selection' "The playlist shows $($rows.Count) entries, not 2." }
    $rows[0].GetCurrentPattern($selectionItem).Select()
    # Focus first: keys go to the foreground window, and a Ctrl pressed while another window has it never
    # reaches the app (the click alone then plays the entry).
    $rows[0].SetFocus()
    $secondBounds = Get-Bounds $rows[1]
    $null = [Smoke.Input]::SetCursorPos([int] ($secondBounds.X + $secondBounds.Width / 2), [int] ($secondBounds.Y + $secondBounds.Height / 2))
    Start-Sleep -Milliseconds 200
    [Smoke.Input]::keybd_event(0x11, 0, 0, [UIntPtr]::Zero) # VK_CONTROL down
    Start-Sleep -Milliseconds 100
    [Smoke.Input]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero) # LEFTDOWN
    Start-Sleep -Milliseconds 50
    [Smoke.Input]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero) # LEFTUP
    Start-Sleep -Milliseconds 50
    [Smoke.Input]::keybd_event(0x11, 0, 2, [UIntPtr]::Zero) # up
    $until = (Get-Date).AddSeconds(5)
    while ((Get-SelectedCount) -ne 2 -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 250 }
    if ((Get-SelectedCount) -ne 2) {
        $focused = [System.Windows.Automation.AutomationElement]::FocusedElement
        $selectedNames = @(Get-EntryRows | Where-Object { $_.GetCurrentPattern($selectionItem).Current.IsSelected } | ForEach-Object { $_.Current.Name })
        Stop-Test 'Playlist selection' "After a Ctrl+click on the second entry, $($selectedNames.Count) entries are selected, not 2 ($($selectedNames -join '; ')); focus on $($focused.Current.ControlType.ProgrammaticName) '$($focused.Current.Name)' in process $($focused.Current.ProcessId) (the app is $($process.Id))."
    }
    Test-Accessibility 'playlist-selection'
    # The menu as for the song's info: a right-click on the second entry, else Shift+F10 on it.
    function Wait-RemoveItem {
        $until = (Get-Date).AddSeconds(5)
        while (-not ($found = Find-MenuItem 'Remove from playlist') -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 250 }
        $found
    }
    $null = [Smoke.Input]::SetCursorPos([int] ($secondBounds.X + $secondBounds.Width / 2), [int] ($secondBounds.Y + $secondBounds.Height / 2))
    Start-Sleep -Milliseconds 200
    [Smoke.Input]::mouse_event(0x0008, 0, 0, 0, [UIntPtr]::Zero) # RIGHTDOWN
    Start-Sleep -Milliseconds 50
    [Smoke.Input]::mouse_event(0x0010, 0, 0, 0, [UIntPtr]::Zero) # RIGHTUP
    if (-not ($remove = Wait-RemoveItem)) {
        Write-MenuDiagnostics 'a right-click on two selected entries'
        Stop-Test 'Playlist selection' "A right-click on two selected entries ($(Get-SelectedCount) selected now) opened no menu with 'Remove from playlist'."
    }
    # From the keyboard too: Shift+F10 starts on the focused row's container, which has no DataContext (#295).
    [System.Windows.Forms.SendKeys]::SendWait('{ESC}')
    $until = (Get-Date).AddSeconds(5)
    while ((Find-MenuItem 'Remove from playlist') -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 250 }
    $rows[1].SetFocus()
    [System.Windows.Forms.SendKeys]::SendWait('+{F10}')
    if (-not ($remove = Wait-RemoveItem)) {
        Write-MenuDiagnostics 'Shift+F10 on two selected entries'
        Stop-Test 'Playlist selection' "Shift+F10 on two selected entries ($(Get-SelectedCount) selected now) opened no menu with 'Remove from playlist'."
    }
    foreach ($name in 'Play now', 'Add to queue') {
        if (-not (Find-MenuItem $name)) { Stop-Test 'Playlist selection' "The menu of two entries has no '$name'." }
    }
    if (-not (Find-MenuItem 'Add to favourites') -and -not (Find-MenuItem 'Remove from favourites')) {
        Stop-Test 'Playlist selection' 'The menu of two entries has no favourites entry.'
    }
    foreach ($name in 'Play', 'Move up', 'Move down') {
        if (Find-MenuItem $name) { Stop-Test 'Playlist selection' "The menu of two entries offers '$name', which is for one entry." }
    }
    if ((Get-SelectedCount) -ne 2) { Stop-Test 'Playlist selection' "Opening the menu left $(Get-SelectedCount) entries selected, not 2." }
    # Adding the two entries to their own playlist asks first (#312): both are in it already. Cancel adds nothing.
    $addToPlaylist = Find-MenuItem 'Add to playlist'
    if (-not $addToPlaylist) { Stop-Test 'Duplicate warning' "The menu of two entries has no 'Add to playlist'." }
    $addToPlaylist.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $until = (Get-Date).AddSeconds(10)
    while (-not ($roadTrip = Find-MenuItem 'Road trip') -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 250 }
    if (-not $roadTrip) {
        Write-MenuDiagnostics "'Add to playlist' expanded"
        Stop-Test 'Duplicate warning' "'Add to playlist' does not offer the playlist 'Road trip'."
    }
    $addsBefore = Get-RequestCount '^POST /Playlists/9{32}/Items'
    $roadTrip.GetCurrentPattern($invoke).Invoke()
    $null = Find-Element ([System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Already in the playlist')) 'question about songs already in the playlist'
    $null = Find-Button 'Add again'
    Test-Accessibility 'duplicate-warning'
    (Find-Button 'Cancel').GetCurrentPattern($invoke).Invoke()
    $until = (Get-Date).AddSeconds(5)
    while ($window.FindFirst($scope::Descendants, [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Already in the playlist')) -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 250 }
    Start-Sleep -Seconds 1
    if ((Get-RequestCount '^POST /Playlists/9{32}/Items') -ne $addsBefore) { Stop-Test 'Duplicate warning' 'Cancel in the question about songs already in the playlist still added them.' }
    Write-Output 'Adding the playlist''s own entries to it asked first, and Cancel added nothing.'
    # Removing them asks first as well (#319); Cancel keeps both and sends nothing.
    $rows[1].SetFocus()
    [System.Windows.Forms.SendKeys]::SendWait('+{F10}')
    if (-not ($remove = Wait-RemoveItem)) { Stop-Test 'Playlist selection' 'After the question, Shift+F10 on two selected entries opened no menu.' }
    $entriesBefore = @(Get-EntryRows).Count
    $removesBefore = Get-RequestCount '^DELETE /Playlists/9{32}/Items'
    $remove.GetCurrentPattern($invoke).Invoke()
    $null = Find-Element ([System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Remove from playlist?')) 'question before removing songs from the playlist'
    $null = Find-Button 'Remove'
    Test-Accessibility 'remove-question'
    (Find-Button 'Cancel').GetCurrentPattern($invoke).Invoke()
    $until = (Get-Date).AddSeconds(5)
    while ($window.FindFirst($scope::Descendants, [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Remove from playlist?')) -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 250 }
    Start-Sleep -Seconds 1
    if ((Get-RequestCount '^DELETE /Playlists/9{32}/Items') -ne $removesBefore) { Stop-Test 'Remove question' 'Cancel in the question before removing songs still removed them on the server.' }
    if (@(Get-EntryRows).Count -ne $entriesBefore) { Stop-Test 'Remove question' "Cancel in the question before removing songs left $(@(Get-EntryRows).Count) entries, not $entriesBefore." }
    if ((Get-SelectedCount) -ne 2) { Stop-Test 'Remove question' "After Cancel in the question before removing songs, $(Get-SelectedCount) entries are selected, not 2." }
    Write-Output 'Removing two playlist entries asked first, and Cancel kept them.'
    $rows[1].SetFocus()
    [System.Windows.Forms.SendKeys]::SendWait('{ESC}')
    $until = (Get-Date).AddSeconds(5)
    while ((Get-SelectedCount) -ne 0 -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 250 }
    if ((Get-SelectedCount) -ne 0) { Stop-Test 'Playlist selection' "Esc left $(Get-SelectedCount) entries selected." }
    Test-Running 'after selecting two playlist entries'
    Write-Output 'A Ctrl+click selected a second playlist entry, the menu acted on both, and Esc cleared the selection.'

    # A favourite playlist goes into the navigation pane, after the sections (#297), and leaves it again.
    # The fake server keeps no state: the app shows its own change. The ID is the fake server's 'Road trip'
    # (the server's variables live in its own thread).
    $navPlaylistId = 'NavPlaylist_99999999999999999999999999999999'
    function Find-NavPlaylist {
        $window.FindFirst($scope::Descendants, [System.Windows.Automation.PropertyCondition]::new($automation::AutomationIdProperty, $navPlaylistId))
    }
    $toggle = [System.Windows.Automation.TogglePattern]::Pattern
    if (Find-NavPlaylist) { Stop-Test 'Favourite playlist' "'Road trip' is in the navigation pane before it is a favourite." }
    (Find-ById 'PlaylistFavouriteButton').GetCurrentPattern($toggle).Toggle()
    $until = (Get-Date).AddSeconds(10)
    while (-not ($navPlaylist = Find-NavPlaylist) -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 250 }
    if (-not $navPlaylist) {
        $heart = (Find-ById 'PlaylistFavouriteButton').GetCurrentPattern($toggle).Current.ToggleState
        $navItems = @($window.FindAll($scope::Descendants, [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)) |
                Where-Object { $_.Current.AutomationId -like 'Nav*' } | ForEach-Object { "'$($_.Current.Name)' ($($_.Current.AutomationId))" })
        Stop-Test 'Favourite playlist' "After its heart was set ($heart), 'Road trip' is not in the navigation pane. Its items: $($navItems -join ', ')."
    }
    if ($navPlaylist.Current.Name -cne 'Road trip') { Stop-Test 'Favourite playlist' "The navigation pane names the favourite playlist '$($navPlaylist.Current.Name)', not 'Road trip'." }
    # Its details below the name, beside the cover (#299): the fake playlist has 2 tracks.
    if ($navPlaylist.Current.HelpText -notlike '2 tracks*') { Stop-Test 'Favourite playlist' "The favourite playlist's details read '$($navPlaylist.Current.HelpText)', not '2 tracks'." }
    $lastSection = Find-ById 'NavItem_mixes'
    if ((Get-Bounds $navPlaylist).Top -lt (Get-Bounds $lastSection).Bottom) {
        Stop-Test 'Favourite playlist' "The favourite playlist is not after the sections (at $((Get-Bounds $navPlaylist).Top) px, Mixes, the last section, ends at $((Get-Bounds $lastSection).Bottom) px)."
    }
    $playlistsItem = Find-ById 'NavItem_playlists'
    $expand = $null
    if ($playlistsItem.TryGetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern, [ref] $expand) -and
        $expand.Current.ExpandCollapseState -ne [System.Windows.Automation.ExpandCollapseState]::LeafNode) {
        Stop-Test 'Favourite playlist' "The Playlists item can still expand ($($expand.Current.ExpandCollapseState))."
    }
    Test-Accessibility 'playlist-favourite'

    # Its menu, from the keyboard (#306): Play (#315), and Move up and Move down, both disabled for the only favourite.
    $navPlaylist.SetFocus()
    [System.Windows.Forms.SendKeys]::SendWait('+{F10}')
    $until = (Get-Date).AddSeconds(5)
    while (-not ($moveUp = Find-MenuItem 'Move up') -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 250 }
    if (-not $moveUp) {
        Write-MenuDiagnostics 'Shift+F10 on the favourite playlist'
        Stop-Test 'Favourite playlist' "Shift+F10 on the favourite playlist opened no menu with 'Move up'."
    }
    if (-not ($moveDown = Find-MenuItem 'Move down')) { Stop-Test 'Favourite playlist' "The favourite playlist's menu has no 'Move down'." }
    if (-not ($menuPlay = Find-MenuItem 'Play')) { Stop-Test 'Favourite playlist' "The favourite playlist's menu has no 'Play'." }
    if (-not $menuPlay.Current.IsEnabled) { Stop-Test 'Favourite playlist' "'Play' in the favourite playlist's menu is disabled." }
    if ($moveUp.Current.IsEnabled -or $moveDown.Current.IsEnabled) {
        Stop-Test 'Favourite playlist' "The only favourite playlist can move: Move up is $(if ($moveUp.Current.IsEnabled) { 'enabled' } else { 'disabled' }), Move down $(if ($moveDown.Current.IsEnabled) { 'enabled' } else { 'disabled' })."
    }
    [System.Windows.Forms.SendKeys]::SendWait('{ESC}')
    $until = (Get-Date).AddSeconds(5)
    while ((Find-MenuItem 'Move up') -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 250 }
    Write-Output 'The favourite playlist''s menu has Play, and Move up and Move down, disabled for the only favourite.'

    # The pane selects the favourite on its own page, and nothing on a page that is not a section (#301): it
    # selected the first favourite there. The search page is one; its Back button returns to the playlist.
    # UI Automation can miss the item for a moment, e.g. just after its menu closed, when the Release job,
    # which runs no accessibility scans, gets there quickly (#323): wait for it.
    function Wait-NavPlaylist([string] $when) {
        $until = (Get-Date).AddSeconds(5)
        while (-not ($item = Find-NavPlaylist) -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 200 }
        if (-not $item) {
            $navItems = @($window.FindAll($scope::Descendants, [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)) |
                    Where-Object { $_.Current.AutomationId -like 'Nav*' } | ForEach-Object { "'$($_.Current.Name)' ($($_.Current.AutomationId))" })
            Stop-Test 'Favourite playlist' "'Road trip' is not in the navigation pane $when. Its items: $($navItems -join ', ')."
        }
        $item
    }
    function Test-NavPlaylistSelected([bool] $expected, [string] $when) {
        $until = (Get-Date).AddSeconds(5)
        while ((Wait-NavPlaylist $when).GetCurrentPattern($selectionItem).Current.IsSelected -ne $expected -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 200 }
        if ((Wait-NavPlaylist $when).GetCurrentPattern($selectionItem).Current.IsSelected -ne $expected) {
            Stop-Test 'Favourite playlist' "The favourite playlist's item is $(if ($expected) { 'not ' })selected $when."
        }
    }
    Test-NavPlaylistSelected $true 'on its own page'
    $searchEdit = (Find-ById 'SearchBox').FindFirst($scope::Descendants,
        [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::Edit))
    $searchEdit.SetFocus()
    [System.Windows.Forms.SendKeys]::SendWait('Track{ENTER}')
    $until = (Get-Date).AddSeconds(10)
    while ($window.FindFirst($scope::Descendants, [System.Windows.Automation.PropertyCondition]::new($automation::AutomationIdProperty, 'PlaylistFavouriteButton')) -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 250 }
    Test-NavPlaylistSelected $false 'on the search page'
    # Play in its menu (#315) plays the playlist, from its first track, and does not open it as well. The play
    # button on its cover runs the same code. The test does not point at the item to show that button: on the
    # runner, WinUI then logs "Unspecified error" while the window resizes later, which it does not on a PC.
    (Wait-NavPlaylist 'on the search page').SetFocus()
    [System.Windows.Forms.SendKeys]::SendWait('+{F10}')
    $until = (Get-Date).AddSeconds(5)
    while (-not ($menuPlay = Find-MenuItem 'Play') -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 250 }
    if (-not $menuPlay) {
        Write-MenuDiagnostics 'Shift+F10 on the favourite playlist on the search page'
        Stop-Test 'Favourite playlist' "Shift+F10 on the favourite playlist on the search page opened no menu with 'Play'."
    }
    $roadTripStart = '/audio/c{31}1/universal'
    $before = Get-RequestCount $roadTripStart
    $menuPlay.GetCurrentPattern($invoke).Invoke()
    $until = (Get-Date).AddSeconds(10)
    while ((Get-RequestCount $roadTripStart) -le $before -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 500 }
    if ((Get-RequestCount $roadTripStart) -le $before) { Stop-Test 'Favourite playlist' "Play in the favourite playlist's menu did not play 'Track 1'." }
    Start-Sleep -Seconds 2
    Test-NavPlaylistSelected $false 'after Play in its menu on the search page'
    Test-Running 'after playing a favourite playlist from the navigation pane'
    Write-Output 'Play in the favourite playlist''s menu played it without opening it.'
    # The title bar's Back button.
    $searchEdit.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('')
    (Find-Button 'Back').GetCurrentPattern($invoke).Invoke()
    $null = Find-ById 'PlaylistFavouriteButton'
    Test-NavPlaylistSelected $true 'back on its own page'
    (Find-ById 'PlaylistFavouriteButton').GetCurrentPattern($toggle).Toggle()
    $until = (Get-Date).AddSeconds(10)
    while ((Find-NavPlaylist) -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 250 }
    if (Find-NavPlaylist) { Stop-Test 'Favourite playlist' "After its heart was cleared, 'Road trip' is still in the navigation pane." }
    Test-Running 'after favouriting a playlist'
    Write-Output 'The playlist went into the navigation pane after the sections when its heart was set, and left it when cleared.'

    # The queue, the lyrics and the full-screen player, opened and closed with their shortcuts, scanned
    # while they show (#51).
    function Test-Shortcut([string] $keys, [System.Windows.Automation.Condition] $shown, [string] $what, [string] $close) {
        Add-Type -AssemblyName System.Windows.Forms
        [System.Windows.Forms.SendKeys]::SendWait($keys)
        $null = Find-Element $shown $what
        Start-Sleep -Seconds 1
        $pageWidths[$what] = (Get-Bounds (Find-ById 'MainContent')).Width
        Test-Accessibility ($what -replace ' ', '-')
        [System.Windows.Forms.SendKeys]::SendWait($close)
        $until = (Get-Date).AddSeconds(5)
        while ($window.FindFirst($scope::Descendants, $shown) -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 300 }
        if ($window.FindFirst($scope::Descendants, $shown)) { Stop-Test 'Smoke test' "The $what did not close again." }
    }
    # The page's width with each one open: the queue and the lyrics share the place beside it, at one width
    # (#239), so switching between them does not move the page's edge.
    $pageWidths = @{}
    Test-Shortcut '^q' ([System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Up next')) 'queue' '^q'
    Test-Shortcut '^l' ([System.Windows.Automation.AndCondition]::new(
            [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Lyrics'),
            [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text))) 'lyrics' '^l'
    Test-Shortcut '{F11}' ([System.Windows.Automation.AndCondition]::new(
            [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Exit full screen'),
            [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button))) 'full screen player' '{F11}'
    # In full screen the queue reaches the top of the screen (#291): the hidden title bar's row pushed it down
    # by the title bar's height before. The heading sits 12 px below the pane's top.
    $exitFullScreen = [System.Windows.Automation.AndCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Exit full screen'),
        [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button))
    [System.Windows.Forms.SendKeys]::SendWait('{F11}')
    $null = Find-Element $exitFullScreen 'full screen player'
    [System.Windows.Forms.SendKeys]::SendWait('^q')
    $queueHeading = Find-Element ([System.Windows.Automation.AndCondition]::new(
            [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Queue'),
            [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text))) "queue's heading in full screen"
    Start-Sleep -Milliseconds 500
    $queueGap = (Get-Bounds $queueHeading).Top - $window.Current.BoundingRectangle.Top
    # And it takes half the window (#454): its heading starts just right of the middle (the pane's 16 px padding).
    $screenBounds = $window.Current.BoundingRectangle
    $queueInset = (Get-Bounds $queueHeading).Left - $screenBounds.Left - $screenBounds.Width / 2
    [System.Windows.Forms.SendKeys]::SendWait('^q')
    [System.Windows.Forms.SendKeys]::SendWait('{F11}')
    $until = (Get-Date).AddSeconds(5)
    while ($window.FindFirst($scope::Descendants, $exitFullScreen) -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 300 }
    if ($queueGap -gt 36) { Stop-Test 'Full screen' ("The queue's heading is {0:0} px below the top of the screen in full screen: the pane does not reach the top." -f $queueGap) }
    Write-Output ("In full screen the queue's heading is {0:0} px below the top of the screen." -f $queueGap)
    if ($queueInset -lt 0 -or $queueInset -gt 60) {
        Stop-Test 'Full screen' ("In full screen the queue's heading starts {0:0} px from the middle of the screen: the pane is not half the window." -f $queueInset)
    }
    Write-Output ("In full screen the queue takes half the window: its heading starts {0:0} px right of the middle." -f $queueInset)
    if ([Math]::Abs($pageWidths['queue'] - $pageWidths['lyrics']) -gt 1) {
        Stop-Test 'Side panes' ("The queue and the lyrics are not as wide: the page is {0:0} px wide beside the queue and {1:0} px beside the lyrics." -f $pageWidths['queue'], $pageWidths['lyrics'])
    }
    Write-Output ("The page is {0:0} px wide beside the queue and beside the lyrics." -f $pageWidths['queue'])
    Test-Running 'after the queue, the lyrics and the full-screen player'
    Write-Output 'The queue, the lyrics and the full-screen player open and close with their shortcuts.'

    # Settings, with the equalizer's sliders, opened with the title bar's button, which is then checked (#254).
    # The navigation pane has no Settings item.
    $settingsToggle = (Find-ById 'SettingsButton').GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    $settingsToggle.Toggle()
    $equalizerCard = Find-Element ([System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Equalizer')) "equalizer settings"
    Start-Sleep -Seconds 2
    Test-Running 'on the settings page'
    if ($settingsToggle.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::On) { Stop-Test 'Settings' 'The title bar''s Settings button is not checked on the settings page.' }
    $settingsItem = $window.FindFirst($scope::Descendants, [System.Windows.Automation.AndCondition]::new(
            [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Settings'),
            [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)))
    if ($settingsItem) { Stop-Test 'Settings' 'The navigation pane still has a Settings item.' }
    Write-Output 'The title bar''s Settings button opened the settings page with the equalizer and is checked; the navigation pane has no Settings item.'
    # Shown only in a build with the Discord application ID (#160).
    Find-Element ([System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, "Show what I'm playing in Discord")) 'Discord setting' | Out-Null
    Write-Output 'The Discord setting is shown.'
    # The output device (#389): offered in Playback, on the Windows default unless the user chose another.
    $outputDevice = Find-ById 'SettingsOutputDevice'
    Write-Output "The output device setting is shown ('$($outputDevice.Current.Name)')."
    Test-Accessibility 'settings'
    Test-TabOrder 'settings'

    # Section links (#404): the "Keyboard shortcuts" link at the top scrolls the page down to its section and
    # moves the focus into it, onto a setting on screen. Then the page goes back to its top for the steps below.
    $settingsScroll = (Find-ById 'SettingsScroller').GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern)
    $settingsScroll.SetScrollPercent([System.Windows.Automation.ScrollPattern]::NoScroll, 0)
    Start-Sleep -Milliseconds 500
    $sectionLink = Find-Element ([System.Windows.Automation.AndCondition]::new(
            [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Keyboard shortcuts'),
            [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::Hyperlink))) 'Keyboard shortcuts section link'
    $sectionLink.GetCurrentPattern($invoke).Invoke()
    Start-Sleep -Milliseconds 1000
    $sectionScroll = $settingsScroll.Current.VerticalScrollPercent
    $settingsPage = Get-Bounds (Find-ById 'MainContent')
    $focused = [System.Windows.Automation.AutomationElement]::FocusedElement
    $focusedBounds = $focused.Current.BoundingRectangle
    Write-Output ("After the Keyboard shortcuts link the page is scrolled to {0:0}% and '{1}' ({2}) has the focus at {3:0} px below the page's top." -f $sectionScroll, $focused.Current.Name, $focused.Current.ControlType.ProgrammaticName, ($focusedBounds.Top - $settingsPage.Top))
    if ($sectionScroll -lt 50) { Stop-Test 'Settings' ("After its section link the page is scrolled to {0:0}%, not down to the Keyboard shortcuts near its end." -f $sectionScroll) }
    if ($focused.Current.ControlType -eq [System.Windows.Automation.ControlType]::Hyperlink -or $focusedBounds.IsEmpty -or
        $focusedBounds.Top -lt $settingsPage.Top -or $focusedBounds.Bottom -gt $settingsPage.Bottom) {
        Stop-Test 'Settings' "After its section link the focus is not on a setting on screen (focused: '$($focused.Current.Name)')."
    }
    $settingsScroll = (Find-ById 'SettingsScroller').GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern)
    $settingsScroll.SetScrollPercent([System.Windows.Automation.ScrollPattern]::NoScroll, 0)
    Start-Sleep -Milliseconds 500

    # Downloads (#327): turning on Playlists downloads the playlist's two songs, as the original files, into the
    # user's folder with its index; turning it off again deletes them. Each change syncs a few seconds later.
    $downloads = Join-Path $data 'Downloads'
    # The expander makes its cards only once they are near the screen: scroll it into view first.
    # Its header text is named like the expander: try each, and their parents, until one scrolls.
    # Returns the Playlists switch, scrolled into view.
    function Show-DownloadSettings {
        $null = Find-Element ([System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Offline downloads')) 'Downloads settings'
        $walker = [System.Windows.Automation.TreeWalker]::ControlViewWalker
        $scroll = $null
        $scrolled = $false
        foreach ($named in @($window.FindAll($scope::Descendants, [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Offline downloads')))) {
            for ($e = $named; $e -and -not $scrolled; $e = $walker.GetParent($e)) {
                if ($e.TryGetCurrentPattern([System.Windows.Automation.ScrollItemPattern]::Pattern, [ref] $scroll)) { $scroll.ScrollIntoView(); $scrolled = $true }
            }
            if ($scrolled) { break }
        }
        Start-Sleep -Milliseconds 500
        $switch = Find-ById 'DownloadPlaylistsSwitch'
        $scroll = $null
        if ($switch.TryGetCurrentPattern([System.Windows.Automation.ScrollItemPattern]::Pattern, [ref] $scroll)) { $scroll.ScrollIntoView() }
        $switch
    }
    $playlistsSwitch = Show-DownloadSettings
    $playlistsSwitch.GetCurrentPattern($toggle).Toggle()
    $until = (Get-Date).AddSeconds(30)
    while (@(Get-ChildItem $downloads -Recurse -Filter '*.wav' -ErrorAction SilentlyContinue).Count -lt 2 -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 500 }
    $files = @(Get-ChildItem $downloads -Recurse -Filter '*.wav' -ErrorAction SilentlyContinue)
    if ($files.Count -ne 2) {
        $found = @(Get-ChildItem $downloads -Recurse -File -ErrorAction SilentlyContinue | ForEach-Object { $_.Name }) -join ', '
        Stop-Test 'Downloads' "After the Playlists download was turned on, $($files.Count) song files are in $downloads, not 2 (files: $found)."
    }
    if ((Get-RequestCount '^GET /Audio/c{31}[12]/stream\?static=true') -lt 2) { Stop-Test 'Downloads' 'The playlist''s songs were not downloaded as their original files (/Audio/{id}/stream?static=true).' }
    if (-not (Test-Path (Join-Path $files[0].DirectoryName 'downloads.json'))) { Stop-Test 'Downloads' 'The downloads have no index (downloads.json).' }
    Test-Running 'after downloading a playlist'

    # The Downloads page (#388), from its card in Settings: the playlist is listed with its Remove button, the space
    # used shows, and the page passes the accessibility scan. Back in Settings the switch turns the download off.
    # The expander's cards are made again when one above them shows or goes (the activity line, as the sync
    # ends): find the card anew after scrolling, click it with the mouse (UI Automation's Invoke on it fails),
    # and try again until the Downloads page shows.
    $opened = $false
    $listCondition = [System.Windows.Automation.PropertyCondition]::new($automation::AutomationIdProperty, 'DownloadsScroller')
    for ($try = 1; $try -le 5 -and -not $opened; $try++) {
        try {
            $listCard = Find-ById 'DownloadListCard'
            $scroll = $null
            if ($listCard.TryGetCurrentPattern([System.Windows.Automation.ScrollItemPattern]::Pattern, [ref] $scroll)) { $scroll.ScrollIntoView() }
            Start-Sleep -Milliseconds 500
            Send-Click (Find-ById 'DownloadListCard')
        }
        catch {
            Write-Output "Clicking the 'See each download' card failed (try $try): $($_.Exception.Message)"
        }
        $until = (Get-Date).AddSeconds(5)
        while (-not $opened -and (Get-Date) -lt $until) {
            $opened = $null -ne $window.FindFirst($scope::Descendants, $listCondition)
            if (-not $opened) { Start-Sleep -Milliseconds 300 }
        }
    }
    if (-not $opened) { Stop-Test 'Downloads page' "The 'See each download' card did not open the Downloads page." }
    $null = Find-ById 'DownloadsList'
    $null = Find-Button 'Remove Road trip from the downloads'
    $space = (Find-ById 'DownloadsSpace').Current.Name
    if ($space -notmatch ' used') { Stop-Test 'Downloads page' "The Downloads page shows no space used: '$space'." }
    Write-Output "The Downloads page lists the playlist with its Remove button and says '$space'."
    Save-Screenshot 'downloads'
    Test-Accessibility 'downloads'

    # Work offline (#400): with the title bar button on, the Albums page asks the server for no albums and shows
    # the downloaded playlist's album, Album 1, alone; turned off, the server's albums are back. Ctrl+, then opens
    # Settings again for the download to be turned off.
    $workOffline = (Find-ById 'WorkOfflineButton').GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    $workOffline.Toggle()
    if ($workOffline.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::On) { Stop-Test 'Work offline' 'The Work offline button did not turn on.' }
    $albumRequests = '^GET /Items\?.*includeItemTypes=MusicAlbum'
    # The tiles are list items: the now playing bar names its album too.
    function Get-AlbumTiles {
        $listItem = [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)
        @($window.FindAll($scope::Descendants, $listItem) |
            ForEach-Object { $_.Current.Name } | Where-Object { $_ -like 'Album [0-9]*' } | Sort-Object -Unique)
    }
    $before = Get-RequestCount $albumRequests
    Select-Navigation 'Albums'
    Start-Sleep -Seconds 3
    $offlineAlbums = @(Get-AlbumTiles)
    if ((Get-RequestCount $albumRequests) -ne $before) { Stop-Test 'Work offline' 'Working offline, the Albums page still asked the server for albums.' }
    if ($offlineAlbums.Count -ne 1 -or $offlineAlbums[0] -notlike 'Album 1*') { Stop-Test 'Work offline' "Working offline, the Albums page shows '$($offlineAlbums -join "', '")', not the downloaded Album 1 alone." }
    # The notice that stays while working offline sits above the page and pushes it down; it must not cover the
    # page's heading and the controls beside it (#489).
    $notifications = Get-Bounds (Find-ById 'NotificationArea')
    if ($notifications.Height -lt 20) { Stop-Test 'Work offline' 'Working offline, no notice says so.' }
    $headingCondition = [System.Windows.Automation.AndCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Albums'),
        [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text))
    $heading = (Find-ById 'MainContent').FindFirst($scope::Descendants, $headingCondition)
    if (-not $heading) { Stop-Test 'Work offline' 'The Albums page has no heading.' }
    $headingBounds = Get-Bounds $heading
    if ($headingBounds.Top -lt $notifications.Bottom) { Stop-Test 'Work offline' "The notifications (to y = $($notifications.Bottom)) cover the Albums heading (from y = $($headingBounds.Top))." }
    Save-Screenshot 'work-offline'
    $workOffline.Toggle()
    Select-Navigation 'Home'
    Start-Sleep -Seconds 1
    $before = Get-RequestCount $albumRequests
    Select-Navigation 'Albums'
    $until = (Get-Date).AddSeconds(10)
    while (@(Get-AlbumTiles).Count -le 1 -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 500 }
    if ((Get-RequestCount $albumRequests) -le $before -or @(Get-AlbumTiles).Count -le 1) { Stop-Test 'Work offline' 'With Work offline turned off again, the Albums page did not show the server''s albums.' }
    Write-Output "Working offline, the Albums page asked the server nothing and showed '$($offlineAlbums[0])' alone; turned off, the server's albums came back."
    [System.Windows.Forms.SendKeys]::SendWait('^,')
    $null = Find-ById 'SettingsScroller'
    # A new Settings page: what was found on the old one is gone.
    $equalizerCard = Find-Element ([System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Equalizer')) "equalizer settings"
    $playlistsSwitch = Show-DownloadSettings
    $playlistsSwitch.GetCurrentPattern($toggle).Toggle()
    $until = (Get-Date).AddSeconds(15)
    while ((Test-Path $files[0].DirectoryName) -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 500 }
    if (Test-Path $files[0].DirectoryName) { Stop-Test 'Downloads' 'After the Playlists download was turned off, the downloaded songs are still on disk.' }
    Write-Output 'Turning on the Playlists download saved both songs of the playlist, and turning it off deleted them.'

    # One album alone (#387): its page's Download toggle downloads Album 1's two songs, without a favourite sent to
    # the server; turned off, they go again. Then Ctrl+, opens Settings again.
    Select-Navigation 'Home'
    $until = (Get-Date).AddSeconds(10)
    do {
        $album = @($window.FindAll($scope::Descendants, [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem))) |
            Where-Object { $_.Current.Name -like 'Album 1*' } | Select-Object -First 1
        if (-not $album) { Start-Sleep -Milliseconds 500 }
    } while (-not $album -and (Get-Date) -lt $until)
    if (-not $album) { Stop-Test 'Download one album' "The album 'Album 1' was not found on the home page." }
    $pattern = $null
    if ($album.TryGetCurrentPattern($invoke, [ref] $pattern)) { $pattern.Invoke() }
    else { $album.SetFocus(); [System.Windows.Forms.SendKeys]::SendWait('{ENTER}') }
    $albumDownload = (Find-ById 'AlbumDownloadToggle').GetCurrentPattern($toggle)
    $until = (Get-Date).AddSeconds(10)
    while (-not (Find-ById 'AlbumDownloadToggle').Current.IsEnabled -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 300 }
    $favouritesBefore = Get-RequestCount 'FavoriteItems'
    $albumDownload.Toggle()
    $until = (Get-Date).AddSeconds(30)
    while (@(Get-ChildItem $downloads -Recurse -Filter '*.wav' -ErrorAction SilentlyContinue).Count -lt 2 -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 500 }
    $albumFiles = @(Get-ChildItem $downloads -Recurse -Filter '*.wav' -ErrorAction SilentlyContinue)
    if ($albumFiles.Count -ne 2) { Stop-Test 'Download one album' "After the album page's Download toggle was turned on, $($albumFiles.Count) song files are in $downloads, not Album 1's 2." }
    if ((Get-RequestCount 'FavoriteItems') -ne $favouritesBefore) { Stop-Test 'Download one album' 'Downloading one album made it a favourite on the server.' }
    $albumDownload.Toggle()
    $until = (Get-Date).AddSeconds(15)
    while (@(Get-ChildItem $downloads -Recurse -Filter '*.wav' -ErrorAction SilentlyContinue).Count -gt 0 -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 500 }
    if (@(Get-ChildItem $downloads -Recurse -Filter '*.wav' -ErrorAction SilentlyContinue).Count -gt 0) { Stop-Test 'Download one album' "After the album page's Download toggle was turned off, Album 1's songs are still on disk." }
    Write-Output "The album page's Download toggle downloaded Album 1's two songs without making it a favourite, and turning it off deleted them."
    [System.Windows.Forms.SendKeys]::SendWait('^,')
    $null = Find-ById 'SettingsScroller'

    # Start with Windows (#395): the unpackaged app's switch writes the user's Run entry, which starts it with
    # --startup, and deletes it again.
    $runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
    $startupSwitch = Find-ById 'StartWithWindowsSwitch'
    $scroll = $null
    if ($startupSwitch.TryGetCurrentPattern([System.Windows.Automation.ScrollItemPattern]::Pattern, [ref] $scroll)) { $scroll.ScrollIntoView() }
    $until = (Get-Date).AddSeconds(10)
    while (-not $startupSwitch.Current.IsEnabled -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 300 }
    $startupSwitch.GetCurrentPattern($toggle).Toggle()
    $until = (Get-Date).AddSeconds(10)
    do {
        $entry = (Get-ItemProperty -Path $runKey -Name 'Groovefin' -ErrorAction SilentlyContinue).Groovefin
        if (-not $entry) { Start-Sleep -Milliseconds 300 }
    } while (-not $entry -and (Get-Date) -lt $until)
    if ($entry -notmatch 'Groovefin\.exe" --startup$') { Stop-Test 'Start with Windows' "Turning on Start with Windows did not write the Run entry with --startup (found: '$entry')." }
    $startupSwitch.GetCurrentPattern($toggle).Toggle()
    $until = (Get-Date).AddSeconds(10)
    do {
        $entry = (Get-ItemProperty -Path $runKey -Name 'Groovefin' -ErrorAction SilentlyContinue).Groovefin
        if ($entry) { Start-Sleep -Milliseconds 300 }
    } while ($entry -and (Get-Date) -lt $until)
    if ($entry) { Stop-Test 'Start with Windows' 'Turning off Start with Windows left the Run entry.' }
    Write-Output 'Start with Windows writes the Run entry with --startup, and turning it off deletes it.'

    # The band sliders: expanded and scrolled into view, each must have a visible size (#165).
    # The header text is named "Equalizer" too: expand the element that can be expanded.
    $pattern = $null
    $scroll = $null
    $expanded = $false
    $expanders = @()
    $named = $window.FindAll($scope::Descendants, [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Equalizer'))
    foreach ($element in @($equalizerCard) + @($named)) {
        Write-Output "Element 'Equalizer': $($element.Current.ControlType.ProgrammaticName), class $($element.Current.ClassName)"
        if ($element.TryGetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern, [ref] $pattern)) {
            $expanders += $pattern
            if (-not $expanded) {
                if ($element.TryGetCurrentPattern([System.Windows.Automation.ScrollItemPattern]::Pattern, [ref] $scroll)) { $scroll.ScrollIntoView() }
                $pattern.Expand()
                $expanded = $true
            }
        }
    }
    Write-Output "Expanded the equalizer: $expanded"
    $visual = $null
    if ($window.TryGetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern, [ref] $visual)) { $visual.SetWindowVisualState([System.Windows.Automation.WindowVisualState]::Maximized) }

    # Since the page got longer (#440) the expander was, on about every second run, expanded but without its
    # band sliders, also 20 seconds later. Most likely they are only made while the expander's content is
    # near the part of the page that shows. So look for them at each scroll position from the top down,
    # expand again an expander that did not open, and say what was found where.
    $sliders = @()
    $band = $null
    $pageScroll = (Find-ById 'SettingsScroller').GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern)
    foreach ($percent in @(-1) + @(0..10 | ForEach-Object { $_ * 10 })) {
        if ($percent -ge 0) {
            $pageScroll.SetScrollPercent([System.Windows.Automation.ScrollPattern]::NoScroll, $percent)
        }
        Start-Sleep -Seconds 1
        foreach ($expander in $expanders) {
            try {
                $state = $expander.Current.ExpandCollapseState
                if ($state -ne [System.Windows.Automation.ExpandCollapseState]::Expanded) {
                    Write-Output "An equalizer expander is $state; expanding it again."
                    $expander.Expand()
                    Start-Sleep -Seconds 1
                }
            }
            catch { Write-Output "An equalizer expander could not be read or expanded: $($_.Exception.Message)" }
        }
        $sliders = @($window.FindAll($scope::Descendants, [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::Slider)))
        $band = $sliders | Where-Object { $_.Current.Name -eq '1 kHz' } | Select-Object -First 1
        $where = if ($percent -lt 0) { 'where the page was' } else { "with the page scrolled to $percent%" }
        if ($band) {
            Write-Output "The equalizer's sliders are there $where."
            break
        }
        Write-Output "No equalizer sliders $where ($($sliders.Count) sliders)."
    }
    if ($band -and $band.TryGetCurrentPattern([System.Windows.Automation.ScrollItemPattern]::Pattern, [ref] $scroll)) { $scroll.ScrollIntoView(); Start-Sleep -Seconds 1 }
    Save-Screenshot 'settings-equalizer'
    foreach ($slider in $sliders) {
        if ($slider.TryGetCurrentPattern([System.Windows.Automation.ScrollItemPattern]::Pattern, [ref] $scroll)) { $scroll.ScrollIntoView(); Start-Sleep -Milliseconds 300 }
        $r = $slider.Current.BoundingRectangle
        $colours = if ($slider.Current.IsOffscreen) { 0 } else { Get-ColourCount $slider }
        Write-Output ("Slider '{0}': {1:0}x{2:0} at {3:0},{4:0}, offscreen {5}, {6} colours" -f $slider.Current.Name, $r.Width, $r.Height, $r.X, $r.Y, $slider.Current.IsOffscreen, $colours)
    }
    if (-not $band) {
        Stop-Test 'Smoke test' "The equalizer slider '1 kHz' was not found ($($sliders.Count) sliders on the page)."
    }
    if ($band.TryGetCurrentPattern([System.Windows.Automation.ScrollItemPattern]::Pattern, [ref] $scroll)) { $scroll.ScrollIntoView(); Start-Sleep -Milliseconds 300 }
    $bandRect = $band.Current.BoundingRectangle
    if ($band.Current.IsOffscreen -or $bandRect.Width -lt 16 -or $bandRect.Height -lt 100) {
        Stop-Test 'Smoke test' "The equalizer slider '1 kHz' has no visible size: $($bandRect.Width)x$($bandRect.Height)."
    }
    if ((Get-ColourCount $band) -lt 3) {
        Stop-Test 'Smoke test' "The equalizer slider '1 kHz' draws nothing: its area is one flat colour."
    }
    Test-Running 'with the equalizer expanded'
    Write-Output 'The equalizer sliders are visible.'

    # The equalizer on while the track plays: the effect processes it now, and it must go on playing.
    $switch = $named | Where-Object { $_.Current.ClassName -eq 'ToggleSwitch' } | Select-Object -First 1
    $toggle = $null
    if ($switch -and $switch.TryGetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern, [ref] $toggle)) {
        $toggle.Toggle()
        Test-Playing 'with the equalizer on'
        Write-Output 'The equalizer is on without errors.'
    }
    else {
        Stop-Test 'Smoke test' 'The equalizer switch was not found.'
    }

    # Keyboard shortcuts (#68): the change dialog records Ctrl+Alt+N for "Next track", Enter saves it (the
    # dialog opens with focus on Cancel), and "Reset all" brings Ctrl+Right back. The rows are named
    # "<what it does>, <keys>".
    $expanded = $false
    $named = $window.FindAll($scope::Descendants, [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Keyboard shortcuts'))
    foreach ($element in @($named)) {
        if (-not $expanded -and $element.TryGetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern, [ref] $pattern)) {
            if ($element.TryGetCurrentPattern([System.Windows.Automation.ScrollItemPattern]::Pattern, [ref] $scroll)) { $scroll.ScrollIntoView() }
            $pattern.Expand()
            $expanded = $true
        }
    }
    if (-not $expanded) { Stop-Test 'Smoke test' 'The keyboard shortcuts could not be expanded.' }
    $change = Find-Button 'Change the keys for Next track'
    if ($change.TryGetCurrentPattern([System.Windows.Automation.ScrollItemPattern]::Pattern, [ref] $scroll)) { $scroll.ScrollIntoView() }
    $null = Find-Element ([System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Next track, Ctrl+Right')) 'the shortcut row before the change'
    $change.GetCurrentPattern($invoke).Invoke()
    $null = Find-Element ([System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Change keys')) 'shortcut dialog'
    Start-Sleep -Milliseconds 500
    [System.Windows.Forms.SendKeys]::SendWait('^%n')
    $null = Find-Element ([System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Ctrl+Alt+N')) 'the recorded keys in the dialog'
    Test-Accessibility 'shortcut-dialog'
    [System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
    $null = Find-Element ([System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Next track, Ctrl+Alt+N')) 'the changed shortcut'
    (Find-Button 'Reset all').GetCurrentPattern($invoke).Invoke()
    $null = Find-Element ([System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Next track, Ctrl+Right')) 'the default shortcut after Reset all'
    Test-Running 'after changing a shortcut'
    Write-Output 'A shortcut got new keys in the change dialog and Reset all restored it.'

    # The navigation pane's layout (#255): Settings hides Genres, which leaves the pane, and shows it again;
    # its arrow moves it above Songs in the pane and back. The pane's items have the IDs NavItem_<page>.
    function Get-NavItem([string] $page) {
        $window.FindFirst($scope::Descendants, [System.Windows.Automation.PropertyCondition]::new($automation::AutomationIdProperty, "NavItem_$page"))
    }
    function Wait-NavItem([string] $page, [bool] $shown, [string] $what) {
        $until = (Get-Date).AddSeconds(10)
        while ([bool] (Get-NavItem $page) -ne $shown -and (Get-Date) -lt $until -and -not $process.HasExited) { Start-Sleep -Milliseconds 300 }
        if ([bool] (Get-NavItem $page) -ne $shown) { Stop-Test 'Navigation layout' "The navigation pane $what." }
    }
    # The pane is rebuilt on each change: until it is laid out again, an item may be missing from the
    # automation tree or have no bounds yet. Both are looked up again each time.
    function Test-GenresAboveSongs([bool] $above, [string] $what) {
        $until = (Get-Date).AddSeconds(10)
        do {
            $genres = Get-NavItem 'genres'
            $songs = Get-NavItem 'songs'
            if ($genres -and $songs) {
                $g = $genres.Current.BoundingRectangle
                $s = $songs.Current.BoundingRectangle
                if (-not $g.IsEmpty -and -not $s.IsEmpty -and ($g.Y -lt $s.Y) -eq $above) { return }
            }
            Start-Sleep -Milliseconds 300
        } while ((Get-Date) -lt $until -and -not $process.HasExited)
        $items = $window.FindAll($scope::Descendants, [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem))
        foreach ($item in $items) {
            if ($item.Current.AutomationId -like 'NavItem_*') {
                $r = $item.Current.BoundingRectangle
                Write-Output ("  {0} '{1}' at {2:0},{3:0}, {4:0}x{5:0}" -f $item.Current.AutomationId, $item.Current.Name, $r.X, $r.Y, $r.Width, $r.Height)
            }
        }
        Stop-Test 'Navigation layout' "The navigation pane $what."
    }
    $navigationCard = $null
    $named = $window.FindAll($scope::Descendants, [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Navigation pane'))
    foreach ($element in @($named)) {
        if (-not $navigationCard -and $element.TryGetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern, [ref] $pattern)) {
            if ($element.TryGetCurrentPattern([System.Windows.Automation.ScrollItemPattern]::Pattern, [ref] $scroll)) { $scroll.ScrollIntoView() }
            $pattern.Expand()
            $navigationCard = $element
        }
    }
    if (-not $navigationCard) { Stop-Test 'Navigation layout' 'The navigation pane settings could not be expanded.' }
    Wait-NavItem 'genres' $true 'does not show Genres at first'
    $switch = Find-Element ([System.Windows.Automation.AndCondition]::new(
            [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Show Genres'),
            [System.Windows.Automation.PropertyCondition]::new($automation::ClassNameProperty, 'ToggleSwitch'))) "switch 'Show Genres'"

    # The scan must see the same area on every run (#285). An element that the page's edge cuts down to a
    # sliver fails BoundingRectangleSizeReasonable, so where the scrolling stopped decided the result: it
    # started wherever the steps before had left the page, and the scan ran after a fixed 500 ms. Now the
    # page goes to its top first, so scrolling the switch into view ends at the same place every run, and
    # the scan waits until the switch has stopped moving.
    function Wait-Still([System.Windows.Automation.AutomationElement] $element) {
        $last = $null
        $same = 0
        $until = (Get-Date).AddSeconds(5)
        do {
            $r = $element.Current.BoundingRectangle
            $now = '{0:0.0},{1:0.0}' -f $r.Top, $r.Height
            if ($now -eq $last) { $same++ } else { $same = 0; $last = $now }
            if ($same -ge 2) { return }
            Start-Sleep -Milliseconds 150
        } while ((Get-Date) -lt $until)
    }
    $walker = [System.Windows.Automation.TreeWalker]::ControlViewWalker
    $pageScroll = $null
    for ($node = $walker.GetParent($navigationCard); $node -and -not $pageScroll; $node = $walker.GetParent($node)) {
        $pattern = $null
        if ($node.TryGetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern, [ref] $pattern) -and $pattern.Current.VerticallyScrollable) { $pageScroll = $pattern }
    }
    if (-not $pageScroll) { Stop-Test 'Navigation layout' 'The settings page does not scroll in the test window.' }
    $pageScroll.SetScrollPercent([System.Windows.Automation.ScrollPattern]::NoScroll, 0)
    Wait-Still $navigationCard
    if ($switch.TryGetCurrentPattern([System.Windows.Automation.ScrollItemPattern]::Pattern, [ref] $scroll)) { $scroll.ScrollIntoView() }
    Wait-Still $switch
    Write-Output ("The settings page is scrolled to {0:0.00}%, the switch 'Show Genres' at {1:0.0} px." -f $pageScroll.Current.VerticalScrollPercent, $switch.Current.BoundingRectangle.Top)
    Save-Screenshot 'settings-navigation'
    Test-Accessibility 'settings-navigation'
    $toggle = $switch.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    $toggle.Toggle()
    Wait-NavItem 'genres' $false 'still shows Genres after it was hidden'
    $toggle.Toggle()
    Wait-NavItem 'genres' $true 'does not show Genres again'
    Test-GenresAboveSongs $false 'does not show Songs above Genres at first'
    (Find-Button 'Move Genres up').GetCurrentPattern($invoke).Invoke()
    Test-GenresAboveSongs $true 'does not show Genres above Songs after Move up'
    (Find-Button 'Move Genres down').GetCurrentPattern($invoke).Invoke()
    Test-GenresAboveSongs $false 'does not show Genres below Songs again after Move down'
    Test-Running 'after changing the navigation pane'
    Write-Output 'The navigation pane hid Genres and showed it again, and moved it above Songs and back.'

    # Mini player (#181, #183): Ctrl+M makes the window a small one on top, 420x140 (cover left, text right).
    # It can be resized, but no larger than 720x200; Esc brings the full window back.
    [System.Windows.Forms.SendKeys]::SendWait('^m')
    $exitMini = Find-Button 'Back to the full window'
    Start-Sleep -Seconds 1
    Add-Type -Namespace Smoke -Name Window -MemberDefinition @'
[StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
[DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr hWnd, out Rect rect);
[DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
'@
    $hwnd = [IntPtr] $window.Current.NativeWindowHandle
    # The client area, where the layout goes (#222): the window's bounds also count Windows 11's invisible
    # resize borders, which once took the cover's bottom margin.
    $client = [Smoke.Window+Rect]::new()
    $null = [Smoke.Window]::GetClientRect($hwnd, [ref] $client)
    $miniWidth = $client.Right - $client.Left
    $miniHeight = $client.Bottom - $client.Top
    Write-Output ("Mini player client area: {0}x{1}" -f $miniWidth, $miniHeight)
    if ([Math]::Abs($miniWidth - 420) -gt 2 -or [Math]::Abs($miniHeight - 140) -gt 2) {
        Stop-Test 'Smoke test' ("The mini player's client area is {0}x{1}; it should be 420x140." -f $miniWidth, $miniHeight)
    }
    # Its seek bar (#406) sits between the transport buttons and the button back to the full window.
    $miniSeek = Find-ById 'MiniSeekSlider'
    $miniSeekBounds = Get-Bounds $miniSeek
    $exitBounds = Get-Bounds $exitMini
    if ($miniSeekBounds.Right -gt $exitBounds.Left -or $miniSeekBounds.Width -lt 48) {
        Stop-Test 'Mini player' ("The mini player's seek bar is {0:0} px wide and ends at {1:0}, past the full-window button at {2:0}." -f $miniSeekBounds.Width, $miniSeekBounds.Right, $exitBounds.Left)
    }
    $range = $miniSeek.GetCurrentPattern([System.Windows.Automation.RangeValuePattern]::Pattern).Current
    Write-Output ("The mini player's seek bar is {0:0} px wide, at {1:0} of {2:0} seconds." -f $miniSeekBounds.Width, $range.Value, $range.Maximum)
    Test-Accessibility 'mini-player'
    # Resized like Windows does it (UI Automation's resize does nothing on a WinUI window): SetWindowPos goes
    # through the window's size limits, the same ones a drag on its edges meets.
    # SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE
    $null = [Smoke.Window]::SetWindowPos($hwnd, [IntPtr]::Zero, 0, 0, 520, 170, 0x16)
    Start-Sleep -Milliseconds 500
    $resized = $window.Current.BoundingRectangle
    $null = [Smoke.Window]::SetWindowPos($hwnd, [IntPtr]::Zero, 0, 0, 2000, 2000, 0x16)
    Start-Sleep -Milliseconds 500
    $largest = $window.Current.BoundingRectangle
    Write-Output ("Mini player resized: {0:0}x{1:0}, at most {2:0}x{3:0}" -f $resized.Width, $resized.Height, $largest.Width, $largest.Height)
    if ([Math]::Abs($resized.Width - 520) -gt 24 -or $largest.Width -gt 744 -or $largest.Height -gt 224) {
        Stop-Test 'Smoke test' ("The mini player should resize to 520x170 and stop at 720x200, not {0:0}x{1:0} and {2:0}x{3:0}." -f $resized.Width, $resized.Height, $largest.Width, $largest.Height)
    }
    [System.Windows.Forms.SendKeys]::SendWait('{ESC}')
    Start-Sleep -Seconds 1
    Test-Running 'after the mini player'
    Write-Output 'The mini player opened at 420x140, resized within its limits, and Esc left it.'

    # Ctrl+, opens Settings (#254): from Albums, and the title bar's button is checked again.
    Select-Navigation 'Albums'
    Start-Sleep -Seconds 1
    $settingsToggle = (Find-ById 'SettingsButton').GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    if ($settingsToggle.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::Off) { Stop-Test 'Settings' 'The title bar''s Settings button is still checked on Albums.' }
    [System.Windows.Forms.SendKeys]::SendWait('^,')
    $null = Find-Element ([System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Equalizer')) 'settings page after Ctrl+,'
    Start-Sleep -Seconds 1
    if ($settingsToggle.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::On) { Stop-Test 'Settings' 'Ctrl+, did not open Settings, or the title bar''s Settings button is not checked there.' }
    Write-Output 'Ctrl+, opened Settings from Albums; the title bar''s Settings button is unchecked on Albums and checked on Settings.'
    # The checked Settings button closes Settings again: back to Albums, unchecked (#357). Then Ctrl+, once more.
    $settingsToggle.Toggle()
    Start-Sleep -Seconds 1
    Test-SettingsLeft 'settings'
    [System.Windows.Forms.SendKeys]::SendWait('^,')
    $null = Find-Element ([System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Equalizer')) 'settings page after Ctrl+, again'
    Start-Sleep -Seconds 1

    # The Servers page from Settings, in the maximized window, is centred like Settings (#347). UI Automation's
    # Invoke on the card failed with an invalid cast, and the first card found can be a stale one without a
    # place on screen: each card found gets the focus (which scrolls it into view) and Space, until the
    # Servers page shows.
    $byId = { param($id) [System.Windows.Automation.PropertyCondition]::new($automation::AutomationIdProperty, $id) }
    $until = (Get-Date).AddSeconds(20)
    $serverList = $null
    while (-not $serverList) {
        foreach ($card in $window.FindAll($scope::Descendants, (& $byId 'SettingsServersCard'))) {
            try { $card.SetFocus(); [System.Windows.Forms.SendKeys]::SendWait(' ') }
            catch { Write-Output "A Servers card could not take the focus: $($_.Exception.Message)" }
            if ($serverList = $window.FindFirst($scope::Descendants, (& $byId 'ServersIntro'))) { break }
        }
        $wait = (Get-Date).AddSeconds(3)
        while (-not $serverList -and (Get-Date) -lt $wait) {
            Start-Sleep -Milliseconds 300
            $serverList = $window.FindFirst($scope::Descendants, (& $byId 'ServersIntro'))
        }
        if (-not $serverList -and (Get-Date) -gt $until) { Stop-Test 'Centred pages' 'The Servers card in Settings did not open the Servers page.' }
    }
    Test-Centred 'servers-from-settings' $serverList
    # The fake server is added now: the page's search no longer offers it (#405).
    $until = (Get-Date).AddSeconds(10)
    while (-not $window.FindFirst($scope::Descendants, [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'No new servers found on your network.')) -and (Get-Date) -lt $until) {
        Start-Sleep -Milliseconds 300
    }
    $offered = $window.FindFirst($scope::Descendants, [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Add Smoke test'))
    if ($offered) { Stop-Test 'Server discovery' 'The Servers page still offers to add the fake server after it was added.' }
    Write-Output 'The Servers page no longer offers the added server.'
    Save-Screenshot 'servers'
    # In the runner's screen (1024 px) the page area is narrower than the page's maximum width, so the content
    # fills it. On a wide screen it does not: there the Servers page sat to the right (#347). Set-DisplayResolution
    # is a Windows Server cmdlet; without it the wide check is skipped.
    $screen = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $wide = $false
    if (Get-Command Set-DisplayResolution -ErrorAction SilentlyContinue) {
        try { Set-DisplayResolution -Width 1920 -Height 1080 -Force; $wide = $true }
        catch { Write-Output "::warning title=Wide screen::No wide screen for the Servers page: $($_.Exception.Message)" }
    }
    else { Write-Output '::warning title=Wide screen::No wide screen for the Servers page: Set-DisplayResolution is not available.' }
    if ($wide) {
        Start-Sleep -Seconds 2
        $window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).SetWindowVisualState([System.Windows.Automation.WindowVisualState]::Maximized)
        Start-Sleep -Seconds 1
        Test-Centred 'servers-wide' ($window.FindFirst($scope::Descendants, (& $byId 'ServersIntro'))) -Report
        Save-Screenshot 'servers-wide'
        # Settings has the same layout: measured by its Servers card, which the focus scrolls into view. Then
        # the Servers page again, opened at this size, against the one that was open when the screen grew.
        Select-Navigation 'Albums'
        Start-Sleep -Seconds 1
        [System.Windows.Forms.SendKeys]::SendWait('^,')
        Start-Sleep -Seconds 2
        $settingsCard = $null
        foreach ($card in $window.FindAll($scope::Descendants, (& $byId 'SettingsServersCard'))) {
            try { $card.SetFocus() } catch { continue }
            Start-Sleep -Milliseconds 500
            $b = $card.Current.BoundingRectangle
            if (-not $b.IsEmpty -and $b.Width -gt 0) { $settingsCard = $card; break }
        }
        if ($settingsCard) {
            Test-Centred 'settings-wide' $settingsCard -Report
            [System.Windows.Forms.SendKeys]::SendWait(' ')
            Start-Sleep -Seconds 2
            Test-Centred 'servers-wide-opened' ($window.FindFirst($scope::Descendants, (& $byId 'ServersIntro'))) -Report
        }
        else { Write-Output 'settings-wide: no Servers card with a place on screen.' }
        Set-DisplayResolution -Width $screen.Width -Height $screen.Height -Force
        Start-Sleep -Seconds 2
        $window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).SetWindowVisualState([System.Windows.Automation.WindowVisualState]::Maximized)
        Start-Sleep -Seconds 1
    }
    if ($centringFailures.Count -gt 0) { Stop-Test 'Centred pages' ($centringFailures -join ' ') }
    # On the Servers page, the Settings button leaves Settings too: back past Settings to Albums (#357).
    (Find-ById 'SettingsButton').GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()
    Start-Sleep -Seconds 1
    Test-SettingsLeft 'servers'

    # Minimum size (#241): shrunk far below it, the window's client area stops at 860x600, and with the queue
    # open every button of the title bar, the now playing bar and the queue is whole inside the window; the
    # bar's buttons do not overlap (its columns slid over each other in a narrow window, #51).
    $window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).SetWindowVisualState([System.Windows.Automation.WindowVisualState]::Normal)
    Start-Sleep -Milliseconds 500
    $null = [Smoke.Window]::SetWindowPos($hwnd, [IntPtr]::Zero, 0, 0, 300, 200, 0x16)
    Start-Sleep -Seconds 1
    $client = [Smoke.Window+Rect]::new()
    $null = [Smoke.Window]::GetClientRect($hwnd, [ref] $client)
    $smallestWidth = $client.Right - $client.Left
    $smallestHeight = $client.Bottom - $client.Top
    Write-Output ("Smallest window: client area {0}x{1}" -f $smallestWidth, $smallestHeight)
    if ([Math]::Abs($smallestWidth - 860) -gt 2 -or [Math]::Abs($smallestHeight - 600) -gt 2) {
        Stop-Test 'Minimum size' ("Shrunk to 300x200, the window's client area is {0}x{1}; it should stop at 860x600." -f $smallestWidth, $smallestHeight)
    }
    [System.Windows.Forms.SendKeys]::SendWait('^q')
    $null = Find-Element ([System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'Up next')) 'queue'
    Start-Sleep -Seconds 1
    $windowBounds = $window.Current.BoundingRectangle
    $controls = [System.Windows.Automation.OrCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button),
        [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::Slider),
        [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::Edit))
    $cut = @()
    $bar = @()
    $checked = 0
    foreach ($control in $window.FindAll($scope::Descendants, $controls)) {
        $region = Get-Region $control
        # The page and the navigation scroll: what is beyond their edges is scrolled, not cut off.
        if ($region -in 'MainContent', 'NavView') { continue }
        $r = $control.Current.BoundingRectangle
        if ($r.IsEmpty -or $r.Width -le 0 -or $control.Current.IsOffscreen) { continue }
        $checked++
        if ($r.Left -lt $windowBounds.Left - 1 -or $r.Top -lt $windowBounds.Top - 1 -or $r.Right -gt $windowBounds.Right + 1 -or $r.Bottom -gt $windowBounds.Bottom + 1) {
            $cut += "'$($control.Current.Name)' ($region)"
        }
        if ($region -eq 'NowPlaying') { $bar += [pscustomobject]@{ Name = $control.Current.Name; Bounds = $r } }
    }
    for ($i = 0; $i -lt $bar.Count; $i++) {
        for ($j = $i + 1; $j -lt $bar.Count; $j++) {
            $a = $bar[$i].Bounds; $b = $bar[$j].Bounds
            if ($a.Left -lt $b.Right - 1 -and $b.Left -lt $a.Right - 1 -and $a.Top -lt $b.Bottom - 1 -and $b.Top -lt $a.Bottom - 1) {
                $cut += "'$($bar[$i].Name)' and '$($bar[$j].Name)' overlap"
            }
        }
    }
    [System.Windows.Forms.SendKeys]::SendWait('^q')
    if ($cut.Count -gt 0) { Stop-Test 'Minimum size' "In the smallest window with the queue open: $($cut -join '; ')." }
    Write-Output "In the smallest window with the queue open, all $checked buttons and fields outside the page are whole, $($bar.Count) of them in the now playing bar."

    # Close the window like a user: the app must shut down without errors and exit with code 0 (#145).
    $window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
    if (-not $process.WaitForExit(20000)) {
        # Where it hangs (#206): the managed stacks of every thread, then the app log (with each shutdown step).
        Write-Output '--- Managed stacks of the running app ---'
        try {
            dotnet tool install --global dotnet-stack --version 10.0.745401 2>&1 | Out-Null
            & (Join-Path $env:USERPROFILE '.dotnet\tools\dotnet-stack.exe') report --process-id $process.Id 2>&1 | ForEach-Object { Write-Output "  $_" }
        }
        catch { Write-Output "No stacks: $($_.Exception.Message)" }
        Stop-Test 'Smoke test' 'Groovefin was still running 20 seconds after its window was closed.'
    }
    # How long each shutdown step took. One that ran over its time limit is skipped by the app (#206): say so
    # without failing. One that failed is a bug: "stop playback" once ran off the UI thread, and the stop
    # never reached the server (#230).
    $failedSteps = @()
    Select-String -Path (Get-AppLog).FullName -Pattern 'Shutdown: ' | ForEach-Object {
        if ($_.Line -match 'did not finish within') { Write-Output "::warning title=Slow shutdown::$($_.Line)" }
        elseif ($_.Line -match 'failed') { $failedSteps += $_.Line; Write-Output "  $($_.Line)" }
        else { Write-Output "  $($_.Line)" }
    }
    if ($failedSteps.Count -gt 0) {
        Stop-Test 'Smoke test' "A shutdown step failed: $($failedSteps -join '; '). The exception is in the app log below."
    }
    $unhandled = Select-String -Path (Get-AppLog).FullName -Pattern 'Unhandled' -SimpleMatch
    if ($unhandled -or $process.ExitCode -ne 0) {
        Stop-Test 'Smoke test' "Groovefin exited with code $($process.ExitCode) or logged an unhandled exception while closing."
    }
    Write-Output 'Closing the window shut Groovefin down cleanly.'

    # Starts with Windows (#395), as the Run entry makes them (--startup), with "Start minimized" on. Without the
    # notification area icon the window opens minimized on the taskbar, and closing it quits, also with "Keep
    # playing when the window is closed" on. With the icon, no window shows; a plain start brings it back, and
    # closing it then hides it while Groovefin keeps running. The settings file has every setting, so each is set
    # where it is.
    $settingsFile = Join-Path $data 'settings.json'
    function Set-Setting([string] $name, [bool] $on) {
        $text = [System.IO.File]::ReadAllText($settingsFile)
        $pattern = '"' + $name + '"\s*:\s*(true|false)'
        if ($text -notmatch $pattern) { Stop-Test 'Start with Windows' "The settings file has no '$name'." }
        [System.IO.File]::WriteAllText($settingsFile, ($text -replace $pattern, ('"' + $name + '": ' + $(if ($on) { 'true' } else { 'false' }))))
    }
    function Get-AppWindow {
        [System.Windows.Automation.AutomationElement]::RootElement.FindFirst($scope::Children,
            [System.Windows.Automation.PropertyCondition]::new($automation::ProcessIdProperty, $process.Id))
    }
    function Start-Groovefin([string] $arguments) {
        $skip = if ($log = Get-AppLog) { @(Get-Content $log.FullName).Count } else { 0 }
        $launched = if ($arguments) { Start-Process -FilePath $Path -ArgumentList $arguments -PassThru } else { Start-Process -FilePath $Path -PassThru }
        $null = $launched.Handle
        $until = (Get-Date).AddSeconds($Seconds)
        do {
            Start-Sleep -Seconds 1
            $ready = @(Get-Content (Get-AppLog).FullName | Select-Object -Skip $skip | Where-Object { $_ -match 'Start-up took' }).Count -gt 0
        } while (-not $ready -and -not $launched.HasExited -and (Get-Date) -lt $until)
        if (-not $ready) { Stop-Test 'Start with Windows' "Groovefin did not finish starting with '$arguments' (exited: $($launched.HasExited))." }
        $launched
    }
    Set-Setting 'startMinimized' $true
    Set-Setting 'closeToTray' $true
    Set-Setting 'showTrayIcon' $false
    $process = Start-Groovefin '--startup'
    $until = (Get-Date).AddSeconds(10)
    do { $appWindow = Get-AppWindow; if (-not $appWindow) { Start-Sleep -Milliseconds 300 } } while (-not $appWindow -and (Get-Date) -lt $until)
    if (-not $appWindow) { Stop-Test 'Start minimized' 'A start with Windows without the notification area icon showed no window.' }
    # The window shows first and is minimized once laid out: wait for that.
    $windowPattern = $appWindow.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern)
    $until = (Get-Date).AddSeconds(10)
    while ($windowPattern.Current.WindowVisualState -ne [System.Windows.Automation.WindowVisualState]::Minimized -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 300 }
    if ($windowPattern.Current.WindowVisualState -ne [System.Windows.Automation.WindowVisualState]::Minimized) {
        Stop-Test 'Start minimized' "A start with Windows with Start minimized left the window $($windowPattern.Current.WindowVisualState) for 10 seconds, not minimized."
    }
    $windowPattern.Close()
    if (-not $process.WaitForExit(20000)) { Stop-Test 'Keep playing' 'Without the notification area icon, closing the window must quit: Groovefin was still running after 20 seconds.' }
    if ($process.ExitCode -ne 0) { Stop-Test 'Keep playing' "Groovefin exited with code $($process.ExitCode) after a start with Windows." }
    Write-Output 'A start with Windows opened the window minimized on the taskbar; without the icon, closing it quit.'

    Set-Setting 'showTrayIcon' $true
    $process = Start-Groovefin '--startup'
    Start-Sleep -Seconds 2
    if (Get-AppWindow) { Stop-Test 'Start minimized' 'With the notification area icon, a start with Windows showed a window.' }
    $again = Start-Process -FilePath $Path -PassThru
    $null = $again.Handle
    if (-not $again.WaitForExit(20000)) { Stop-Test 'Start minimized' 'A second start did not end within 20 seconds.' }
    $until = (Get-Date).AddSeconds(10)
    do { $appWindow = Get-AppWindow; if (-not $appWindow) { Start-Sleep -Milliseconds 300 } } while (-not $appWindow -and (Get-Date) -lt $until)
    if (-not $appWindow) { Stop-Test 'Start minimized' 'A second start did not bring the window back from the notification area.' }
    $windowPattern = $appWindow.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern)
    if ($windowPattern.Current.WindowVisualState -eq [System.Windows.Automation.WindowVisualState]::Minimized) { Stop-Test 'Start minimized' 'A second start left the window minimized.' }
    $windowPattern.Close()
    Start-Sleep -Seconds 3
    if ($process.HasExited) { Stop-Test 'Keep playing' "With the icon and Keep playing on, closing the window quit Groovefin (code $($process.ExitCode))." }
    if (Get-AppWindow) { Stop-Test 'Keep playing' 'With the icon and Keep playing on, closing the window left it shown.' }
    Test-Running 'after the window was closed to the notification area'
    Write-Output 'With the icon, a start with Windows showed no window, a plain start brought it back, and closing it kept Groovefin running.'
    Stop-Process -Id $process.Id -Force
    $null = $process.WaitForExit(10000)

    if ($accessibilityFailures.Count -gt 0) {
        Stop-Test 'Accessibility' "The accessibility scan found errors on: $($accessibilityFailures -join ', '). The errors are listed after each scan above."
    }
}
catch {
    Stop-Test 'Smoke test' "The test failed: $($_.Exception.Message) (line $($_.InvocationInfo.ScriptLineNumber): $($_.InvocationInfo.Line.Trim()))"
}
finally {
    if ($process -and -not $process.HasExited) { Stop-Process -Id $process.Id -Force }

    # Stopping the listener ends the server job's wait for the next request.
    $listener.Stop()
    $server | Wait-Job -Timeout 10 | Out-Null
    $server | Remove-Job -Force
    $discovery.Close()
    $discoveryJob | Wait-Job -Timeout 10 | Out-Null
    $discoveryJob | Remove-Job -Force
}

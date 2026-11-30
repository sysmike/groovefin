using System.Collections.Concurrent;
using CommunityToolkit.Mvvm.Messaging;
using Groovefin.Core.Api;
using Groovefin.Core.Favourites;
using Groovefin.Core.Images;
using Groovefin.Core.Models;
using Groovefin.Core.Servers;
using Groovefin.Core.Services;
using Groovefin.Core.Settings;
using Microsoft.Extensions.Logging;

namespace Groovefin.Core.Downloads;

/// <summary>Why the downloads wait (#327).</summary>
public enum DownloadStop
{
    /// <summary>Nothing stops them: all is downloaded, or a sync runs.</summary>
    None,

    NotSignedIn,

    /// <summary>The PC has no network.</summary>
    Offline,

    /// <summary>The server could not be reached.</summary>
    Unreachable,

    /// <summary>The connection is metered, and downloading there is off.</summary>
    Metered,

    /// <summary>Less than <see cref="DownloadManager.MinFreeBytes"/> are free on the drive.</summary>
    LowDisk,

    /// <summary>The server refused to list the favourites or playlists.</summary>
    LoadFailed,

    /// <summary>The drive of the download folder is not there (#399): a USB drive that is not plugged in.</summary>
    FolderMissing,
}

/// <summary>A song that failed to download, why (not localized: an HTTP status or the error), and how often.</summary>
public sealed record DownloadFailure(string TrackId, string TrackName, string Reason, int Attempts);

/// <summary>How far a download of the Downloads page is (#388).</summary>
public enum DownloadItemState
{
    /// <summary>Every song is on disk in the chosen format.</summary>
    Downloaded,

    /// <summary>Songs are missing and wait for the next sync, or for what stops it.</summary>
    Waiting,

    Downloading,

    /// <summary>A song failed; the failures say why.</summary>
    Failed,
}

/// <summary>
/// One download of the Downloads page (#388): the favourite songs together, or a playlist, favourite album or
/// favourite artist, with its songs on disk and their size. A song several have counts in each.
/// </summary>
public sealed record DownloadItem(DownloadItemKind Kind, string Id, string Name)
{
    /// <summary>The <see cref="Id"/> of the favourite songs, which have none of their own.</summary>
    public const string FavouriteSongsId = "favourite-songs";

    /// <summary>Gets an album's artist; <see langword="null"/> for the others.</summary>
    public string? Artist { get; init; }

    public IReadOnlyList<string> TrackIds { get; init; } = [];

    /// <summary>Gets the songs on disk in the chosen format.</summary>
    public int Downloaded { get; init; }

    /// <summary>Gets the size of its songs on disk.</summary>
    public long Bytes { get; init; }

    public DownloadItemState State { get; init; }

    public IReadOnlyList<DownloadFailure> Failures { get; init; } = [];
}

/// <summary>What turning on a collection would download beyond the files on disk: songs, and about how many bytes (#331).</summary>
public sealed record DownloadEstimate(int Songs, long Bytes);

/// <summary>Where the downloads are: for the Settings page (#327).</summary>
public sealed record DownloadStatus
{
    public static readonly DownloadStatus Empty = new();

    public bool IsSyncing { get; init; }

    /// <summary>Gets the number of wanted songs that have their file in the current format.</summary>
    public int Downloaded { get; init; }

    /// <summary>Gets the number of songs the collections that are on hold, at the last sync.</summary>
    public int Wanted { get; init; }

    /// <summary>Gets the size of all downloaded files.</summary>
    public long Bytes { get; init; }

    /// <summary>Gets the name of a song downloading now, or <see langword="null"/>.</summary>
    public string? Current { get; init; }

    public IReadOnlyList<DownloadFailure> Failures { get; init; } = [];

    public DownloadStop Stopped { get; init; }
}

/// <summary>
/// Keeps the collections that are on in Settings → Downloads on disk (#58, #327, #331): favourite songs, every
/// song of the favourite albums and artists, and all playlists; and the playlists, albums and artists chosen one by
/// one with their Download toggle (#387, <see cref="IDownloadChoices"/>). A sync reads the wanted songs from the server, deletes the files no collection needs any more,
/// and downloads the missing ones, <see cref="Parallel"/> at a time, each to a <c>.part</c> file that is renamed
/// when complete. An interrupted original resumes where it stopped: the <c>.part</c> file's name tells the format
/// and the server's file it was started from, so another one starts over (#427). A song shared by several collections is
/// kept once; one whose file changed on the server (another container or size) is downloaded again. The
/// downloads of a server that left the list are deleted. Each sync also keeps one cover per downloaded album,
/// artist and playlist (<see cref="CoverWidth"/> wide), which the image cache shows when the server cannot be
/// reached (#335).
/// <para>
/// Syncs run one after another in the background: <see cref="FirstSyncDelay"/> after start-up, every
/// <see cref="SyncInterval"/> (those take the songs of what is downloaded and looks unchanged from the index, and
/// ask the server for everything only every <see cref="DownloadSettings.FullReadHours"/> hours, #431), shortly after a change to favourites, playlists or the settings, when the network
/// comes back, after a server or user change, and on <see cref="SyncNowAsync"/>. Nothing downloads while
/// offline, on a metered connection unless allowed, or with less than <see cref="MinFreeBytes"/> free. A song
/// that failed <see cref="MaxAttempts"/> times waits for <see cref="SyncNowAsync"/>.
/// </para>
/// </summary>
public sealed partial class DownloadManager : IOfflineLibrary, IDownloadChoices, IImageFallback, IDisposable
{
    /// <summary>The favourite songs read per sync, at most.</summary>
    public const int MaxFavouriteSongs = 10_000;

    /// <summary>The favourite albums, and the favourite artists, read per sync, at most.</summary>
    public const int MaxFavouriteItems = 2_000;

    /// <summary>Turning on a collection that downloads more asks first (1 GB).</summary>
    public const long LargeDownloadBytes = 1L << 30;

    /// <summary>Songs downloading at a time.</summary>
    public const int Parallel = 2;

    /// <summary>A song that failed this often is tried again only on <see cref="SyncNowAsync"/>.</summary>
    public const int MaxAttempts = 3;

    /// <summary>Downloads stop when less is free on the drive (1 GB).</summary>
    public const long MinFreeBytes = 1L << 30;

    public static readonly TimeSpan FirstSyncDelay = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan SyncInterval = TimeSpan.FromMinutes(30);

    /// <summary>A change syncs this long after it, so a run of changes syncs once.</summary>
    public static readonly TimeSpan ChangeDelay = TimeSpan.FromSeconds(3);

    /// <summary>How long the first song after start-up waits for the index (see <see cref="FileOf"/>).</summary>
    public static readonly TimeSpan IndexWait = TimeSpan.FromSeconds(2);

    /// <summary>The width of the covers kept with the downloads (#335); the pages scale them to their size.</summary>
    public const int CoverWidth = 512;

    /// <summary>A download that receives nothing for this long fails.</summary>
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(1);

    /// <summary>A sync saves the index after this many downloaded songs, not after each (#431), and when it ends.</summary>
    public const int SaveEverySongs = 25;

    /// <summary>A sync saves the index when the last save is this long ago, however few songs came since (#431).</summary>
    public static readonly TimeSpan SaveInterval = TimeSpan.FromSeconds(30);

    private const string PartExtension = ".part";

    private const string CoverExtension = ".img";

    private const string AacExtension = ".aac";

    private const string Mp4Extension = ".m4a";

    /// <summary>A song's size per second without a size from the server: CD quality, 1,411 kbit/s.</summary>
    private const double CdBytesPerSecond = 176_400;

    private readonly IJellyfinClient _client;
    private readonly ILibraryService _library;
    private readonly IPlaylistService _playlists;
    private readonly IDownloadSource _source;
    private readonly IDownloadStore _store;
    private readonly ISettingsService _settings;
    private readonly INetworkStatus _network;
    private readonly IServerManager _servers;
    private readonly IMessenger _messenger;
    private readonly TimeProvider _time;
    private readonly ILogger<DownloadManager> _logger;
    private readonly IImageSource? _images;
    private readonly ITimer _interval;
    private readonly ITimer _soon;

    private readonly Lock _gate = new();
    private CancellationTokenSource _cancel = new();
    private Task _worker = Task.CompletedTask;
    private bool _running;
    private bool _pending;
    private bool _pendingManual;
    private bool _pendingAllowMetered;
    private bool _pendingFull;
    private bool _disposed;

    // A move of the downloads runs (#399): syncs wait for it.
    private bool _moving;

    // The loaded index and whose it is: changed and saved only under _indexGate, one at a time; each change
    // also takes _indexLock, so Publish can count on any thread meanwhile.
    private readonly SemaphoreSlim _indexGate = new(1, 1);
    private readonly Lock _indexLock = new();
    private string? _key;
    private DownloadIndex _index = new();

    // Songs added to the index since it was last saved, and when that was (#431). Under _indexGate.
    private int _unsaved;
    private long _savedAt;

    private readonly ConcurrentDictionary<string, DownloadFailure> _failures = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _current = new(StringComparer.Ordinal);
    private DownloadStatus _status = DownloadStatus.Empty;
    private (string? Key, int Songs, long Bytes) _downloads;
    private volatile bool _syncing;
    private volatile DownloadStop _stopped;

    public DownloadManager(
        IJellyfinClient client,
        ILibraryService library,
        IPlaylistService playlists,
        IDownloadSource source,
        IDownloadStore store,
        ISettingsService settings,
        INetworkStatus network,
        IServerManager servers,
        IMessenger messenger,
        TimeProvider time,
        ILogger<DownloadManager> logger,
        IImageSource? images = null)
    {
        _client = client;
        _library = library;
        _playlists = playlists;
        _source = source;
        _store = store;
        _settings = settings;
        _network = network;
        _servers = servers;
        _messenger = messenger;
        _time = time;
        _logger = logger;
        _images = images;
        _interval = time.CreateTimer(_ => _ = SyncOnTimerAsync(), null, FirstSyncDelay, SyncInterval);
        _soon = time.CreateTimer(_ => _ = RequestAsync(manual: false), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        _settings.Changed += OnSettingsChanged;
        _network.Changed += OnNetworkChanged;
        _servers.Changed += OnServersChanged;
        messenger.Register<DownloadManager, FavouriteChangedMessage>(this, static (r, _) => r.OnCollectionChanged(favourites: true));
        messenger.Register<DownloadManager, PlaylistChangedMessage>(this, static (r, _) => r.OnCollectionChanged(favourites: false));
        messenger.Register<DownloadManager, PlaylistTracksAddedMessage>(this, static (r, _) => r.OnCollectionChanged(favourites: false));
        messenger.Register<DownloadManager, PlaylistDeletedMessage>(this, static (r, _) => r.OnCollectionChanged(favourites: false));

        // The player asks for files from the first song on (#333).
        MoveLegacyChoices();
        _ = RefreshStatusAsync();
    }

    /// <summary>Raised on any thread after <see cref="Status"/> changed.</summary>
    public event EventHandler? StatusChanged;

    public event EventHandler? Changed;

    /// <summary>Gets the folder that holds the downloads (#399).</summary>
    public string Folder => _store.Root;

    public DownloadStatus Status
    {
        get
        {
            lock (_gate)
            {
                return _status;
            }
        }
    }

    /// <summary>
    /// Gets the song's downloaded file (#333): any format, as long as it is on disk. Reads the user's index first
    /// when none is loaded yet (the first song after start-up).
    /// </summary>
    public string? FileOf(string trackId)
    {
        if (_client.Connection?.UserDataKey is not { } key)
        {
            return null;
        }

        EnsureLoaded(key);
        string? fileName;
        lock (_indexLock)
        {
            fileName = _key == key && _index.Tracks.TryGetValue(trackId, out var downloaded) ? downloaded.FileName : null;
        }

        if (fileName is null)
        {
            return null;
        }

        var path = Path.Join(_store.FolderOf(key), fileName);
        return File.Exists(path) ? path : null;
    }

    /// <summary>The cover kept with the downloads (#335): the item's, or with its tag changed meanwhile its older one.</summary>
    public string? Find(ImageRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Kind != ImageKind.Primary || _client.Connection?.UserDataKey is not { } key)
        {
            return null;
        }

        var folder = _store.CoversOf(key);
        var exact = Path.Join(folder, CoverName(request.ItemId, request.Tag));
        if (File.Exists(exact))
        {
            return exact;
        }

        try
        {
            return Directory.Exists(folder) ? Directory.EnumerateFiles(folder, request.ItemId + "_*" + CoverExtension).FirstOrDefault() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    public bool IsDownloaded(string trackId)
    {
        if (_client.Connection?.UserDataKey is not { } key)
        {
            return false;
        }

        EnsureLoaded(key);
        lock (_indexLock)
        {
            return _key == key && _index.Tracks.ContainsKey(trackId);
        }
    }

    public bool IsComplete(string itemId)
    {
        if (_client.Connection?.UserDataKey is not { } key)
        {
            return false;
        }

        EnsureLoaded(key);
        lock (_indexLock)
        {
            if (_key != key)
            {
                return false;
            }

            var songs = _index.Albums.FirstOrDefault(a => a.Album.Id == itemId)?.TrackIds
                ?? _index.Artists.FirstOrDefault(a => a.Artist.Id == itemId)?.TrackIds
                ?? _index.Playlists.FirstOrDefault(p => p.Playlist.Id == itemId)?.TrackIds;
            return songs is { Count: > 0 } && songs.All(_index.Tracks.ContainsKey);
        }
    }

    /// <summary>Syncs at once, as a change does: a song that failed <see cref="MaxAttempts"/> times waits.</summary>
    public Task SyncAsync() => RequestAsync(manual: false);

    /// <summary>
    /// The sync of the timer (#431): nothing has asked for it, so it takes the songs of the playlists, albums and
    /// artists it knows from the index instead of asking the server for each, unless the last sync that read
    /// everything is <see cref="DownloadSettings.FullReadHours"/> hours ago.
    /// </summary>
    internal Task SyncOnTimerAsync() => RequestAsync(manual: false, full: false);

    /// <summary>
    /// Syncs at once and tries every failed song again (Settings → Sync now); <paramref name="allowMetered"/>
    /// downloads on a metered connection this time although the setting is off.
    /// </summary>
    public Task SyncNowAsync(bool allowMetered = false) => RequestAsync(manual: true, allowMetered);

    /// <summary>Reads the signed-in user's index, so <see cref="Status"/> shows what is on disk before the first sync.</summary>
    public async Task RefreshStatusAsync()
    {
        if (_client.Connection?.UserDataKey is not { } key)
        {
            Publish(null, DownloadStop.NotSignedIn);
            return;
        }

        await _indexGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await LoadIndexAsync(key, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The index could not be read (#428; the store logged it): no downloads for now, and the next use reads again.
        }
        finally
        {
            _indexGate.Release();
        }

        Publish(key, _store.IsAvailable ? _stopped : DownloadStop.FolderMissing);
    }

    /// <summary>
    /// Reads what <paramref name="settings"/> would download beyond the files on disk now (#331): the songs, and
    /// their size from the server's files (the original) or from their length at the bitrate (AAC).
    /// </summary>
    /// <exception cref="JellyfinException">The server could not list the songs.</exception>
    public async Task<DownloadEstimate> EstimateAsync(DownloadSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (_client.Connection?.UserDataKey is not { } key)
        {
            return new DownloadEstimate(0, 0);
        }

        var wanted = await LoadWantedAsync(settings, key, known: null, cancellationToken).ConfigureAwait(false);
        var format = DownloadFormat.From(settings);
        List<Track> missing;
        await _indexGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var index = await LoadIndexAsync(key, cancellationToken).ConfigureAwait(false);
            lock (_indexLock)
            {
                missing = [.. wanted.Tracks.Values.Where(track => NeedsDownload(index, wanted, track.Id, format))];
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The index could not be read (#428): as if nothing were on disk.
            missing = [.. wanted.Tracks.Values];
        }
        finally
        {
            _indexGate.Release();
        }

        return new DownloadEstimate(missing.Count, missing.Sum(track => EstimatedSize(track, wanted.Files.GetValueOrDefault(track.Id), format)));
    }

    /// <summary>Stops the sync that runs and deletes all of the signed-in user's downloads.</summary>
    public async Task RemoveAllAsync()
    {
        await StopRunningAsync().ConfigureAwait(false);
        if (_client.Connection?.UserDataKey is not { } key)
        {
            return;
        }

        await _indexGate.WaitAsync().ConfigureAwait(false);
        try
        {
            _store.DeleteAll(key);
            Reset(key);
        }
        finally
        {
            _indexGate.Release();
        }

        LogRemovedAll();
        Publish(key, DownloadStop.None);
    }

    /// <summary>
    /// Gets the signed-in user's downloads for the Downloads page (#388), from the last sync: the favourite songs,
    /// then the playlists, albums and artists, each by name. Empty before the index is read.
    /// </summary>
    public IReadOnlyList<DownloadItem> GetItems()
    {
        if (_client.Connection?.UserDataKey is not { } key)
        {
            return [];
        }

        var format = DownloadFormat.From(_settings.Current.Downloads).Key;
        var current = _current.Keys.ToHashSet(StringComparer.Ordinal);
        var failures = _failures.ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal);
        lock (_indexLock)
        {
            if (_key != key)
            {
                return [];
            }

            var index = _index;
            DownloadItem Item(DownloadItemKind kind, string id, string name, IReadOnlyList<string> trackIds, string? artist = null)
            {
                var onDisk = trackIds.Distinct(StringComparer.Ordinal)
                    .Select(t => index.Tracks.GetValueOrDefault(t))
                    .OfType<DownloadedTrack>()
                    .Where(t => t.Format == format)
                    .ToList();
                List<DownloadFailure> failed = [.. trackIds.Distinct(StringComparer.Ordinal).Select(t => failures.GetValueOrDefault(t)).OfType<DownloadFailure>()];
                var songs = trackIds.Distinct(StringComparer.Ordinal).Count();
                return new DownloadItem(kind, id, name)
                {
                    Artist = artist,
                    TrackIds = trackIds,
                    Downloaded = onDisk.Count,
                    Bytes = onDisk.Sum(t => t.Size),
                    Failures = failed,
                    State = trackIds.Any(current.Contains) ? DownloadItemState.Downloading
                        : failed.Count > 0 ? DownloadItemState.Failed
                        : onDisk.Count < songs ? DownloadItemState.Waiting
                        : DownloadItemState.Downloaded,
                };
            }

            List<DownloadItem> items = [];
            if (index.FavouriteSongs.Count > 0)
            {
                items.Add(Item(DownloadItemKind.FavouriteSongs, DownloadItem.FavouriteSongsId, string.Empty, index.FavouriteSongs));
            }

            items.AddRange(index.Playlists.OrderBy(p => p.Playlist.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(p => Item(DownloadItemKind.Playlist, p.Playlist.Id, p.Playlist.Name, p.TrackIds)));
            items.AddRange(index.Albums.OrderBy(a => a.Album.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(a => Item(DownloadItemKind.Album, a.Album.Id, a.Album.Name, a.TrackIds, a.Album.AlbumArtist)));
            items.AddRange(index.Artists.OrderBy(a => a.Artist.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(a => Item(DownloadItemKind.Artist, a.Artist.Id, a.Artist.Name, a.TrackIds)));
            return items;
        }
    }

    /// <summary>Gets what the signed-in user removed from the downloads (#388), by name.</summary>
    public IReadOnlyList<DownloadExclusion> Removed =>
        _client.Connection?.UserDataKey is { } key && _settings.Current.Downloads.Removed.GetValueOrDefault(key) is { } removed
            ? [.. removed.OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)]
            : [];

    /// <summary>Gets the free bytes on the download folder's drive, or <see langword="null"/> without it.</summary>
    public long? FreeBytes()
    {
        if (_client.Connection?.UserDataKey is not { } key || !_store.IsAvailable)
        {
            return null;
        }

        try
        {
            return _store.FreeSpace(key);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _cancel.Cancel();
        }

        _interval.Dispose();
        _soon.Dispose();
        _settings.Changed -= OnSettingsChanged;
        _network.Changed -= OnNetworkChanged;
        _servers.Changed -= OnServersChanged;
        _messenger.UnregisterAll(this);
    }

    private void OnCollectionChanged(bool favourites)
    {
        var downloads = _settings.Current.Downloads;
        var anyChosen = _client.Connection?.UserDataKey is { } key && downloads.Chosen.GetValueOrDefault(key) is { Count: > 0 };
        if (favourites ? downloads.AnyFavourites : downloads.Playlists || anyChosen)
        {
            SyncSoon();
        }
    }

    private void OnSettingsChanged(object? sender, SettingsChangedEventArgs e)
    {
        if (e.OldSettings.Downloads != e.NewSettings.Downloads)
        {
            // A switch turned off stops its downloads, a new format starts over.
            _ = StopRunningAsync();
            SyncSoon();
        }
    }

    private void OnNetworkChanged(object? sender, EventArgs e)
    {
        if (_network.IsOnline)
        {
            SyncSoon();
        }
    }

    private void OnServersChanged(object? sender, EventArgs e)
    {
        MoveLegacyChoices();
        _ = StopRunningAsync();
        _ = RemoveOtherServersAsync();
        _ = RefreshStatusAsync();
        SyncSoon();
    }

    /// <summary>
    /// Loads the user's index at once when none is (only the first song after start-up or a user change gets here
    /// before <see cref="RefreshStatusAsync"/> is done). The gate is held only briefly, by loads and saves that never
    /// wait for the UI thread, so the wait is short; after <see cref="IndexWait"/> the song streams instead.
    /// </summary>
    private void EnsureLoaded(string key)
    {
        lock (_indexLock)
        {
            if (_key == key)
            {
                return;
            }
        }

        if (!_indexGate.Wait(IndexWait))
        {
            return;
        }

        try
        {
            // Every await below runs without the caller's context, so waiting here cannot deadlock.
            LoadIndexAsync(key, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The index could not be read (#428; the store logged it): the song streams.
        }
        finally
        {
            _indexGate.Release();
        }
    }

    /// <summary>
    /// Deletes the downloads of servers no longer in the list. A server at another address now keeps its
    /// downloads: their folder is named after the server's ID (#429). A folder still named after the address of a
    /// server in the list, by a version before that, stays until its user signs in and it is renamed.
    /// </summary>
    private async Task RemoveOtherServersAsync()
    {
        var known = _servers.Servers
            .SelectMany(p => new[] { ServerConnection.ServerKeyOf(p.Id), ServerConnection.ServerKeyOf(p.Address) })
            .ToList();
        await _indexGate.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var key in _store.Keys().Where(k => !known.Any(server => k.EndsWith("-" + server, StringComparison.Ordinal))))
            {
                try
                {
                    _store.DeleteAll(key);
                    LogServerRemoved(key);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Logged by the store; the next change tries again.
                }

                if (key == _key)
                {
                    lock (_indexLock)
                    {
                        _key = null;
                        _index = new DownloadIndex();
                    }
                }
            }
        }
        finally
        {
            _indexGate.Release();
        }
    }

    /// <summary>Computes <see cref="Status"/> from the loaded index and raises <see cref="StatusChanged"/>.</summary>
    private void Publish(string? key, DownloadStop stopped)
    {
        var format = DownloadFormat.From(_settings.Current.Downloads).Key;
        bool loaded;
        int wanted = 0, downloaded = 0;
        long bytes = 0;
        int songs = 0;
        lock (_indexLock)
        {
            loaded = key is not null && key == _key;
            if (loaded)
            {
                var index = _index;
                songs = index.Tracks.Count;
                var ids = index.WantedTrackIds().ToHashSet(StringComparer.Ordinal);
                wanted = ids.Count;
                downloaded = ids.Count(id => index.Tracks.TryGetValue(id, out var t) && t.Format == format);
                bytes = index.Tracks.Values.Sum(t => t.Size);
            }
        }

        var status = loaded
            ? new DownloadStatus
            {
                IsSyncing = _syncing,
                Wanted = wanted,
                Downloaded = downloaded,
                Bytes = bytes,
                Current = _current.Values.FirstOrDefault(),
                Failures = [.. _failures.Values.OrderBy(f => f.TrackName, StringComparer.CurrentCulture)],
                Stopped = stopped,
            }
            : DownloadStatus.Empty with { IsSyncing = _syncing, Stopped = stopped };

        // The marks in the lists follow what is on disk: another user, or songs downloaded or deleted.
        var downloads = (loaded ? key : null, songs, bytes);
        bool statusChanged, downloadsChanged;
        lock (_gate)
        {
            statusChanged = status != _status;
            downloadsChanged = downloads != _downloads;
            _status = status;
            _downloads = downloads;
        }

        if (statusChanged)
        {
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }

        if (downloadsChanged)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Moving the audio of {FileName} to the front failed")]
    private partial void LogCompactFailed(Exception exception, string fileName);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Renaming {FileName} to .m4a failed")]
    private partial void LogRenameFailed(Exception exception, string fileName);

    [LoggerMessage(Level = LogLevel.Information, Message = "Downloading {Count} songs as {Format}")]
    private partial void LogDownloading(int count, string format);

    [LoggerMessage(Level = LogLevel.Information, Message = "Downloaded {TrackId} ({Bytes} bytes)")]
    private partial void LogDownloaded(string trackId, long bytes);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Downloading {TrackId} failed (attempt {Attempts})")]
    private partial void LogDownloadFailed(Exception exception, string trackId, int attempts);

    [LoggerMessage(Level = LogLevel.Information, Message = "The server was unreachable while downloading {TrackId}")]
    private partial void LogUnreachable(Exception exception, string trackId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Reading the songs to download failed")]
    private partial void LogLoadFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "The {Kind} {Name} chosen to download is no longer on the server")]
    private partial void LogChosenGone(DownloadItemKind kind, string name);

    [LoggerMessage(Level = LogLevel.Error, Message = "A download sync failed unexpectedly; the next one runs as usual")]
    private partial void LogSyncFailedUnexpectedly(Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A download sync failed")]
    private partial void LogSyncFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Removed the downloads {Key} of a server no longer in the list")]
    private partial void LogServerRemoved(string key);

    [LoggerMessage(Level = LogLevel.Information, Message = "Keeping the cover of {ItemId} failed")]
    private partial void LogCoverFailed(Exception exception, string itemId);

    [LoggerMessage(Level = LogLevel.Information, Message = "The unfinished download of {TrackId} could not be resumed at {Offset} bytes; it starts over")]
    private partial void LogPartDiscarded(string trackId, long offset);

    [LoggerMessage(Level = LogLevel.Information, Message = "The file of {TrackId} was on disk but not in the index; it is kept")]
    private partial void LogAdopted(string trackId);

    [LoggerMessage(Level = LogLevel.Information, Message = "All downloads removed")]
    private partial void LogRemovedAll();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Deleting the download {FileName} failed")]
    private partial void LogDeleteFailed(Exception exception, string fileName);
}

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

// A sync: what is wanted (the switches and the choices), and downloading what is missing.
public sealed partial class DownloadManager
{
    private void SyncSoon()
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                _soon.Change(ChangeDelay, Timeout.InfiniteTimeSpan);
            }
        }
    }

    /// <summary>Asks for a sync. One runs at a time; a request while one runs syncs again after it.</summary>
    private Task RequestAsync(bool manual, bool allowMetered = false, bool full = true)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return Task.CompletedTask;
            }

            _pending = true;
            _pendingManual |= manual;
            _pendingAllowMetered |= allowMetered;
            _pendingFull |= full;
            if (_moving)
            {
                // The move syncs when it is done.
                return Task.CompletedTask;
            }

            if (!_running)
            {
                _running = true;
                _worker = Task.Run(WorkAsync);
            }

            return _worker;
        }
    }

    private async Task WorkAsync()
    {
        while (true)
        {
            bool manual, allowMetered, full;
            CancellationToken cancellationToken;
            lock (_gate)
            {
                if (!_pending || _disposed || _moving)
                {
                    _running = false;
                    return;
                }

                _pending = false;
                manual = _pendingManual;
                allowMetered = _pendingAllowMetered;
                full = _pendingFull;
                _pendingManual = false;
                _pendingAllowMetered = false;
                _pendingFull = false;
                cancellationToken = _cancel.Token;
            }

            try
            {
                await RunAsync(manual, allowMetered, full, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Stopped for a change: the next request syncs with it.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogSyncFailed(ex);
            }
            catch (Exception ex) when (Unexpected(ex))
            {
                // Logged by the filter. Left uncaught, it would end this loop with _running still set, and no
                // sync would start again until the app restarts (#433).
            }
            finally
            {
                _current.Clear();
                _syncing = false;
            }

            try
            {
                Publish(_client.Connection?.UserDataKey, _stopped);
            }
            catch (Exception ex) when (Unexpected(ex))
            {
                // A subscriber of the status failed: the loop goes on all the same (#433).
            }
        }
    }

    /// <summary>Logs an error a sync was not prepared for; always <see langword="true"/>, for an exception filter.</summary>
    private bool Unexpected(Exception exception)
    {
        LogSyncFailedUnexpectedly(exception);
        return true;
    }

    /// <summary>Cancels the sync that runs and those asked for, and waits until it has stopped.</summary>
    private async Task StopRunningAsync()
    {
        Task worker;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            var cancel = _cancel;
            _cancel = new CancellationTokenSource();
            cancel.Cancel();
            _pending = false;
            _pendingManual = false;
            _pendingAllowMetered = false;
            _pendingFull = false;
            worker = _worker;
        }

        await worker.ConfigureAwait(false);
    }

    private async Task RunAsync(bool manual, bool allowMetered, bool full, CancellationToken cancellationToken)
    {
        if (_client.Connection?.UserDataKey is not { } key)
        {
            _stopped = DownloadStop.NotSignedIn;
            return;
        }

        if (manual)
        {
            _failures.Clear();
        }

        // Without its drive the folder looks empty: nothing may be deleted or downloaded again meanwhile.
        if (!_store.IsAvailable)
        {
            _stopped = DownloadStop.FolderMissing;
            return;
        }

        _store.RemoveLeftovers();
        var settings = _settings.Current.Downloads;
        _stopped = DownloadStop.None;
        if (!settings.AnyCollection)
        {
            // Everything off: nothing is wanted any more, offline too.
            await RemoveFolderAsync(key, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!_network.IsOnline)
        {
            _stopped = DownloadStop.Offline;
            return;
        }

        _syncing = true;
        Publish(key, DownloadStop.None);
        Wanted wanted;
        try
        {
            var known = full ? null : await KnownAsync(key, cancellationToken).ConfigureAwait(false);
            wanted = await LoadWantedAsync(settings, key, known, cancellationToken).ConfigureAwait(false);
        }
        catch (JellyfinException ex)
        {
            LogLoadFailed(ex);
            _stopped = ex.StatusCode is null ? DownloadStop.Unreachable : DownloadStop.LoadFailed;
            return;
        }

        var format = DownloadFormat.From(settings);
        var index = await UpdateIndexAsync(key, wanted, format, cancellationToken).ConfigureAwait(false);
        try
        {
            await DownloadMissingAsync(key, index, wanted, format, settings, allowMetered, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Also when stopped or failed: what was downloaded is in the index (#431).
            await SaveIndexAsync(key, index, onlyWhenDue: false).ConfigureAwait(false);
        }
    }

    /// <summary>Downloads the wanted songs the index does not have, then the covers.</summary>
    private async Task DownloadMissingAsync(
        string key, DownloadIndex index, Wanted wanted, DownloadFormat format, DownloadSettings settings, bool allowMetered, CancellationToken cancellationToken)
    {
        var missing = new ConcurrentQueue<Track>(wanted.Tracks.Values.Where(track => NeedsDownload(index, wanted, track.Id, format) && !GaveUp(track.Id)));
        Publish(key, DownloadStop.None);
        if (missing.IsEmpty)
        {
            await KeepCoversAsync(key, index, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (_network.IsMetered && !settings.AllowMetered && !allowMetered)
        {
            _stopped = DownloadStop.Metered;
            return;
        }

        LogDownloading(missing.Count, format.Key);
        var stop = DownloadStop.None;
        async Task DownloadAllAsync()
        {
            while (stop == DownloadStop.None && missing.TryDequeue(out var track))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_store.FreeSpace(key) < MinFreeBytes)
                {
                    stop = DownloadStop.LowDisk;
                }
                else if (!_network.IsOnline)
                {
                    stop = DownloadStop.Offline;
                }
                else if (!await DownloadAsync(key, index, track, wanted.Files.GetValueOrDefault(track.Id), format, cancellationToken).ConfigureAwait(false))
                {
                    stop = DownloadStop.Unreachable;
                }
            }
        }

        await Task.WhenAll(Enumerable.Range(0, Parallel).Select(_ => DownloadAllAsync())).ConfigureAwait(false);
        _stopped = stop;
        if (stop == DownloadStop.None)
        {
            await KeepCoversAsync(key, index, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// What the index knows of the collections, for a sync of the timer (#431); or <see langword="null"/> when
    /// everything is to be read from the server: nothing was yet, or <see cref="DownloadSettings.FullReadHours"/> hours ago.
    /// </summary>
    private async Task<Known?> KnownAsync(string key, CancellationToken cancellationToken)
    {
        await _indexGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var index = await LoadIndexAsync(key, cancellationToken).ConfigureAwait(false);
            var now = _time.GetUtcNow();
            var interval = TimeSpan.FromHours(Math.Max(0, _settings.Current.Downloads.FullReadHours));
            lock (_indexLock)
            {
                return index.LastFullRead is { } last && last <= now && now - last < interval
                    ? new Known(
                        index.Tracks.ToDictionary(t => t.Key, t => t.Value.Track, StringComparer.Ordinal),
                        index.Playlists.ToDictionary(p => p.Playlist.Id, StringComparer.Ordinal),
                        index.Albums.ToDictionary(a => a.Album.Id, StringComparer.Ordinal),
                        index.Artists.ToDictionary(a => a.Artist.Id, StringComparer.Ordinal))
                    : null;
            }
        }
        finally
        {
            _indexGate.Release();
        }
    }

    /// <summary>
    /// Reads the wanted songs from the server. With <paramref name="known"/>, a playlist, album or artist whose
    /// songs are all downloaded, and that looks unchanged, keeps the songs the index has for it (#431): the server
    /// is asked for the lists of playlists and favourites, but not for the songs of each item.
    /// </summary>
    private async Task<Wanted> LoadWantedAsync(DownloadSettings settings, string key, Known? known, CancellationToken cancellationToken)
    {
        // What was removed on the Downloads page (#388) stays in its collection, but is not downloaded.
        var removed = (settings.Removed.GetValueOrDefault(key) ?? []).Select(r => (r.Kind, r.Id)).ToHashSet();
        var tracks = new Dictionary<string, Track>(StringComparer.Ordinal);
        List<string> favourites = [];
        List<DownloadedPlaylist> playlists = [];
        List<DownloadedAlbum> albums = [];
        List<DownloadedArtist> artists = [];
        void Add(IEnumerable<Track> songs)
        {
            foreach (var song in songs)
            {
                tracks.TryAdd(song.Id, song);
            }
        }

        async Task AddPlaylistAsync(Playlist playlist)
        {
            if (known?.SongsOf(playlist) is { } kept)
            {
                Add(kept.Select(id => known.Tracks[id]));
                playlists.Add(new DownloadedPlaylist { Playlist = playlist, TrackIds = kept });
                return;
            }

            var entries = await _playlists.GetEntriesAsync(playlist.Id, cancellationToken).ConfigureAwait(false);
            Add(entries.Select(e => e.Track));
            playlists.Add(new DownloadedPlaylist { Playlist = playlist, TrackIds = [.. entries.Select(e => e.Track.Id)] });
        }

        async Task AddAlbumAsync(Album album)
        {
            if (known?.SongsOf(album) is { } kept)
            {
                Add(kept.Select(id => known.Tracks[id]));
                albums.Add(new DownloadedAlbum { Album = album, TrackIds = kept });
                return;
            }

            var songs = await _library.GetAlbumTracksAsync(album.Id, cancellationToken).ConfigureAwait(false);
            Add(songs);
            albums.Add(new DownloadedAlbum { Album = album, TrackIds = [.. songs.Select(t => t.Id)] });
        }

        async Task AddArtistAsync(Artist artist)
        {
            if (known?.SongsOf(artist) is { } kept)
            {
                Add(kept.Select(id => known.Tracks[id]));
                artists.Add(new DownloadedArtist { Artist = artist, TrackIds = kept });
                return;
            }

            var songs = await _library.GetArtistTracksAsync(artist.Id, cancellationToken).ConfigureAwait(false);
            Add(songs);
            artists.Add(new DownloadedArtist { Artist = artist, TrackIds = [.. songs.Select(t => t.Id)] });
        }

        if (settings.FavouriteSongs)
        {
            foreach (var track in await _library.GetFavouriteTracksAsync(MaxFavouriteSongs, cancellationToken).ConfigureAwait(false))
            {
                tracks.TryAdd(track.Id, track);
                favourites.Add(track.Id);
            }
        }

        if (settings.Playlists)
        {
            foreach (var playlist in (await _playlists.GetPlaylistsAsync(cancellationToken).ConfigureAwait(false))
                .Where(p => !removed.Contains((DownloadItemKind.Playlist, p.Id))))
            {
                await AddPlaylistAsync(playlist).ConfigureAwait(false);
            }
        }

        if (settings.FavouriteAlbums)
        {
            var favourite = await _library.GetAlbumsAsync(new AlbumQuery { FavouritesOnly = true, Limit = MaxFavouriteItems }, cancellationToken).ConfigureAwait(false);
            foreach (var album in favourite.Items.Where(a => !removed.Contains((DownloadItemKind.Album, a.Id))))
            {
                await AddAlbumAsync(album).ConfigureAwait(false);
            }
        }

        if (settings.FavouriteArtists)
        {
            // Every artist, not only album artists: a heart on a featured artist counts too.
            var query = new ArtistQuery { FavouritesOnly = true, AlbumArtistsOnly = false, Limit = MaxFavouriteItems };
            var favourite = await _library.GetArtistsAsync(query, cancellationToken).ConfigureAwait(false);
            foreach (var artist in favourite.Items.Where(a => !removed.Contains((DownloadItemKind.Artist, a.Id))))
            {
                await AddArtistAsync(artist).ConfigureAwait(false);
            }
        }

        // Chosen one by one (#387): what a collection already has comes once.
        foreach (var choice in settings.Chosen.GetValueOrDefault(key) ?? [])
        {
            if (choice.Kind == DownloadItemKind.Playlist && playlists.All(p => p.Playlist.Id != choice.Id)
                && await ChosenAsync(choice, () => _playlists.GetPlaylistAsync(choice.Id, cancellationToken)).ConfigureAwait(false) is { } playlist)
            {
                await AddPlaylistAsync(playlist).ConfigureAwait(false);
            }
            else if (choice.Kind == DownloadItemKind.Album && albums.All(a => a.Album.Id != choice.Id)
                && await ChosenAsync(choice, () => _library.GetAlbumAsync(choice.Id, cancellationToken)).ConfigureAwait(false) is { } album)
            {
                await AddAlbumAsync(album).ConfigureAwait(false);
            }
            else if (choice.Kind == DownloadItemKind.Artist && artists.All(a => a.Artist.Id != choice.Id)
                && await ChosenAsync(choice, () => _library.GetArtistAsync(choice.Id, cancellationToken)).ConfigureAwait(false) is { } artist)
            {
                await AddArtistAsync(artist).ConfigureAwait(false);
            }
        }

        // The files on the server: a changed one downloads the song again, and their sizes tell how much a
        // collection downloads.
        var files = tracks.Count > 0
            ? await _library.GetTrackFilesAsync([.. tracks.Keys], cancellationToken).ConfigureAwait(false)
            : new Dictionary<string, TrackFile>();
        return new Wanted(tracks, favourites, playlists, albums, artists, files, Full: known is null);
    }

    /// <summary>
    /// Reads a chosen item from the server, or <see langword="null"/> when the server no longer has it: the choice
    /// stays, and the item downloads again should it come back.
    /// </summary>
    private async Task<T?> ChosenAsync<T>(DownloadChoice choice, Func<Task<T>> load)
        where T : class
    {
        try
        {
            return await load().ConfigureAwait(false);
        }
        catch (JellyfinException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            LogChosenGone(choice.Kind, choice.Name);
            return null;
        }
    }

    /// <summary>
    /// Whether the song has no file yet, one in another format, or one the server has since replaced. An original
    /// Windows cannot play, kept as it was before #362, comes again as AAC.
    /// </summary>
    private static bool NeedsDownload(DownloadIndex index, Wanted wanted, string trackId, DownloadFormat format)
    {
        if (!index.Tracks.TryGetValue(trackId, out var downloaded) || downloaded.Format != format.Key)
        {
            return true;
        }

        var file = wanted.Files.GetValueOrDefault(trackId);
        if (format.For(file).Kind != format.Kind && !downloaded.FileName.EndsWith(AacExtension, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return downloaded.FileVersion is { } old && file is not null && file.Mark != old;
    }

    /// <summary>A song's download size: its file's for the original, its length at the bitrate for AAC.</summary>
    private static long EstimatedSize(Track track, TrackFile? file, DownloadFormat format)
    {
        var seconds = track.Duration?.TotalSeconds ?? 0;
        format = format.For(file);
        return format.Kind == DownloadFormatKind.Aac
            ? (long)(seconds * format.AacBitrateKbps * 125)
            : file?.Size ?? (long)(seconds * CdBytesPerSecond);
    }

    /// <summary>Whether the song failed <see cref="MaxAttempts"/> times: it waits for <see cref="SyncNowAsync"/>.</summary>
    private bool GaveUp(string trackId) => _failures.TryGetValue(trackId, out var failure) && failure.Attempts >= MaxAttempts;

    private sealed record Wanted(
        Dictionary<string, Track> Tracks,
        IReadOnlyList<string> Favourites,
        IReadOnlyList<DownloadedPlaylist> Playlists,
        IReadOnlyList<DownloadedAlbum> Albums,
        IReadOnlyList<DownloadedArtist> Artists,
        IReadOnlyDictionary<string, TrackFile> Files,
        bool Full);

    /// <summary>
    /// What the index has of the collections at a sync of the timer (#431): the downloaded songs, and each
    /// playlist, album and artist with its songs at the last sync.
    /// </summary>
    private sealed record Known(
        Dictionary<string, Track> Tracks,
        Dictionary<string, DownloadedPlaylist> Playlists,
        Dictionary<string, DownloadedAlbum> Albums,
        Dictionary<string, DownloadedArtist> Artists)
    {
        /// <summary>The playlist's songs, when it has as many and is as long as at the last sync and all are downloaded.</summary>
        public IReadOnlyList<string>? SongsOf(Playlist playlist) =>
            Playlists.TryGetValue(playlist.Id, out var known)
            && playlist.TrackCount is { } count && count == known.Playlist.TrackCount && count == known.TrackIds.Count
            && playlist.Duration == known.Playlist.Duration
                ? Downloaded(known.TrackIds)
                : null;

        /// <summary>The album's songs, when it is as long as at the last sync and all are downloaded.</summary>
        public IReadOnlyList<string>? SongsOf(Album album) =>
            Albums.TryGetValue(album.Id, out var known) && album.Duration is { } duration && duration == known.Album.Duration
                ? Downloaded(known.TrackIds)
                : null;

        /// <summary>
        /// The artist's songs when all are downloaded. The server tells nothing that shows a new song of an artist:
        /// it comes with the next sync that reads everything.
        /// </summary>
        public IReadOnlyList<string>? SongsOf(Artist artist) =>
            Artists.TryGetValue(artist.Id, out var known) ? Downloaded(known.TrackIds) : null;

        private IReadOnlyList<string>? Downloaded(IReadOnlyList<string> trackIds) =>
            trackIds.Count > 0 && trackIds.All(Tracks.ContainsKey) ? trackIds : null;
    }
}

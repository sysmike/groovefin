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

// The index of the downloaded songs: loading, updating, saving, and adopting files it lost.
public sealed partial class DownloadManager
{
    /// <summary>
    /// Saves the wanted collections, gives the kept songs the server's metadata, and deletes the files nothing
    /// wants any more, also ones the index does not know, unless they are the server's (<see cref="Adopt"/>).
    /// </summary>
    /// <exception cref="IOException">The index could not be read (#428): nothing was deleted or saved.</exception>
    private async Task<DownloadIndex> UpdateIndexAsync(string key, Wanted wanted, DownloadFormat format, CancellationToken cancellationToken)
    {
        await _indexGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var index = await LoadIndexAsync(key, cancellationToken).ConfigureAwait(false);
            var folder = _store.FolderOf(key);

            // Downloads from before #365 may have their audio far in: once, until every file could be read.
            var compacted = index.FlacFilesCompacted;
            if (!compacted)
            {
                compacted = true;
                foreach (var (id, song) in index.Tracks.ToList())
                {
                    compacted &= TryCompact(Path.Join(folder, song.FileName), out var size);
                    if (size is { } newSize)
                    {
                        lock (_indexLock)
                        {
                            index.Tracks[id] = song with { Size = newSize };
                        }
                    }
                }
            }

            var renameFailed = false;
            foreach (var (id, downloaded) in index.Tracks.ToList())
            {
                if (wanted.Tracks.TryGetValue(id, out var track))
                {
                    // A download from before the marks takes the server's: its file is as good as any.
                    var kept = downloaded with { Track = track, FileVersion = downloaded.FileVersion ?? wanted.Files.GetValueOrDefault(id)?.Mark };
                    if (!index.AacFilesChecked && IsMp4Named(kept.FileName, Path.Join(folder, kept.FileName)))
                    {
                        kept = TryRename(folder, kept, ref renameFailed);
                    }

                    lock (_indexLock)
                    {
                        index.Tracks[id] = kept;
                    }
                }
                else
                {
                    TryDelete(Path.Join(folder, downloaded.FileName));
                    lock (_indexLock)
                    {
                        index.Tracks.Remove(id);
                    }
                }
            }

            if (Directory.Exists(folder))
            {
                Adopt(index, wanted, format, folder);

                // A part file of another format, or of a file the server has since replaced, goes too (#427).
                var kept = index.Tracks.Values.Select(t => t.FileName)
                    .Concat(wanted.Tracks.Keys.Select(id => PartName(id, format.For(wanted.Files.GetValueOrDefault(id)), wanted.Files.GetValueOrDefault(id))))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var file in Directory.EnumerateFiles(folder).Where(f => !IsIndexFile(f) && !kept.Contains(Path.GetFileName(f))))
                {
                    TryDelete(file);
                }
            }

            lock (_indexLock)
            {
                index.FavouriteSongs = wanted.Favourites;
                index.Playlists = wanted.Playlists;
                index.Albums = wanted.Albums;
                index.Artists = wanted.Artists;
                index.LastSync = _time.GetUtcNow();
                if (wanted.Full)
                {
                    index.LastFullRead = index.LastSync;
                }

                index.FlacFilesCompacted = compacted;
                index.AacFilesChecked = !renameFailed;
            }

            await _store.SaveAsync(key, index, cancellationToken).ConfigureAwait(false);
            _unsaved = 0;
            _savedAt = _time.GetTimestamp();
            return index;
        }
        finally
        {
            _indexGate.Release();
        }
    }

    /// <summary>
    /// Saves the index when songs were added since the last save: with <paramref name="onlyWhenDue"/> after
    /// <see cref="SaveEverySongs"/> songs or <see cref="SaveInterval"/>, so a long sync does not write the whole
    /// index once per song (#431). Not when the index is no longer the loaded one: its folder may be deleted.
    /// </summary>
    private async Task SaveIndexAsync(string key, DownloadIndex index, bool onlyWhenDue)
    {
        await _indexGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await SaveIndexUnderGateAsync(key, index, onlyWhenDue).ConfigureAwait(false);
        }
        finally
        {
            _indexGate.Release();
        }
    }

    /// <summary><see cref="SaveIndexAsync"/> for a caller that holds <see cref="_indexGate"/>.</summary>
    private async Task SaveIndexUnderGateAsync(string key, DownloadIndex index, bool onlyWhenDue)
    {
        if (_unsaved == 0 || _key != key || !ReferenceEquals(_index, index)
            || (onlyWhenDue && _unsaved < SaveEverySongs && _time.GetElapsedTime(_savedAt) < SaveInterval))
        {
            return;
        }

        await _store.SaveAsync(key, index, CancellationToken.None).ConfigureAwait(false);
        _unsaved = 0;
        _savedAt = _time.GetTimestamp();
    }

    /// <summary>Whether a file in a user's folder is the index, its backup or another copy of it the store keeps.</summary>
    private static bool IsIndexFile(string path) =>
        Path.GetFileName(path).StartsWith(JsonDownloadStore.IndexFileName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Takes the files the index does not know back in (#428): after the index was lost, or when the app ended
    /// before a download got into it. Only an original that is as long as the server's file is certain to be that
    /// file; anything else is deleted and comes again.
    /// </summary>
    private void Adopt(DownloadIndex index, Wanted wanted, DownloadFormat format, string folder)
    {
        if (format.Kind != DownloadFormatKind.Original)
        {
            return;
        }

        foreach (var file in new DirectoryInfo(folder).EnumerateFiles())
        {
            var dot = file.Name.IndexOf('.', StringComparison.Ordinal);
            if (dot <= 0 || IsIndexFile(file.Name) || file.Name.EndsWith(PartExtension, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var id = file.Name[..dot];
            if (index.Tracks.ContainsKey(id)
                || !wanted.Tracks.TryGetValue(id, out var track)
                || !wanted.Files.TryGetValue(id, out var serverFile)
                || format.For(serverFile).Kind != DownloadFormatKind.Original
                || serverFile.Size <= 0
                || file.Length != serverFile.Size)
            {
                continue;
            }

            lock (_indexLock)
            {
                index.Tracks[id] = new DownloadedTrack
                {
                    Track = track,
                    FileName = file.Name,
                    Size = file.Length,
                    Format = format.Key,
                    DownloadedAt = file.LastWriteTimeUtc,
                    FileVersion = serverFile.Mark,
                };
            }

            LogAdopted(id);
        }
    }

    /// <summary>Gets the user's index, loading it when another user's (or none) is loaded. Call under <see cref="_indexGate"/>.</summary>
    private async Task<DownloadIndex> LoadIndexAsync(string key, CancellationToken cancellationToken)
    {
        if (_key != key)
        {
            // Without its drive, an empty index for now: kept, it would delete the files when the drive is back.
            if (!_store.IsAvailable)
            {
                return new DownloadIndex();
            }

            // Named after the server's address by versions before #429.
            if (_client.Connection is { LegacyUserDataKey: { } legacy } connection && connection.UserDataKey == key && legacy != key)
            {
                _store.Rename(legacy, key);
            }

            var index = await _store.LoadAsync(key, cancellationToken).ConfigureAwait(false);
            lock (_indexLock)
            {
                _index = index;
                _key = key;
            }

            _failures.Clear();
        }

        return _index;
    }

    /// <summary>Deletes the user's folder, when there is one (nothing is on). Takes <see cref="_indexGate"/> itself.</summary>
    private async Task RemoveFolderAsync(string key, CancellationToken cancellationToken)
    {
        await _indexGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Directory.Exists(_store.FolderOf(key)))
            {
                _store.DeleteAll(key);
                LogRemovedAll();
            }

            Reset(key);
        }
        finally
        {
            _indexGate.Release();
        }
    }

    /// <summary>Makes the loaded index the user's empty one. Call under <see cref="_indexGate"/>.</summary>
    private void Reset(string key)
    {
        lock (_indexLock)
        {
            _key = key;
            _index = new DownloadIndex();
        }

        _failures.Clear();
    }
}

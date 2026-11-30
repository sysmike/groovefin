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

// The covers of the downloaded albums, playlists and artists, kept for offline (#335).
public sealed partial class DownloadManager
{
    /// <summary>
    /// Downloads the covers the downloaded songs, albums, artists and playlists need and deletes the others (#335).
    /// A cover that fails is left for the next sync; an unreachable server stops them.
    /// </summary>
    private async Task KeepCoversAsync(string key, DownloadIndex index, CancellationToken cancellationToken)
    {
        if (_images is null)
        {
            return;
        }

        Dictionary<string, string> wanted;
        lock (_indexLock)
        {
            wanted = WantedCovers(index);
        }

        var folder = _store.CoversOf(key);
        var names = wanted.Select(c => CoverName(c.Key, c.Value)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var have = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(folder))
        {
            foreach (var file in Directory.EnumerateFiles(folder))
            {
                if (names.Contains(Path.GetFileName(file)))
                {
                    have.Add(Path.GetFileName(file));
                }
                else
                {
                    TryDelete(file);
                }
            }
        }

        foreach (var (itemId, tag) in wanted.Where(c => !have.Contains(CoverName(c.Key, c.Value))))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = Path.Join(folder, CoverName(itemId, tag));
            try
            {
                Directory.CreateDirectory(folder);
                var temp = path + PartExtension;
                await using (var image = await _images.OpenAsync(new ImageRequest(itemId, ImageKind.Primary, tag, CoverWidth), cancellationToken).ConfigureAwait(false))
                await using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    await image.CopyToAsync(file, cancellationToken).ConfigureAwait(false);
                }

                File.Move(temp, path, overwrite: true);
            }
            catch (JellyfinException ex) when (ex.StatusCode is null)
            {
                LogCoverFailed(ex, itemId);
                return;
            }
            catch (Exception ex) when (ex is JellyfinException or IOException or UnauthorizedAccessException)
            {
                LogCoverFailed(ex, itemId);
            }
        }
    }

    /// <summary>The covers by item ID with their image tags: of each downloaded song's album, and of the collections.</summary>
    private static Dictionary<string, string> WantedCovers(DownloadIndex index)
    {
        var covers = new Dictionary<string, string>(StringComparer.Ordinal);
        void Add(string? itemId, string? tag)
        {
            // Both become a file name: Jellyfin's are hexadecimal.
            if (itemId is not null && tag is not null && itemId.All(char.IsAsciiLetterOrDigit) && tag.All(char.IsAsciiLetterOrDigit))
            {
                covers.TryAdd(itemId, tag);
            }
        }

        foreach (var downloaded in index.Tracks.Values)
        {
            Add(downloaded.Track.AlbumId, downloaded.Track.AlbumImageTag);
        }

        foreach (var album in index.Albums)
        {
            Add(album.Album.Id, album.Album.PrimaryImageTag);
        }

        foreach (var artist in index.Artists)
        {
            Add(artist.Artist.Id, artist.Artist.PrimaryImageTag);
        }

        foreach (var playlist in index.Playlists)
        {
            Add(playlist.Playlist.Id, playlist.Playlist.PrimaryImageTag);
        }

        return covers;
    }

    private static string CoverName(string itemId, string tag) => $"{itemId}_{tag}{CoverExtension}";
}

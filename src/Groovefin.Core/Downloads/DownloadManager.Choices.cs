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

// Choices made on the pages and the Downloads page (#387): download one item, remove one, restore it, retry it.
public sealed partial class DownloadManager
{
    public bool IsChosen(DownloadItemKind kind, string id) =>
        _client.Connection?.UserDataKey is { } key
        && (_settings.Current.Downloads.Chosen.GetValueOrDefault(key) ?? []).Any(c => c.Kind == kind && c.Id == id);

    public void SetChosen(DownloadItemKind kind, string id, string name, bool chosen)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (_client.Connection?.UserDataKey is not { } key || IsChosen(kind, id) == chosen)
        {
            return;
        }

        _settings.Update(s => s with
        {
            Downloads = s.Downloads with
            {
                Chosen = WithList(s.Downloads.Chosen, key, list => chosen
                    ? [.. list, new DownloadChoice(kind, id, name)]
                    : [.. list.Where(c => (c.Kind, c.Id) != (kind, id))]),

                // Chosen again after it was removed on the Downloads page: it downloads.
                Removed = chosen
                    ? WithList(s.Downloads.Removed, key, list => [.. list.Where(r => (r.Kind, r.Id) != (kind, id))])
                    : s.Downloads.Removed,
            },
        });
        _messenger.Send(new DownloadChoiceChangedMessage(kind, id, chosen));
    }

    /// <summary>
    /// Removes one download (#388): the favourite songs turn their switch off; a chosen playlist, album or artist is
    /// no longer chosen (#387), and one its collection switch downloads is kept from downloading. The next sync,
    /// shortly after, deletes the files nothing else wants.
    /// </summary>
    public void Remove(DownloadItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Kind == DownloadItemKind.FavouriteSongs)
        {
            _settings.Update(s => s with { Downloads = s.Downloads with { FavouriteSongs = false } });
            return;
        }

        if (_client.Connection?.UserDataKey is not { } key)
        {
            return;
        }

        SetChosen(item.Kind, item.Id, item.Name, chosen: false);
        var downloads = _settings.Current.Downloads;
        var bySwitch = item.Kind switch
        {
            DownloadItemKind.Playlist => downloads.Playlists,
            DownloadItemKind.Album => downloads.FavouriteAlbums,
            DownloadItemKind.Artist => downloads.FavouriteArtists,
            _ => false,
        };
        if (bySwitch)
        {
            var exclusion = new DownloadExclusion(item.Kind, item.Id, item.Name);
            _settings.Update(s => s with { Downloads = s.Downloads with { Removed = WithList(s.Downloads.Removed, key, list => [.. list.Where(r => r != exclusion), exclusion]) } });
        }
    }

    /// <summary>Downloads a removed playlist, album or artist again, while its collection is on.</summary>
    public void Restore(DownloadExclusion removed)
    {
        ArgumentNullException.ThrowIfNull(removed);
        if (_client.Connection?.UserDataKey is not { } key)
        {
            return;
        }

        _settings.Update(s => s with
        {
            Downloads = s.Downloads with { Removed = WithList(s.Downloads.Removed, key, list => [.. list.Where(r => (r.Kind, r.Id) != (removed.Kind, removed.Id))]) },
        });
    }

    /// <summary>Tries the failed songs of one download again (#388), at once, also those given up on.</summary>
    public Task RetryAsync(DownloadItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        foreach (var id in item.TrackIds)
        {
            _failures.TryRemove(id, out _);
        }

        Publish(_client.Connection?.UserDataKey, _stopped);
        return SyncAsync();
    }

    /// <summary>The list of one server and user changed; an empty one goes.</summary>
    private static IReadOnlyDictionary<string, IReadOnlyList<T>> WithList<T>(
        IReadOnlyDictionary<string, IReadOnlyList<T>> all, string key, Func<IReadOnlyList<T>, IReadOnlyList<T>> change)
    {
        var copy = all.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        var list = change(copy.GetValueOrDefault(key) ?? []);
        if (list.Count == 0)
        {
            copy.Remove(key);
        }
        else
        {
            copy[key] = list;
        }

        return copy;
    }

    /// <summary>
    /// Gives what the signed-in user chose and removed one by one to their key of today (#429): versions before
    /// kept both under a key that named the server by its address.
    /// </summary>
    private void MoveLegacyChoices()
    {
        if (_client.Connection is not { LegacyUserDataKey: { } legacy } connection || legacy == connection.UserDataKey)
        {
            return;
        }

        var key = connection.UserDataKey;
        static IReadOnlyDictionary<string, T> Moved<T>(IReadOnlyDictionary<string, T> items, string from, string to)
        {
            if (!items.TryGetValue(from, out var item))
            {
                return items;
            }

            var moved = items.Where(i => i.Key != from).ToDictionary(i => i.Key, i => i.Value, StringComparer.Ordinal);
            moved.TryAdd(to, item);
            return moved;
        }

        var downloads = _settings.Current.Downloads;
        if (downloads.Chosen.ContainsKey(legacy) || downloads.Removed.ContainsKey(legacy))
        {
            _settings.Update(s => s with
            {
                Downloads = s.Downloads with
                {
                    Chosen = Moved(s.Downloads.Chosen, legacy, key),
                    Removed = Moved(s.Downloads.Removed, legacy, key),
                },
            });
        }
    }
}

using Groovefin.Core.Api;
using Groovefin.Core.Models;
using Groovefin.Jellyfin.Mapping;
using Jellyfin.Sdk.Generated.Models;

namespace Groovefin.Jellyfin;

/// <summary><see cref="ILibraryService"/> for the active Jellyfin connection.</summary>
internal sealed partial class LibraryService(JellyfinClient client) : ILibraryService
{
    // In a field: the parts of the class in other files see it.
    private readonly JellyfinClient _client = client;

    /// <summary>Tracks per request of <see cref="GetTrackFilesAsync"/>.</summary>
    internal const int TrackFilePageSize = 100;

    /// <summary>Played songs per request when ordering albums by their songs' plays (#369).</summary>
    internal const int PlayedSongPageSize = 500;

    /// <summary>The most played songs looked at; albums played only before them count as not played.</summary>
    internal const int MaxPlayedSongs = 5000;

    /// <summary>The last order of <see cref="GetAlbumsByPlaysAsync"/>, for the pages after its first.</summary>
    private PlayOrder? _albumOrder;

    /// <summary>The last order of <see cref="GetArtistsByPlaysAsync"/>, for the pages after its first.</summary>
    private PlayOrder? _artistOrder;

    /// <summary>
    /// Puts <paramref name="played"/> (all in <paramref name="matching"/>, most recently or most often played
    /// first) before the rest of <paramref name="matching"/> (by name), or for ascending order the rest first
    /// and the played ones reversed. <paramref name="playedOnly"/> leaves the rest out.
    /// </summary>
    private static List<string> Ranked(IReadOnlyList<string> matching, IReadOnlyList<string> played, bool descending, bool playedOnly)
    {
        var wasPlayed = played.ToHashSet(StringComparer.Ordinal);
        List<string> unplayed = playedOnly ? [] : [.. matching.Where(id => !wasPlayed.Contains(id))];
        return descending ? [.. played, .. unplayed] : [.. unplayed, .. played.Reverse()];
    }

    /// <summary>
    /// Gets the played albums or artists of <paramref name="matching"/> (by name), most played first: by the
    /// sum of their songs' plays, ties by name.
    /// </summary>
    internal static List<string> MostPlayed(IReadOnlyList<string> matching, IReadOnlyDictionary<string, int> plays) =>
        [.. matching.Where(plays.ContainsKey).OrderByDescending(id => plays[id])];

    /// <summary>
    /// Gets what the played songs are <paramref name="credited"/> to (their album, or their artists), most
    /// recently played first, or for <paramref name="byCount"/> in the order of their most played song, with
    /// the sum of each one's song plays. Reads at most <see cref="MaxPlayedSongs"/> songs, so the least played
    /// or longest ago drop out. Stops once it has <paramref name="wanted"/> of them; <c>Complete</c> tells
    /// whether every played song was looked at. With <paramref name="playedBefore"/>, only what was last played
    /// before it counts: the songs are then read newest first in either order, so the first song seen of each is
    /// its last play.
    /// </summary>
    private async Task<(List<string> Ids, Dictionary<string, int> Plays, bool Complete)> PlayedSongsAsync(
        bool byCount, int wanted, Func<BaseItemDto, IEnumerable<Guid?>> credited, CancellationToken cancellationToken, DateTimeOffset? playedBefore = null)
    {
        var (api, connection) = _client.Active;
        var userId = Guid.Parse(connection.UserId);
        var ids = new List<string>();
        var plays = new Dictionary<string, int>(StringComparer.Ordinal);
        var excluded = new HashSet<string>(StringComparer.Ordinal);
        var byDate = !byCount || playedBefore is not null;
        for (var start = 0; start < MaxPlayedSongs; start += PlayedSongPageSize)
        {
            var result = await JellyfinCall.RunAsync(
                () => api.Items.GetAsync(
                    request =>
                    {
                        var p = request.QueryParameters;
                        p.UserId = userId;
                        p.ParentId = LibraryFolder(connection);
                        p.IncludeItemTypes = [BaseItemKind.Audio];
                        p.Recursive = true;
                        p.StartIndex = start;
                        p.Limit = PlayedSongPageSize;
                        p.SortBy = [byDate ? ItemSortBy.DatePlayed : ItemSortBy.PlayCount];
                        p.SortOrder = [SortOrder.Descending];
                        p.Filters = [ItemFilter.IsPlayed];

                        // Only the albums or artists are read, for the counts the songs' plays, and for a time
                        // their last play.
                        p.EnableImages = false;
                        p.EnableUserData = byCount || playedBefore is not null;
                        p.EnableTotalRecordCount = false;
                    },
                    cancellationToken),
                "Loading played songs").ConfigureAwait(false);

            var songs = result.Items ?? [];
            foreach (var (id, count, lastPlayed) in songs.SelectMany(song => credited(song)
                .Select(ItemMapper.FormatId)
                .OfType<string>()
                .Distinct(StringComparer.Ordinal)
                .Select(credit => (Id: credit, Count: song.UserData?.PlayCount ?? 0, LastPlayed: song.UserData?.LastPlayedDate))))
            {
                // Its first song is its last play: played since, it does not count, nor do its older songs.
                if (excluded.Contains(id))
                {
                    continue;
                }

                if (playedBefore is { } before && !plays.ContainsKey(id) && !(lastPlayed < before))
                {
                    excluded.Add(id);
                    continue;
                }

                if (plays.TryAdd(id, count))
                {
                    ids.Add(id);
                }
                else
                {
                    plays[id] += count;
                }
            }

            if (songs.Count < PlayedSongPageSize)
            {
                return (ids, plays, true);
            }

            if (ids.Count >= wanted)
            {
                return (ids, plays, false);
            }
        }

        return (ids, plays, false);
    }

    public async Task SetFavouriteAsync(string itemId, bool isFavourite, CancellationToken cancellationToken = default)
    {
        var id = ParseId(itemId);
        var (api, connection) = _client.Active;
        var userId = Guid.Parse(connection.UserId);
        var item = api.UserFavoriteItems[id];

        await JellyfinCall.RunAsync(
            () => isFavourite
                ? item.PostAsync(request => request.QueryParameters.UserId = userId, cancellationToken)
                : item.DeleteAsync(request => request.QueryParameters.UserId = userId, cancellationToken),
            isFavourite ? "Adding favourite" : "Removing favourite").ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<MusicLibrary>> GetMusicLibrariesAsync(CancellationToken cancellationToken = default)
    {
        var (api, connection) = _client.Active;
        var userId = Guid.Parse(connection.UserId);

        var result = await JellyfinCall.RunAsync(
            () => api.UserViews.GetAsync(request => request.QueryParameters.UserId = userId, cancellationToken),
            "Loading libraries").ConfigureAwait(false);

        return (result.Items ?? [])
            .Where(view => view.CollectionType == BaseItemDto_CollectionType.Music && view.Id is not null)
            .Select(view => new MusicLibrary(ItemMapper.FormatId(view.Id)!, view.Name ?? string.Empty))
            .ToList();
    }

    /// <summary>The selected music library as parent folder of browse queries; <see langword="null"/> browses all.</summary>
    private static Guid? LibraryFolder(ServerConnection connection) =>
        connection.LibraryId is { } id ? ParseId(id) : null;

    private static Guid ParseId(string id) =>
        Guid.TryParse(id, out var guid) ? guid : throw new ArgumentException($"'{id}' is not a Jellyfin item ID.", nameof(id));

    /// <summary>
    /// Jellyfin filters by a list of years; an open-ended range is limited to 1900 … next year.
    /// </summary>
    internal static int?[]? Years(AlbumQuery query) => Years(query.MinYear, query.MaxYear);

    /// <summary>The years from <paramref name="minYear"/> to <paramref name="maxYear"/>, or <see langword="null"/> for any year.</summary>
    internal static int?[]? Years(int? minYear, int? maxYear)
    {
        if (minYear is null && maxYear is null)
        {
            return null;
        }

        var first = minYear ?? 1900;
        var last = maxYear ?? DateTime.UtcNow.Year + 1;
        return Enumerable.Range(first, last - first + 1).Select(y => (int?)y).ToArray();
    }

    /// <summary>Albums or artists in the order of their songs' plays, for the query <c>Key</c> names.</summary>
    private sealed record PlayOrder(string Key, List<string> Ids, bool Complete);

    /// <summary>
    /// Asks the server for artists or album artists. <paramref name="idsOnly"/> asks for every matching one at
    /// once, without images or user data: only their IDs are read.
    /// </summary>
    private Task<BaseItemDtoQueryResult> QueryArtistsAsync(ArtistQuery query, bool idsOnly, CancellationToken cancellationToken)
    {
        var (api, connection) = _client.Active;
        var userId = Guid.Parse(connection.UserId);
        var order = query.Descending ? SortOrder.Descending : SortOrder.Ascending;

        var sortBy = ArtistSortFields(query.SortBy);
        bool? favourites = query.FavouritesOnly ? true : null;
        int? startIndex = idsOnly ? null : query.StartIndex;
        int? limit = idsOnly ? null : query.Limit;

        // /Artists/AlbumArtists and /Artists take the same parameters, in two generated types.
        // TODO(#95): the server marks both obsolete ("Use GetPersons"), but /Persons cannot sort or
        // tell album artists apart yet, and the official web client still uses these endpoints.
#pragma warning disable CS0618
        return JellyfinCall.RunAsync(
            () => query.AlbumArtistsOnly
                ? api.Artists.AlbumArtists.GetAsync(
                    request =>
                    {
                        var p = request.QueryParameters;
                        p.UserId = userId;
                        p.ParentId = LibraryFolder(connection);
                        p.StartIndex = startIndex;
                        p.Limit = limit;
                        p.SortBy = sortBy;
                        p.SortOrder = [order];
                        p.IsFavorite = favourites;
                        p.NameLessThan = query.NameLessThan;
                        p.EnableUserData = !idsOnly;
                        p.EnableTotalRecordCount = !idsOnly;
                        p.EnableImages = !idsOnly;
                        p.ImageTypeLimit = 1;
                        p.EnableImageTypes = [ImageType.Primary];
                    },
                    cancellationToken)
                : api.Artists.GetAsync(
                    request =>
                    {
                        var p = request.QueryParameters;
                        p.UserId = userId;
                        p.ParentId = LibraryFolder(connection);
                        p.StartIndex = startIndex;
                        p.Limit = limit;
                        p.SortBy = sortBy;
                        p.SortOrder = [order];
                        p.IsFavorite = favourites;
                        p.NameLessThan = query.NameLessThan;
                        p.EnableUserData = !idsOnly;
                        p.EnableTotalRecordCount = !idsOnly;
                        p.EnableImages = !idsOnly;
                        p.ImageTypeLimit = 1;
                        p.EnableImageTypes = [ImageType.Primary];
                    },
                    cancellationToken),
            "Loading artists");
#pragma warning restore CS0618
    }
}

using Groovefin.Core.Api;
using Groovefin.Core.Models;
using Groovefin.Jellyfin.Mapping;
using Jellyfin.Sdk.Generated.Models;

namespace Groovefin.Jellyfin;

// Artists: the Artists page's query, by plays and by ID, one artist, its songs and similar artists.
internal sealed partial class LibraryService
{
    public async Task<PagedResult<Artist>> GetArtistsAsync(ArtistQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfNegative(query.StartIndex);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(query.Limit);

        if (query.SortBy == ArtistSortField.PlayCount)
        {
            return await GetArtistsByPlaysAsync(query, cancellationToken).ConfigureAwait(false);
        }

        var result = await QueryArtistsAsync(query, idsOnly: false, cancellationToken).ConfigureAwait(false);
        var items = (result.Items ?? []).Select(ItemMapper.ToArtist).ToList();
        return new PagedResult<Artist>(items, result.TotalRecordCount ?? items.Count, result.StartIndex ?? query.StartIndex);
    }

    /// <summary>
    /// Artists by how often their songs were played (#374). Jellyfin counts plays on songs: an artist's own
    /// count stays 0. A song counts for its album artists, or when every artist is listed, for its track
    /// artists. The order is worked out for the first page and kept for the next ones.
    /// </summary>
    private async Task<PagedResult<Artist>> GetArtistsByPlaysAsync(ArtistQuery query, CancellationToken cancellationToken)
    {
        var key = string.Join('|', _client.Active.Connection.UserId, _client.Active.Connection.LibraryId, query.AlbumArtistsOnly, query.Descending, query.FavouritesOnly);
        if (query.StartIndex == 0 || _artistOrder is not { } order || order.Key != key)
        {
            var (_, plays, _) = await PlayedSongsAsync(
                byCount: true,
                int.MaxValue,
                song => (query.AlbumArtistsOnly ? song.AlbumArtists : song.ArtistItems)?.Select(artist => artist.Id) ?? [],
                cancellationToken).ConfigureAwait(false);
            var matching = await QueryArtistsAsync(query with { SortBy = ArtistSortField.Name, Descending = false }, idsOnly: true, cancellationToken).ConfigureAwait(false);
            var ids = (matching.Items ?? []).Select(item => ItemMapper.FormatId(item.Id)).OfType<string>().ToList();
            order = new PlayOrder(key, Ranked(ids, MostPlayed(ids, plays), query.Descending, playedOnly: false), Complete: true);
            _artistOrder = order;
        }

        var pageIds = order.Ids.Skip(query.StartIndex).Take(query.Limit).ToList();
        List<Artist> artists = pageIds.Count == 0 ? [] : await QueryArtistsByIdAsync(pageIds, cancellationToken).ConfigureAwait(false);
        var byId = artists.DistinctBy(a => a.Id).ToDictionary(a => a.Id, StringComparer.Ordinal);
        return new PagedResult<Artist>([.. pageIds.Where(byId.ContainsKey).Select(id => byId[id])], order.Ids.Count, query.StartIndex);
    }

    public async Task<IReadOnlyList<Artist>> GetArtistsByIdAsync(IReadOnlyList<string> artistIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artistIds);
        return artistIds.Count == 0 ? [] : await QueryArtistsByIdAsync(artistIds, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Gets artists by ID, in no particular order.</summary>
    private async Task<List<Artist>> QueryArtistsByIdAsync(IReadOnlyList<string> artistIds, CancellationToken cancellationToken)
    {
        var (api, connection) = _client.Active;
        var userId = Guid.Parse(connection.UserId);
        var result = await JellyfinCall.RunAsync(
            () => api.Items.GetAsync(
                request =>
                {
                    var p = request.QueryParameters;
                    p.UserId = userId;
                    p.Ids = artistIds.Select(id => (Guid?)ParseId(id)).ToArray();
                    p.EnableUserData = true;
                    p.EnableTotalRecordCount = false;
                    p.ImageTypeLimit = 1;
                    p.EnableImageTypes = [ImageType.Primary];
                },
                cancellationToken),
            "Loading artists").ConfigureAwait(false);
        return [.. (result.Items ?? []).Select(ItemMapper.ToArtist)];
    }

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

    public async Task<Artist> GetArtistAsync(string artistId, CancellationToken cancellationToken = default)
    {
        var id = ParseId(artistId);
        var (api, connection) = _client.Active;
        var userId = Guid.Parse(connection.UserId);

        var dto = await JellyfinCall.RunAsync(
            () => api.Items[id].GetAsync(request => request.QueryParameters.UserId = userId, cancellationToken),
            "Loading artist").ConfigureAwait(false);
        return ItemMapper.ToArtist(dto);
    }

    public async Task<IReadOnlyList<Track>> GetArtistTopTracksAsync(string artistId, int limit, CancellationToken cancellationToken = default)
    {
        var id = ParseId(artistId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        var (api, connection) = _client.Active;
        var userId = Guid.Parse(connection.UserId);

        var result = await JellyfinCall.RunAsync(
            () => api.Items.GetAsync(
                request =>
                {
                    var p = request.QueryParameters;
                    p.UserId = userId;
                    p.ParentId = LibraryFolder(connection);
                    p.ArtistIds = [id];
                    p.IncludeItemTypes = [BaseItemKind.Audio];
                    p.Recursive = true;
                    p.SortBy = [ItemSortBy.PlayCount, ItemSortBy.SortName];
                    p.SortOrder = [SortOrder.Descending];
                    p.Limit = limit;
                    p.EnableUserData = true;
                    // Primary only: the track DTO then carries AlbumPrimaryImageTag for the now playing cover.
                    p.ImageTypeLimit = 1;
                    p.EnableImageTypes = [ImageType.Primary];
                    p.EnableTotalRecordCount = false;
                },
                cancellationToken),
            "Loading top tracks").ConfigureAwait(false);

        return (result.Items ?? []).Select(ItemMapper.ToTrack).ToList();
    }

    public async Task<IReadOnlyList<Track>> GetArtistTracksAsync(string artistId, CancellationToken cancellationToken = default)
    {
        var id = ParseId(artistId);
        var (api, connection) = _client.Active;
        var userId = Guid.Parse(connection.UserId);

        var result = await JellyfinCall.RunAsync(
            () => api.Items.GetAsync(
                request =>
                {
                    var p = request.QueryParameters;
                    p.UserId = userId;
                    p.ParentId = LibraryFolder(connection);
                    p.ArtistIds = [id];
                    p.IncludeItemTypes = [BaseItemKind.Audio];
                    p.Recursive = true;
                    p.SortBy = [ItemSortBy.ProductionYear, ItemSortBy.Album, ItemSortBy.ParentIndexNumber, ItemSortBy.IndexNumber];
                    p.SortOrder = [SortOrder.Descending, SortOrder.Ascending, SortOrder.Ascending, SortOrder.Ascending];
                    p.EnableUserData = true;
                    // Primary only: the track DTO then carries AlbumPrimaryImageTag for the now playing cover.
                    p.ImageTypeLimit = 1;
                    p.EnableImageTypes = [ImageType.Primary];
                    p.Fields = ItemMapper.DownloadedSongFields();
                    p.EnableTotalRecordCount = false;
                },
                cancellationToken),
            "Loading artist tracks").ConfigureAwait(false);

        return (result.Items ?? []).Select(ItemMapper.ToTrack).ToList();
    }

    public async Task<IReadOnlyList<Artist>> GetSimilarArtistsAsync(string artistId, int limit, CancellationToken cancellationToken = default)
    {
        var id = ParseId(artistId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        var (api, connection) = _client.Active;
        var userId = Guid.Parse(connection.UserId);

        var result = await JellyfinCall.RunAsync(
            () => api.Items[id].Similar.GetAsync(
                request =>
                {
                    request.QueryParameters.UserId = userId;
                    request.QueryParameters.Limit = limit;
                },
                cancellationToken),
            "Loading similar artists").ConfigureAwait(false);

        return (result.Items ?? []).Select(ItemMapper.ToArtist).ToList();
    }

    private static ItemSortBy[] ArtistSortFields(ArtistSortField sortBy) => sortBy switch
    {
        ArtistSortField.Name => [ItemSortBy.SortName],
        ArtistSortField.DateAdded => [ItemSortBy.DateCreated, ItemSortBy.SortName],
        // Ordered by the songs' plays in GetArtistsByPlaysAsync, not by the server (#374).
        ArtistSortField.PlayCount => [ItemSortBy.SortName],
        ArtistSortField.Random => [ItemSortBy.Random],
        _ => throw new ArgumentOutOfRangeException(nameof(sortBy), sortBy, null),
    };
}

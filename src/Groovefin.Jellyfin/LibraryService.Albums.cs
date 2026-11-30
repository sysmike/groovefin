using Groovefin.Core.Api;
using Groovefin.Core.Models;
using Groovefin.Jellyfin.Mapping;
using Jellyfin.Sdk.Generated.Models;

namespace Groovefin.Jellyfin;

// Albums: the Albums page's query, by when or how often their songs were played (#369, #372), one album and its songs.
internal sealed partial class LibraryService
{
    public async Task<PagedResult<Album>> GetAlbumsAsync(AlbumQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfNegative(query.StartIndex);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(query.Limit);
        if (query.MinYear > query.MaxYear)
        {
            throw new ArgumentException("MinYear must not be after MaxYear.", nameof(query));
        }

        if (query.SortBy is AlbumSortField.DatePlayed or AlbumSortField.PlayCount || query.PlayedOnly || query.PlayedBefore is not null)
        {
            // Last played before a time: played, then.
            return await GetAlbumsByPlaysAsync(query.PlayedBefore is null ? query : query with { PlayedOnly = true }, cancellationToken).ConfigureAwait(false);
        }

        var result = await QueryAlbumsAsync(query, idsOnly: false, cancellationToken).ConfigureAwait(false);
        var items = (result.Items ?? []).Select(ItemMapper.ToAlbum).ToList();
        return new PagedResult<Album>(items, result.TotalRecordCount ?? items.Count, result.StartIndex ?? query.StartIndex);
    }

    /// <summary>
    /// Albums by when one of their songs was last played (#369) or by how often their songs were played (#372),
    /// or only albums with a played song, or only those last played before a time (#394). Jellyfin keeps play
    /// dates and counts on songs: an album's own stay empty, and it counts as played only once every song was.
    /// The order is worked out for the first page and kept for the next ones.
    /// </summary>
    private async Task<PagedResult<Album>> GetAlbumsByPlaysAsync(AlbumQuery query, CancellationToken cancellationToken)
    {
        var key = OrderKey(query);
        if (query.StartIndex == 0 || _albumOrder is not { } order || order.Key != key)
        {
            // Newest played albums without filters (the start page): enough songs for this page will do.
            var quick = query is { SortBy: AlbumSortField.DatePlayed, Descending: true, PlayedOnly: true } && !HasFilters(query);
            var byCount = query.SortBy == AlbumSortField.PlayCount;
            var (played, plays, complete) = await PlayedSongsAsync(
                byCount, quick ? query.StartIndex + query.Limit : int.MaxValue, song => [song.AlbumId], cancellationToken, query.PlayedBefore).ConfigureAwait(false);
            if (quick)
            {
                order = new PlayOrder(key, played, complete);
            }
            else
            {
                var matching = await QueryAlbumsAsync(
                    query with { SortBy = query.SortBy is AlbumSortField.DatePlayed or AlbumSortField.PlayCount ? AlbumSortField.Name : query.SortBy },
                    idsOnly: true,
                    cancellationToken).ConfigureAwait(false);
                var ids = (matching.Items ?? []).Select(item => ItemMapper.FormatId(item.Id)).OfType<string>().ToList();
                order = new PlayOrder(key, Order(ids, byCount ? MostPlayed(ids, plays) : played, query), Complete: true);
            }

            _albumOrder = order;
        }

        var pageIds = order.Ids.Skip(query.StartIndex).Take(query.Limit).ToList();
        IReadOnlyList<Album> albums = pageIds.Count == 0
            ? []
            : (await GetAlbumsAsync(new AlbumQuery { Ids = pageIds, Limit = pageIds.Count }, cancellationToken).ConfigureAwait(false)).Items;
        var byId = albums.DistinctBy(a => a.Id).ToDictionary(a => a.Id, StringComparer.Ordinal);
        var items = pageIds.Where(byId.ContainsKey).Select(id => byId[id]).ToList();

        // Until every played song was looked at, more albums may follow.
        var total = order.Complete ? order.Ids.Count : Math.Max(order.Ids.Count, query.StartIndex + query.Limit + 1);
        return new PagedResult<Album>(items, total, query.StartIndex);
    }

    /// <summary>
    /// Puts the albums that match the query (<paramref name="matching"/>, by name or in the query's own order)
    /// in the order <paramref name="query"/> asks for, by <paramref name="played"/>: their IDs, most recently
    /// or most often played first. By last play or play count, from the top, the played albums come first and
    /// the others follow by name; from the bottom is the reverse. Played only keeps the played ones.
    /// </summary>
    internal static List<string> Order(IReadOnlyList<string> matching, IReadOnlyList<string> played, AlbumQuery query)
    {
        var matches = matching.ToHashSet(StringComparer.Ordinal);
        var playedMatching = played.Where(matches.Contains).Distinct(StringComparer.Ordinal).ToList();
        if (query.SortBy is not (AlbumSortField.DatePlayed or AlbumSortField.PlayCount))
        {
            var wasPlayed = playedMatching.ToHashSet(StringComparer.Ordinal);
            return [.. matching.Where(wasPlayed.Contains)];
        }

        return Ranked(matching, playedMatching, query.Descending, query.PlayedOnly);
    }

    /// <summary>
    /// Asks the server for albums. <paramref name="idsOnly"/> asks for every matching album at once, without
    /// images or user data: only their IDs are read.
    /// </summary>
    private Task<BaseItemDtoQueryResult> QueryAlbumsAsync(AlbumQuery query, bool idsOnly, CancellationToken cancellationToken)
    {
        var (api, connection) = _client.Active;
        var userId = Guid.Parse(connection.UserId);
        var order = query.Descending ? SortOrder.Descending : SortOrder.Ascending;

        return JellyfinCall.RunAsync(
            () => api.Items.GetAsync(
                request =>
                {
                    var p = request.QueryParameters;
                    p.UserId = userId;
                    p.ParentId = LibraryFolder(connection);
                    p.IncludeItemTypes = [BaseItemKind.MusicAlbum];
                    p.Recursive = true;
                    p.SortBy = SortFields(query.SortBy);
                    p.SortOrder = [order];
                    if (idsOnly)
                    {
                        p.EnableImages = false;
                        p.EnableUserData = false;
                        p.EnableTotalRecordCount = false;
                    }
                    else
                    {
                        p.StartIndex = query.StartIndex;
                        p.Limit = query.Limit;
                        p.EnableUserData = true;
                        p.EnableTotalRecordCount = true;
                        p.ImageTypeLimit = 1;
                        p.EnableImageTypes = [ImageType.Primary];
                        p.Fields = [ItemFields.DateCreated];
                    }

                    if (query.GenreIds.Count > 0)
                    {
                        p.GenreIds = query.GenreIds.Select(id => (Guid?)Guid.Parse(id)).ToArray();
                    }

                    // Where a letter starts (#390).
                    p.NameLessThan = query.NameLessThan;

                    if (query.Ids.Count > 0)
                    {
                        p.Ids = query.Ids.Select(id => (Guid?)ParseId(id)).ToArray();
                    }

                    if (Years(query) is { } years)
                    {
                        p.Years = years;
                    }

                    if (Filters(query) is { Length: > 0 } filters)
                    {
                        p.Filters = filters;
                    }

                    if (query.AlbumArtistId is { } albumArtistId)
                    {
                        p.AlbumArtistIds = [ParseId(albumArtistId)];
                    }

                    if (query.ContributingArtistId is { } contributingArtistId)
                    {
                        p.ContributingArtistIds = [ParseId(contributingArtistId)];
                    }
                },
                cancellationToken),
            "Loading albums");
    }

    private static bool HasFilters(AlbumQuery query) =>
        query.GenreIds.Count > 0 || query.Ids.Count > 0 || query.MinYear is not null || query.MaxYear is not null
        || query.FavouritesOnly || query.AlbumArtistId is not null || query.ContributingArtistId is not null;

    /// <summary>What the order of <see cref="GetAlbumsByPlaysAsync"/> depends on: everything but the page.</summary>
    private string OrderKey(AlbumQuery query)
    {
        var connection = _client.Active.Connection;
        return string.Join(
            '|',
            connection.UserId,
            connection.LibraryId,
            query.SortBy,
            query.Descending,
            query.PlayedOnly,
            string.Join(',', query.GenreIds),
            string.Join(',', query.Ids),
            query.MinYear,
            query.MaxYear,
            query.FavouritesOnly,
            query.AlbumArtistId,
            query.ContributingArtistId,
            query.PlayedBefore?.ToUnixTimeSeconds());
    }

    public async Task<Album> GetAlbumAsync(string albumId, CancellationToken cancellationToken = default)
    {
        var id = ParseId(albumId);
        var (api, connection) = _client.Active;
        var userId = Guid.Parse(connection.UserId);

        var dto = await JellyfinCall.RunAsync(
            () => api.Items[id].GetAsync(request => request.QueryParameters.UserId = userId, cancellationToken),
            "Loading album").ConfigureAwait(false);
        return ItemMapper.ToAlbum(dto);
    }

    public async Task<IReadOnlyList<Track>> GetAlbumTracksAsync(string albumId, CancellationToken cancellationToken = default)
    {
        var id = ParseId(albumId);
        var (api, connection) = _client.Active;
        var userId = Guid.Parse(connection.UserId);

        var result = await JellyfinCall.RunAsync(
            () => api.Items.GetAsync(
                request =>
                {
                    var p = request.QueryParameters;
                    p.UserId = userId;
                    p.ParentId = id;
                    p.IncludeItemTypes = [BaseItemKind.Audio];
                    p.Recursive = true;
                    p.SortBy = [ItemSortBy.ParentIndexNumber, ItemSortBy.IndexNumber, ItemSortBy.SortName];
                    p.EnableUserData = true;
                    // Primary only: the track DTO then carries AlbumPrimaryImageTag for the now playing cover.
                    p.ImageTypeLimit = 1;
                    p.EnableImageTypes = [ImageType.Primary];
                    p.Fields = ItemMapper.DownloadedSongFields();
                    p.EnableTotalRecordCount = false;
                },
                cancellationToken),
            "Loading tracks").ConfigureAwait(false);

        return (result.Items ?? []).Select(ItemMapper.ToTrack).ToList();
    }

    private static ItemFilter[] Filters(AlbumQuery query)
    {
        var filters = new List<ItemFilter>(2);
        if (query.FavouritesOnly)
        {
            filters.Add(ItemFilter.IsFavorite);
        }

        return [.. filters];
    }

    private static ItemSortBy[] SortFields(AlbumSortField sortBy) => sortBy switch
    {
        AlbumSortField.Name => [ItemSortBy.SortName],
        AlbumSortField.AlbumArtist => [ItemSortBy.AlbumArtist, ItemSortBy.SortName],
        AlbumSortField.Year => [ItemSortBy.ProductionYear, ItemSortBy.SortName],
        AlbumSortField.DateAdded => [ItemSortBy.DateCreated, ItemSortBy.SortName],
        // Ordered by the songs' plays in GetAlbumsByPlaysAsync, not by the server (#372).
        AlbumSortField.PlayCount => [ItemSortBy.SortName],
        // Ordered by the songs' plays in GetAlbumsByPlaysAsync, not by the server (#369).
        AlbumSortField.DatePlayed => [ItemSortBy.SortName],
        AlbumSortField.Random => [ItemSortBy.Random],
        _ => throw new ArgumentOutOfRangeException(nameof(sortBy), sortBy, null),
    };
}

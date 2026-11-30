using Groovefin.Core.Api;
using Groovefin.Core.Models;
using Groovefin.Jellyfin.Mapping;
using Jellyfin.Sdk.Generated.Models;

namespace Groovefin.Jellyfin;

// Songs: the Songs table's query, by ID, their files and details, favourites and instant mixes.
internal sealed partial class LibraryService
{
    public async Task<TrackDetails> GetTrackDetailsAsync(string trackId, CancellationToken cancellationToken = default)
    {
        var id = ParseId(trackId);
        var (api, connection) = _client.Active;
        var userId = Guid.Parse(connection.UserId);

        // One item from /Items/{id} carries every field: people, studios, provider IDs, media sources and streams.
        var dto = await JellyfinCall.RunAsync(
            () => api.Items[id].GetAsync(request => request.QueryParameters.UserId = userId, cancellationToken),
            "Loading track details").ConfigureAwait(false);
        return ItemMapper.ToTrackDetails(dto);
    }

    public async Task<PagedResult<Track>> GetTracksAsync(TrackQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfNegative(query.StartIndex);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(query.Limit);
        var (api, connection) = _client.Active;
        var userId = Guid.Parse(connection.UserId);
        var order = query.Descending ? SortOrder.Descending : SortOrder.Ascending;

        var result = await JellyfinCall.RunAsync(
            () => api.Items.GetAsync(
                request =>
                {
                    var p = request.QueryParameters;
                    p.UserId = userId;
                    p.ParentId = LibraryFolder(connection);
                    p.IncludeItemTypes = [BaseItemKind.Audio];
                    p.Recursive = true;
                    p.StartIndex = query.StartIndex;
                    p.Limit = query.Limit;
                    p.SortBy = TrackSortFields(query.SortBy);
                    p.SortOrder = [order];
                    p.EnableUserData = true;
                    p.EnableTotalRecordCount = true;
                    // Primary only: the track DTO then carries AlbumPrimaryImageTag for covers.
                    p.ImageTypeLimit = 1;
                    p.EnableImageTypes = [ImageType.Primary];
                    p.Fields = [ItemFields.DateCreated];

                    // The filters of a mix (#401).
                    if (query.GenreIds.Count > 0)
                    {
                        p.GenreIds = query.GenreIds.Select(id => (Guid?)Guid.Parse(id)).ToArray();
                    }

                    if (Years(query.MinYear, query.MaxYear) is { } years)
                    {
                        p.Years = years;
                    }

                    if (query.FavouritesOnly)
                    {
                        p.Filters = [ItemFilter.IsFavorite];
                    }

                    // Where a letter starts (#390).
                    p.NameLessThan = query.NameLessThan;
                },
                cancellationToken),
            "Loading tracks").ConfigureAwait(false);

        var items = (result.Items ?? []).Select(ItemMapper.ToTrack).ToList();
        return new PagedResult<Track>(items, result.TotalRecordCount ?? items.Count, result.StartIndex ?? query.StartIndex);
    }

    public async Task<IReadOnlyList<Track>> GetTracksByIdAsync(IReadOnlyList<string> trackIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(trackIds);
        if (trackIds.Count == 0)
        {
            return [];
        }

        Guid?[] ids = [.. trackIds.Select(id => (Guid?)ParseId(id))];
        var (api, connection) = _client.Active;
        var userId = Guid.Parse(connection.UserId);

        var result = await JellyfinCall.RunAsync(
            () => api.Items.GetAsync(
                request =>
                {
                    var p = request.QueryParameters;
                    p.UserId = userId;
                    p.Ids = ids;
                    p.IncludeItemTypes = [BaseItemKind.Audio];
                    p.EnableUserData = true;
                    // Primary only: the track DTO then carries AlbumPrimaryImageTag for covers.
                    p.ImageTypeLimit = 1;
                    p.EnableImageTypes = [ImageType.Primary];
                    p.EnableTotalRecordCount = false;
                },
                cancellationToken),
            "Loading tracks").ConfigureAwait(false);

        return (result.Items ?? []).Select(ItemMapper.ToTrack).ToList();
    }

    public async Task<IReadOnlyDictionary<string, TrackFile>> GetTrackFilesAsync(IReadOnlyList<string> trackIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(trackIds);
        var (api, connection) = _client.Active;
        var userId = Guid.Parse(connection.UserId);
        var files = new Dictionary<string, TrackFile>(StringComparer.Ordinal);

        // A hundred IDs keep the URL short; only the media sources, without images or user data.
        foreach (var ids in trackIds.Chunk(TrackFilePageSize).Select(chunk => chunk.Select(id => (Guid?)ParseId(id)).ToArray()))
        {
            var result = await JellyfinCall.RunAsync(
                () => api.Items.GetAsync(
                    request =>
                    {
                        var p = request.QueryParameters;
                        p.UserId = userId;
                        p.Ids = ids;
                        p.Fields = [ItemFields.MediaSources];
                        p.EnableImages = false;
                        p.EnableUserData = false;
                        p.EnableTotalRecordCount = false;
                    },
                    cancellationToken),
                "Loading track files").ConfigureAwait(false);
            var known = (result.Items ?? [])
                .Select(dto => (Id: ItemMapper.FormatId(dto.Id), File: ItemMapper.ToTrackFile(dto)))
                .Where(item => item.Id is not null && item.File is not null);
            foreach (var (id, file) in known)
            {
                files[id!] = file!;
            }
        }

        return files;
    }

    public async Task<IReadOnlyList<Track>> GetInstantMixAsync(string itemId, int limit, CancellationToken cancellationToken = default)
    {
        var id = ParseId(itemId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        var (api, connection) = _client.Active;
        var userId = Guid.Parse(connection.UserId);

        var result = await JellyfinCall.RunAsync(
            () => api.Items[id].InstantMix.GetAsync(
                request =>
                {
                    var p = request.QueryParameters;
                    p.UserId = userId;
                    p.Limit = limit;
                    p.EnableUserData = true;
                    // Primary only: the track DTO then carries AlbumPrimaryImageTag for covers.
                    p.ImageTypeLimit = 1;
                    p.EnableImageTypes = [ImageType.Primary];
                },
                cancellationToken),
            "Loading an instant mix").ConfigureAwait(false);

        return (result.Items ?? []).Select(ItemMapper.ToTrack).ToList();
    }

    public async Task<IReadOnlyList<Track>> GetFavouriteTracksAsync(int limit, CancellationToken cancellationToken = default)
    {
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
                    p.IncludeItemTypes = [BaseItemKind.Audio];
                    p.Recursive = true;
                    p.Filters = [ItemFilter.IsFavorite];
                    p.SortBy = [ItemSortBy.SortName];
                    p.Limit = limit;
                    p.EnableUserData = true;
                    // Primary only: the track DTO then carries AlbumPrimaryImageTag for covers.
                    p.ImageTypeLimit = 1;
                    p.EnableImageTypes = [ImageType.Primary];
                    p.Fields = ItemMapper.DownloadedSongFields();
                    p.EnableTotalRecordCount = false;
                },
                cancellationToken),
            "Loading favourite tracks").ConfigureAwait(false);

        return (result.Items ?? []).Select(ItemMapper.ToTrack).ToList();
    }

    private static ItemSortBy[] TrackSortFields(TrackSortField sortBy) => sortBy switch
    {
        TrackSortField.Name => [ItemSortBy.SortName],
        TrackSortField.Artist => [ItemSortBy.Artist, ItemSortBy.Album, ItemSortBy.ParentIndexNumber, ItemSortBy.IndexNumber, ItemSortBy.SortName],
        TrackSortField.Album => [ItemSortBy.Album, ItemSortBy.ParentIndexNumber, ItemSortBy.IndexNumber, ItemSortBy.SortName],
        TrackSortField.AlbumArtist => [ItemSortBy.AlbumArtist, ItemSortBy.Album, ItemSortBy.ParentIndexNumber, ItemSortBy.IndexNumber, ItemSortBy.SortName],
        TrackSortField.Year => [ItemSortBy.ProductionYear, ItemSortBy.Album, ItemSortBy.ParentIndexNumber, ItemSortBy.IndexNumber, ItemSortBy.SortName],
        TrackSortField.Duration => [ItemSortBy.Runtime, ItemSortBy.SortName],
        TrackSortField.PlayCount => [ItemSortBy.PlayCount, ItemSortBy.SortName],
        TrackSortField.DateAdded => [ItemSortBy.DateCreated, ItemSortBy.SortName],
        TrackSortField.Random => [ItemSortBy.Random],
        TrackSortField.DatePlayed => [ItemSortBy.DatePlayed, ItemSortBy.SortName],
        _ => throw new ArgumentOutOfRangeException(nameof(sortBy), sortBy, null),
    };
}

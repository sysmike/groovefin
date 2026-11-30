using Groovefin.Core.Api;
using Groovefin.Core.Models;
using Groovefin.Jellyfin.Mapping;
using Jellyfin.Sdk.Generated.Models;

namespace Groovefin.Jellyfin;

// Browsing by folder and by genre.
internal sealed partial class LibraryService
{
    public async Task<FolderContent> GetFolderAsync(string? folderId, CancellationToken cancellationToken = default)
    {
        var (api, connection) = _client.Active;
        var parentId = folderId is null ? LibraryFolder(connection) : ParseId(folderId);
        if (parentId is not { } parent)
        {
            var libraries = await GetMusicLibrariesAsync(cancellationToken).ConfigureAwait(false);
            return new FolderContent([.. libraries.Select(l => new Folder(l.Id, l.Name))], []);
        }

        var userId = Guid.Parse(connection.UserId);
        var result = await JellyfinCall.RunAsync(
            () => api.Items.GetAsync(
                request =>
                {
                    var p = request.QueryParameters;
                    p.UserId = userId;
                    p.ParentId = parent;
                    p.SortBy = [ItemSortBy.SortName];
                    p.EnableUserData = true;
                    // Primary only: the track DTO then carries AlbumPrimaryImageTag for covers.
                    p.ImageTypeLimit = 1;
                    p.EnableImageTypes = [ImageType.Primary];
                    p.EnableTotalRecordCount = false;
                },
                cancellationToken),
            "Loading folder").ConfigureAwait(false);

        var items = result.Items ?? [];
        return new FolderContent(
            [.. items.Where(i => i.IsFolder == true && i.Id is not null).Select(i => new Folder(ItemMapper.FormatId(i.Id)!, i.Name ?? string.Empty))],
            [.. items.Where(i => i.Type == BaseItemDto_Type.Audio && i.Id is not null).Select(ItemMapper.ToTrack)]);
    }

    public async Task<IReadOnlyList<Track>> GetFolderTracksAsync(string folderId, int limit, CancellationToken cancellationToken = default)
    {
        var id = ParseId(folderId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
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
                    p.SortBy = [ItemSortBy.AlbumArtist, ItemSortBy.Album, ItemSortBy.ParentIndexNumber, ItemSortBy.IndexNumber, ItemSortBy.SortName];
                    p.Limit = limit;
                    p.EnableUserData = true;
                    p.ImageTypeLimit = 1;
                    p.EnableImageTypes = [ImageType.Primary];
                    p.EnableTotalRecordCount = false;
                },
                cancellationToken),
            "Loading folder tracks").ConfigureAwait(false);

        return (result.Items ?? []).Select(ItemMapper.ToTrack).ToList();
    }

    public async Task<Genre> GetGenreAsync(string genreId, CancellationToken cancellationToken = default)
    {
        var id = ParseId(genreId);
        var (api, connection) = _client.Active;
        var userId = Guid.Parse(connection.UserId);

        var dto = await JellyfinCall.RunAsync(
            () => api.Items[id].GetAsync(request => request.QueryParameters.UserId = userId, cancellationToken),
            "Loading genre").ConfigureAwait(false);
        return new Genre(ItemMapper.FormatId(dto.Id) ?? genreId, dto.Name ?? string.Empty);
    }

    public async Task<IReadOnlyList<Track>> GetGenreTracksAsync(string genreId, int limit, CancellationToken cancellationToken = default)
    {
        var id = ParseId(genreId);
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
                    p.GenreIds = [id];
                    p.IncludeItemTypes = [BaseItemKind.Audio];
                    p.Recursive = true;
                    p.SortBy = [ItemSortBy.AlbumArtist, ItemSortBy.Album, ItemSortBy.ParentIndexNumber, ItemSortBy.IndexNumber];
                    p.Limit = limit;
                    p.EnableUserData = true;
                    // Primary only: the track DTO then carries AlbumPrimaryImageTag for covers.
                    p.ImageTypeLimit = 1;
                    p.EnableImageTypes = [ImageType.Primary];
                    p.EnableTotalRecordCount = false;
                },
                cancellationToken),
            "Loading genre tracks").ConfigureAwait(false);

        return (result.Items ?? []).Select(ItemMapper.ToTrack).ToList();
    }

    public async Task<IReadOnlyList<Genre>> GetAlbumGenresAsync(CancellationToken cancellationToken = default)
    {
        var (api, connection) = _client.Active;
        var userId = Guid.Parse(connection.UserId);

        var result = await JellyfinCall.RunAsync(
            () => api.Genres.GetAsync(
                request =>
                {
                    var p = request.QueryParameters;
                    p.UserId = userId;
                    p.ParentId = LibraryFolder(connection);
                    p.IncludeItemTypes = [BaseItemKind.MusicAlbum];
                    p.SortBy = [ItemSortBy.SortName];
                    p.EnableImages = false;
                    p.EnableTotalRecordCount = false;
                },
                cancellationToken),
            "Loading genres").ConfigureAwait(false);

        return (result.Items ?? [])
            .Where(g => g.Id is not null && !string.IsNullOrEmpty(g.Name))
            .Select(g => new Genre(ItemMapper.FormatId(g.Id)!, g.Name!))
            .ToList();
    }
}

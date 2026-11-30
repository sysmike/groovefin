using CommunityToolkit.Mvvm.ComponentModel;
using Groovefin.Core.Favourites;
using Groovefin.Core.Formatting;
using Groovefin.Core.Images;
using Groovefin.Core.Models;
using Groovefin.Core.Playback;

namespace Groovefin.Core.ViewModels;

/// <summary>
/// A song in a list: its track and album cover, the marks while it plays (#247) and when it is downloaded (#337),
/// the heart, and the texts the lists share. Each list's row adds its number and columns.
/// </summary>
public abstract partial class SongRowItem(Track track, ImageRequest? cover = null, bool isFavourite = false) : ObservableObject, ICurrentTrackRow
{
    public Track Track { get; } = track;

    /// <summary>Gets the album's cover (#452), or <see langword="null"/> for the placeholder.</summary>
    public ImageRequest? Cover { get; } = cover;

    /// <summary>Gets or sets whether the row's track is playing (#247).</summary>
    [ObservableProperty]
    public partial bool IsCurrent { get; set; }

    /// <summary>Gets or sets a value indicating whether the track is downloaded (#337).</summary>
    [ObservableProperty]
    public partial bool IsDownloaded { get; set; }

    /// <summary>Gets or sets the row's heart; the view model keeps it in line with the server (<see cref="SongRows.Follow"/>).</summary>
    [ObservableProperty]
    public partial bool IsFavourite { get; set; } = isFavourite;

    public string Name => Track.Name;

    public string Album => Track.AlbumName ?? string.Empty;

    public string Duration => Durations.Track(Track.Duration);

    /// <summary>Gets the text Narrator reads for the row.</summary>
    public abstract string AccessibleName { get; }

    /// <summary>Gets the artists' names, e.g. "Daft Punk, Pharrell Williams".</summary>
    protected string ArtistNames => string.Join(", ", Track.Artists.Select(a => a.Name));

    /// <summary>The texts that are not empty, joined for Narrator: "3, Digital Love, 4:58".</summary>
    protected static string Spoken(params string[] parts) => string.Join(", ", parts.Where(s => s.Length > 0));
}

/// <summary>What all lists of songs do alike.</summary>
public static class SongRows
{
    /// <summary>The hearts of the rows of the song in <paramref name="message"/> follow it.</summary>
    public static void Follow(this IEnumerable<SongRowItem> rows, FavouriteChangedMessage message)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(message);
        foreach (var row in rows.Where(r => r.Track.Id == message.ItemId))
        {
            row.IsFavourite = message.IsFavourite;
        }
    }
}

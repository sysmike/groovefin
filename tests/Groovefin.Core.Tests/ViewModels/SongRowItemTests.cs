using Groovefin.Core.Favourites;
using Groovefin.Core.Models;
using Groovefin.Core.ViewModels;

namespace Groovefin.Core.Tests.ViewModels;

public sealed class SongRowItemTests
{
    private static Track Song(string id) => new()
    {
        Id = id,
        Name = $"Song {id}",
        AlbumName = "Discovery",
        Artists = [new ArtistRef("a1", "Daft Punk"), new ArtistRef("a2", "Romanthony")],
        Duration = TimeSpan.FromSeconds(320),
    };

    [Fact]
    public void A_row_shows_the_songs_texts_and_reads_only_what_it_has()
    {
        var row = new FavouriteTrackItem(Song("t") with { AlbumName = null }, cover: null);

        (row.Name, row.Artist, row.Album, row.Duration).Should().Be(("Song t", "Daft Punk, Romanthony", string.Empty, "5:20"));
        row.AccessibleName.Should().Be("Song t, Daft Punk, Romanthony, 5:20");
        row.IsFavourite.Should().BeTrue();
    }

    [Fact]
    public void Follow_sets_the_hearts_of_that_songs_rows_only()
    {
        SongRowItem[] rows = [new OnRepeatItem(Song("a"), 1, 3, "3 plays"), new OnRepeatItem(Song("b"), 2, 2, "2 plays"), new SongRow(Song("a"))];

        rows.Follow(new FavouriteChangedMessage("a", IsFavourite: true));

        rows.Select(r => r.IsFavourite).Should().Equal(true, false, true);
    }
}

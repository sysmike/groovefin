using Groovefin.Core.Services;

namespace Groovefin.Core.Tests.Localization;

/// <summary>Filling in a localized string's placeholders: <see cref="StringResourcesExtensions.Format"/>.</summary>
public sealed class StringResourcesExtensionsTests
{
    private readonly IStringResources _strings = Substitute.For<IStringResources>();

    [Fact]
    public void Placeholders_are_filled_in_wherever_the_translation_puts_them()
    {
        _strings.GetString("Key").Returns("{1} has {0} songs");

        _strings.Format("Key", "12", "Discovery").Should().Be("Discovery has 12 songs");
    }

    [Fact]
    public void A_value_that_looks_like_a_placeholder_stays_as_it_is()
    {
        _strings.GetString("Key").Returns("Remove {0} from {1}?");

        _strings.Format("Key", "Song {1}", "Mix").Should().Be("Remove Song {1} from Mix?");
    }

    [Theory]
    [InlineData("{0} and {5}", "a and {5}")]
    [InlineData("{0} {", "a {")]
    [InlineData("{x} {0}}", "{x} a}")]
    [InlineData("No placeholder", "No placeholder")]
    public void Braces_without_a_value_stay_and_never_throw(string translation, string expected)
    {
        _strings.GetString("Key").Returns(translation);

        _strings.Format("Key", "a").Should().Be(expected);
    }
}

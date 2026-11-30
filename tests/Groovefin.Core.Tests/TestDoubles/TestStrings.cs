using Groovefin.Core.Services;

namespace Groovefin.Core.Tests.TestDoubles;

/// <summary>String resources for tests.</summary>
internal static class TestStrings
{
    /// <summary>
    /// Gets a stub that returns each key as its string, so a test sees which string the code asked for. A test that
    /// checks a filled-in text gives that key its own string: <c>strings.GetString("Key").Returns("{0} songs")</c>.
    /// </summary>
    public static IStringResources Keys()
    {
        var strings = Substitute.For<IStringResources>();
        strings.GetString(Arg.Any<string>()).Returns(call => call.Arg<string>());
        return strings;
    }
}

using System.Text;

namespace Groovefin.Core.Services;

/// <summary>Filling in the placeholders of a localized string.</summary>
public static class StringResourcesExtensions
{
    /// <summary>
    /// Gets the string for <paramref name="key"/> with <c>{0}</c> to <c>{9}</c> replaced by <paramref name="values"/>.
    /// One pass, so a value that holds "{1}" itself (a song's name) stays as it is. Not
    /// <see cref="string.Format(string, object?[])"/>: a translation with a stray brace must not throw.
    /// </summary>
    public static string Format(this IStringResources strings, string key, params ReadOnlySpan<string> values)
    {
        ArgumentNullException.ThrowIfNull(strings);

        var text = strings.GetString(key);
        var filled = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '{' && i + 2 < text.Length && char.IsAsciiDigit(text[i + 1]) && text[i + 2] == '}'
                && text[i + 1] - '0' < values.Length)
            {
                filled.Append(values[text[i + 1] - '0']);
                i += 2;
            }
            else
            {
                filled.Append(text[i]);
            }
        }

        return filled.ToString();
    }
}

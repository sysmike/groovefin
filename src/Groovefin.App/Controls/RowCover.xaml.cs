using Groovefin.Core.Images;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Groovefin.App.Controls;

// Public: XAML sets the properties at run time and generates no setters for an internal class (#140).
/// <summary>
/// A list row's cover with its placeholder: <c>&lt;controls:RowCover Request="{x:Bind Cover}" /&gt;</c>; an artist's
/// is round with the person icon: <c>Glyph="&amp;#xE77B;" IsRound="True"</c>.
/// </summary>
public sealed partial class RowCover : UserControl
{
    public static readonly DependencyProperty RequestProperty = DependencyProperty.Register(
        nameof(Request), typeof(ImageRequest), typeof(RowCover), new PropertyMetadata(null, OnRequestChanged));

    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(
        nameof(Glyph), typeof(string), typeof(RowCover), new PropertyMetadata("", OnGlyphChanged));

    public static readonly DependencyProperty IsRoundProperty = DependencyProperty.Register(
        nameof(IsRound), typeof(bool), typeof(RowCover), new PropertyMetadata(false, OnIsRoundChanged));

    public RowCover()
    {
        InitializeComponent();
    }

    /// <summary>Gets or sets the image to show; <see langword="null"/> shows the placeholder only.</summary>
    public ImageRequest? Request
    {
        get => (ImageRequest?)GetValue(RequestProperty);
        set => SetValue(RequestProperty, value);
    }

    /// <summary>Gets or sets the placeholder's icon: a music note unless set.</summary>
    public string Glyph
    {
        get => (string)GetValue(GlyphProperty);
        set => SetValue(GlyphProperty, value);
    }

    /// <summary>Gets or sets a value indicating whether the cover is a circle, as an artist's is.</summary>
    public bool IsRound
    {
        get => (bool)GetValue(IsRoundProperty);
        set => SetValue(IsRoundProperty, value);
    }

    private static void OnRequestChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        Artwork.SetRequest(((RowCover)d).Cover, e.NewValue as ImageRequest);

    private static void OnGlyphChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((RowCover)d).Placeholder.Glyph = e.NewValue as string ?? "";

    // Half the largest thumbnail: a circle in either density.
    private static void OnIsRoundChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((RowCover)d).Frame.CornerRadius = (bool)e.NewValue ? new CornerRadius(20) : (CornerRadius)Application.Current.Resources["ControlCornerRadius"];
}

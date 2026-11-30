using Groovefin.Core.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Groovefin.App.Controls;

// Public: XAML sets the properties at run time and generates no setters for an internal class (#140).
/// <summary>
/// The Grid view and List view buttons of a library page:
/// <c>&lt;controls:ViewModeSwitch Mode="{x:Bind ViewModel.ViewMode, Mode=TwoWay}" /&gt;</c>. A click on the button
/// that is already on keeps it on. <see cref="Apply"/> shows the page's items in the mode.
/// </summary>
public sealed partial class ViewModeSwitch : UserControl
{
    public static readonly DependencyProperty ModeProperty = DependencyProperty.Register(
        nameof(Mode), typeof(CollectionViewMode), typeof(ViewModeSwitch), new PropertyMetadata(CollectionViewMode.Grid, OnModeChanged));

    public ViewModeSwitch()
    {
        InitializeComponent();
        Show();
    }

    public CollectionViewMode Mode
    {
        get => (CollectionViewMode)GetValue(ModeProperty);
        set => SetValue(ModeProperty, value);
    }

    /// <summary>Shows <paramref name="view"/>'s items as tiles at least <paramref name="tileWidth"/> wide, or as rows.</summary>
    public static void Apply(
        ItemsView view,
        CollectionViewMode mode,
        DataTemplate gridTemplate,
        DataTemplate listTemplate,
        double tileWidth,
        double columnSpacing = 16,
        double rowSpacing = 8)
    {
        ArgumentNullException.ThrowIfNull(view);
        var grid = mode == CollectionViewMode.Grid;
        view.ItemTemplate = grid ? gridTemplate : listTemplate;
        view.Layout = grid
            ? new UniformGridLayout { MinItemWidth = tileWidth, MinColumnSpacing = columnSpacing, MinRowSpacing = rowSpacing }
            : new StackLayout { Spacing = 2 };
    }

    private static void OnModeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((ViewModeSwitch)d).Show();

    private void OnGridClick(object sender, RoutedEventArgs e) => Choose(CollectionViewMode.Grid);

    private void OnListClick(object sender, RoutedEventArgs e) => Choose(CollectionViewMode.List);

    // A click on the button that is already on turns it off, but the mode stays: Show keeps it on.
    private void Choose(CollectionViewMode mode)
    {
        Mode = mode;
        Show();
    }

    private void Show()
    {
        GridToggle.IsChecked = Mode == CollectionViewMode.Grid;
        ListToggle.IsChecked = Mode == CollectionViewMode.List;
    }
}

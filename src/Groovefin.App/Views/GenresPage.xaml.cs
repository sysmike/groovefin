using System.ComponentModel;
using Groovefin.App.Controls;
using Groovefin.Core.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace Groovefin.App.Views;

/// <summary>The library's genres as cards or rows (#450).</summary>
internal sealed partial class GenresPage : Page
{
    /// <summary>The cards' smallest width, as the <c>GenreTile</c> resource has it.</summary>
    private const double CardWidth = 200;

    private readonly CancellationTokenSource _cancellation = new();

    public GenresPage()
    {
        ViewModel = App.Services.GetRequiredService<GenresViewModel>();
        InitializeComponent();
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        ApplyViewMode();
        Loaded += OnLoaded;
    }

    public GenresViewModel ViewModel { get; }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _cancellation.Cancel();
        _cancellation.Dispose();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        await ViewModel.LoadAsync(_cancellation.Token);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(GenresViewModel.ViewMode))
        {
            ApplyViewMode();
        }
    }

    private void ApplyViewMode() =>
        ViewModeSwitch.Apply(GenresView, ViewModel.ViewMode, (DataTemplate)Resources["GenreTileTemplate"], (DataTemplate)Resources["GenreListTemplate"], CardWidth, columnSpacing: 12, rowSpacing: 12);

    private void OnGenreInvoked(ItemsView sender, ItemsViewItemInvokedEventArgs args)
    {
        if (args.InvokedItem is GenreItem item)
        {
            ViewModel.OpenCommand.Execute(item);
        }
    }
}

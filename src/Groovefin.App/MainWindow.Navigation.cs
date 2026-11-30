using System.ComponentModel;
using System.Runtime.InteropServices;
using Groovefin.App.Controls;
using Groovefin.App.Services;
using Groovefin.Core.Downloads;
using Groovefin.Core.Favourites;
using Groovefin.Core.Images;
using Groovefin.Core.Layout;
using Groovefin.Core.Models;
using Groovefin.Core.Navigation;
using Groovefin.Core.Notifications;
using Groovefin.Core.Playback;
using Groovefin.Core.Privacy;
using Groovefin.Core.Services;
using Groovefin.Core.Settings;
using Groovefin.Core.Shortcuts;
using Groovefin.Core.ViewModels;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.ApplicationModel.Resources;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.System;

namespace Groovefin.App;

// The navigation pane, the title bar's back and pane buttons, and the search box.
internal sealed partial class MainWindow
{
    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ShellViewModel.SelectedSection) or nameof(ShellViewModel.SelectedPlaylistId))
        {
            SyncSelection(ViewModel.SelectedSection);
        }
        else if (e.PropertyName == nameof(ShellViewModel.VisibleSections))
        {
            ApplyNavigationLayout();
        }
    }

    /// <summary>
    /// Shows the sections the user keeps in the navigation pane, in their order (#255). A hidden section's
    /// page stays reachable by its links and shortcuts; then no item is selected. Only the items that
    /// differ are moved, added or removed: the others stay in the pane (with their state, such as
    /// focus). The favourite playlists follow the sections, after a separator (#297).
    /// </summary>
    private void ApplyNavigationLayout()
    {
        var sections = ViewModel.VisibleSections;
        List<object> wanted = [.. sections.Where(_sectionItems.ContainsKey).Select(key => _sectionItems[key])];
        if (wanted.Count > 1 && sections[0] == PageKeys.Home)
        {
            wanted.Insert(1, _homeSeparator);
        }

        var playlists = _favouritePlaylists.Items;
        foreach (var id in _playlistItems.Keys.Where(id => !playlists.Any(p => p.Id == id)).ToList())
        {
            // Its play button goes first: one left in an item outside the pane breaks later resizes (#315).
            ((PlaylistNavItem)_playlistItems[id].Content).ShowPlay(false);
            _playlistItems.Remove(id);
        }

        if (playlists.Count > 0)
        {
            wanted.Add(_playlistsSeparator);
            wanted.AddRange(playlists.Select(NavPlaylistItem));
        }

        var items = NavView.MenuItems;
        for (var i = 0; i < wanted.Count; i++)
        {
            if (i < items.Count && ReferenceEquals(items[i], wanted[i]))
            {
                continue;
            }

            items.Remove(wanted[i]);
            items.Insert(i, wanted[i]);
        }

        while (items.Count > wanted.Count)
        {
            items.RemoveAt(items.Count - 1);
        }

        SyncSelection(ViewModel.SelectedSection);
    }

    /// <summary>
    /// Selects the section's item; on another page nothing, except a favourite playlist's own item on its page.
    /// Only section items have a page key: a favourite playlist's tag is the playlist (#301). Settings and the
    /// statistics are the title bar's buttons (#254, #382).
    /// </summary>
    private void SyncSelection(string? pageKey)
    {
        SettingsButton.IsChecked = pageKey == PageKeys.Settings;
        StatisticsButton.IsChecked = pageKey == PageKeys.Statistics;
        NavView.SelectedItem = pageKey is not null
            ? NavView.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(item => item.Tag is string key && key == pageKey)
            : ViewModel.SelectedPlaylistId is { } playlistId && _playlistItems.TryGetValue(playlistId, out var playlist) ? playlist : null;
    }

    private void OnNavigationItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer?.Tag is Playlist playlist)
        {
            _navigation.NavigateTo(PageKeys.Playlist, playlist.Id);
            return;
        }

        if (args.InvokedItemContainer?.Tag is string pageKey)
        {
            ViewModel.NavigateCommand.Execute(pageKey);
        }
    }

    /// <summary>
    /// Opens Settings, or closes it again when it is shown (#357). A click toggles the button: afterwards it
    /// shows whether Settings is shown, also when nothing changed.
    /// </summary>
    private void OnSettingsButtonClick(object sender, RoutedEventArgs e)
    {
        ViewModel.ToggleSettingsCommand.Execute(null);
        SyncSelection(ViewModel.SelectedSection);
    }

    /// <summary>
    /// Opens the statistics, or closes them again when they are shown (#382), like the Settings button. Afterwards
    /// the button shows whether they are shown.
    /// </summary>
    private void OnStatisticsButtonClick(object sender, RoutedEventArgs e)
    {
        ViewModel.ToggleStatisticsCommand.Execute(null);
        SyncSelection(ViewModel.SelectedSection);
    }

    private void OnPaneOpening(NavigationView sender, object args) => SetPaneOpen(true);

    private void OnPaneClosing(NavigationView sender, NavigationViewPaneClosingEventArgs args) => SetPaneOpen(false);

    /// <summary>Only the expanded mode starts open; compact and minimal open over the page later.</summary>
    private void OnDisplayModeChanged(NavigationView sender, NavigationViewDisplayModeChangedEventArgs args) =>
        SetPaneOpen(args.DisplayMode == NavigationViewDisplayMode.Expanded);

    private void SetPaneOpen(bool open)
    {
        if (open == _paneOpen)
        {
            return;
        }

        _paneOpen = open;
        foreach (var item in _playlistItems.Values)
        {
            ShowPlaylistIcon(item);
        }
    }

    private void OnTitleBarBackRequested(TitleBar sender, object args) => ViewModel.GoBackCommand.Execute(null);

    private void OnTitleBarPaneToggleRequested(TitleBar sender, object args) => NavView.IsPaneOpen = !NavView.IsPaneOpen;

    /// <summary>Typing asks for suggestions; picking one from the list (which also changes the text) does not.</summary>
    private void OnSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
        {
            _ = Suggestions.UpdateAsync(sender.Text);
        }
    }

    /// <summary>Enter on a suggestion opens or plays it; Enter on the text shows the results page.</summary>
    private void OnSearchQuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (args.ChosenSuggestion is SearchSuggestion suggestion)
        {
            Suggestions.Choose(suggestion);
            return;
        }

        Suggestions.Cancel();
        ViewModel.SearchText = args.QueryText;
        if (ViewModel.SubmitSearchCommand.CanExecute(null))
        {
            ViewModel.SubmitSearchCommand.Execute(null);
        }
    }
}

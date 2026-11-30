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

// The favourite playlists in the navigation pane (#299): play on hover, drag to reorder, their menu.
internal sealed partial class MainWindow
{
    /// <summary>
    /// A favourite playlist's item (#297): opens the playlist, takes dropped tracks and albums. Kept per
    /// playlist, so a rename only changes its name. It shows the cover, name and details (#299). It can be
    /// dragged to another place among the favourites, or moved with its menu (#306). Pointed at with the
    /// mouse, its cover shows a play button (#315).
    /// </summary>
    private NavigationViewItem NavPlaylistItem(Playlist playlist)
    {
        if (!_playlistItems.TryGetValue(playlist.Id, out var item))
        {
            var navContent = new PlaylistNavItem();
            var created = item = new NavigationViewItem { AllowDrop = true, CanDrag = true, Content = navContent };
            navContent.PlayRequested += (_, _) => PlayNavPlaylist(created);
            AutomationProperties.SetAutomationId(item, $"NavPlaylist_{playlist.Id}");
            item.DragStarting += OnPlaylistNavDragStarting;
            item.DropCompleted += (_, _) => _movingPlaylistId = null;
            item.DragOver += OnPlaylistNavDragOver;
            item.Drop += OnPlaylistNavDrop;
            item.ContextRequested += OnPlaylistNavContextRequested;
            item.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnPlaylistNavPointerPressed), handledEventsToo: true);
            item.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnPlaylistNavPointerMoved), handledEventsToo: true);
            item.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => _playlistPressPoint = null), handledEventsToo: true);
            item.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler(OnPlaylistNavPointerOver), handledEventsToo: true);
            item.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnPlaylistNavPointerOver), handledEventsToo: true);
            item.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler(OnPlaylistNavPointerExited), handledEventsToo: true);
            item.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler((_, _) => navContent.ShowPlay(false)), handledEventsToo: true);
            _playlistItems[playlist.Id] = item;
        }

        var details = PlaylistItem.DetailsText(playlist.TrackCount, playlist.Duration, _strings);
        var scale = RootGrid.XamlRoot?.RasterizationScale ?? 1;
        var content = (PlaylistNavItem)item.Content;
        content.Show(playlist.Name, details, ImageRequest.Primary(playlist.Id, playlist.PrimaryImageTag, PlaylistNavItem.CoverSize, scale));
        item.Tag = playlist;
        AutomationProperties.SetName(item, playlist.Name);
        AutomationProperties.SetHelpText(item, details);
        ToolTipService.SetToolTip(item, playlist.Name);
        ShowPlaylistIcon(item);
        return item;
    }

    /// <summary>The cover goes beside the name in the open pane, and is the icon in the closed compact pane.</summary>
    private void ShowPlaylistIcon(NavigationViewItem item) =>
        item.Icon = _paneOpen ? null : ((PlaylistNavItem)item.Content).Icon;

    /// <summary>
    /// The play button shows while the mouse is on the item, also once it moves again after a click on the
    /// button, which took the pointer away from the item for a moment. Touch has no hover: a tap opens it.
    /// </summary>
    private void OnPlaylistNavPointerOver(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Touch && _movingPlaylistId is null)
        {
            ((PlaylistNavItem)((NavigationViewItem)sender).Content).ShowPlay(true);
        }
    }

    /// <summary>
    /// Hides the play button once the pointer is on no part of the item. Leaving the button itself also bubbles
    /// here, and must not unload it while the pointer is still on the item. Its bounds are no test: the part
    /// that takes the pointer has a margin inside them, so the pointer leaves it within them (#325).
    /// </summary>
    private void OnPlaylistNavPointerExited(object sender, PointerRoutedEventArgs e)
    {
        var item = (NavigationViewItem)sender;
        if (!VisualTreeHelper.FindElementsInHostCoordinates(e.GetCurrentPoint(null).Position, item).Any())
        {
            ((PlaylistNavItem)item.Content).ShowPlay(false);
        }
    }

    /// <summary>Plays a favourite playlist from its item's play button or menu (#315), without opening it.</summary>
    private void PlayNavPlaylist(FrameworkElement item)
    {
        if (item.Tag is Playlist playlist)
        {
            _ = _quickPlay.PlayPlaylistAsync(playlist);
        }
    }

    /// <summary>A press on the play button is a click, not the start of a drag.</summary>
    private void OnPlaylistNavPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var item = (NavigationViewItem)sender;
        var point = e.GetCurrentPoint(item);
        _playlistPressPoint = e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse && point.Properties.IsLeftButtonPressed &&
            !((PlaylistNavItem)item.Content).IsPlayButton(e.OriginalSource as DependencyObject)
            ? point.Position
            : null;
    }

    /// <summary>
    /// The item captures the pointer when it is pressed, for its pressed look, and then never sees a drag
    /// (#308): once the mouse has moved far enough, the capture goes and the drag starts here. Losing the
    /// capture also ends the press, so letting go does not open the playlist.
    /// </summary>
    private async void OnPlaylistNavPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_playlistPressPoint is not { } start || sender is not NavigationViewItem item)
        {
            return;
        }

        var point = e.GetCurrentPoint(item);
        if (!point.Properties.IsLeftButtonPressed)
        {
            _playlistPressPoint = null;
            return;
        }

        if (Math.Abs(point.Position.X - start.X) < PlaylistDragThreshold && Math.Abs(point.Position.Y - start.Y) < PlaylistDragThreshold)
        {
            return;
        }

        _playlistPressPoint = null;
        for (var element = e.OriginalSource as DependencyObject; element is not null; element = VisualTreeHelper.GetParent(element))
        {
            (element as UIElement)?.ReleasePointerCapture(e.Pointer);
            if (ReferenceEquals(element, item))
            {
                break;
            }
        }

        ((PlaylistNavItem)item.Content).ShowPlay(false);
        await item.StartDragAsync(point);
    }

    private void OnPlaylistNavDragStarting(UIElement sender, DragStartingEventArgs args)
    {
        if (sender is not FrameworkElement { Tag: Playlist playlist })
        {
            args.Cancel = true;
            return;
        }

        _movingPlaylistId = playlist.Id;
        args.Data.SetData(PlaylistMoveFormat, playlist.Id);
        args.Data.RequestedOperation = DataPackageOperation.Move;
    }

    /// <summary>Tracks and albums are added to the playlist; another favourite moves above or below it (#306).</summary>
    private void OnPlaylistNavDragOver(object sender, DragEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: Playlist playlist })
        {
            return;
        }

        if (e.DataView.Contains(PlaylistMoveFormat))
        {
            e.Handled = true;
            if (_movingPlaylistId is null || _movingPlaylistId == playlist.Id)
            {
                e.AcceptedOperation = DataPackageOperation.None;
                return;
            }

            // No caption (#310): the playlist goes where the pointer is.
            e.AcceptedOperation = DataPackageOperation.Move;
            e.DragUIOverride.IsCaptionVisible = false;
        }
        else if (e.DataView.Contains(TrackDrag.DataFormat))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = _strings.GetString("Drag_AddToPlaylist").Replace("{0}", playlist.Name, StringComparison.Ordinal);
            e.Handled = true;
        }
    }

    /// <summary>The lower half of a playlist's item puts the dragged one below it.</summary>
    private static bool DropsBelow(FrameworkElement item, DragEventArgs e) => e.GetPosition(item).Y > item.ActualHeight / 2;

    private async void OnPlaylistNavDrop(object sender, DragEventArgs e)
    {
        if (sender is FrameworkElement { Tag: Playlist target } item && e.DataView.Contains(PlaylistMoveFormat))
        {
            e.Handled = true;
            if (_movingPlaylistId is { } moving)
            {
                _favouritePlaylists.MoveNextTo(moving, target.Id, DropsBelow(item, e));
            }

            _movingPlaylistId = null;
            return;
        }

        if (!e.DataView.Contains(TrackDrag.DataFormat) || sender is not FrameworkElement { Tag: Playlist playlist })
        {
            return;
        }

        e.Handled = true;
        var deferral = e.GetDeferral();
        try
        {
            await _trackDrag.DropOnPlaylistAsync(await TrackDragSource.TokenAsync(e.DataView), playlist);
        }
        finally
        {
            deferral.Complete();
        }
    }

    /// <summary>
    /// Play (#315), then Move up and Move down (#306), disabled at the ends: for the keyboard and Narrator,
    /// which do not reach the play button on the cover.
    /// </summary>
    private void OnPlaylistNavContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: Playlist playlist } item)
        {
            return;
        }

        var menu = new MenuFlyout();
        var play = new MenuFlyoutItem { Text = _strings.GetString("Menu_Play"), Icon = new FontIcon { Glyph = PlayGlyph } };
        play.Click += (_, _) => PlayNavPlaylist(item);
        menu.Items.Add(play);
        menu.Items.Add(new MenuFlyoutSeparator());
        foreach (var (glyph, key, offset) in new[] { (UpGlyph, "Menu_MoveUp", -1), (DownGlyph, "Menu_MoveDown", 1) })
        {
            var entry = new MenuFlyoutItem
            {
                Text = _strings.GetString(key),
                Icon = new FontIcon { Glyph = glyph },
                IsEnabled = _favouritePlaylists.CanMove(playlist.Id, offset),
            };
            entry.Click += (_, _) =>
            {
                _favouritePlaylists.MoveBy(playlist.Id, offset);
                _ = DispatcherQueue.TryEnqueue(() => _playlistItems.GetValueOrDefault(playlist.Id)?.Focus(FocusState.Keyboard));
            };
            menu.Items.Add(entry);
        }

        ItemMenu.Show(menu, item, e);
    }
}

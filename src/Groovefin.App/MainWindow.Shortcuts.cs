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

// The keyboard shortcuts (#48), handled for the whole window.
internal sealed partial class MainWindow
{
    /// <summary>
    /// The app-wide shortcuts (<see cref="ShortcutService.Map"/>), before the focused control sees the key.
    /// Nothing fires while the user types in a text box, Space is left to controls that use it (buttons,
    /// list items), and held keys repeat only the volume.
    /// </summary>
    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // Esc leaves the full-screen or mini player (popups such as menus handle their own Esc first).
        if (e.Key == VirtualKey.Escape && (Player.IsFullScreen || Player.IsMiniPlayer))
        {
            Player.ExitFullScreenCommand.Execute(null);
            Player.ExitMiniPlayerCommand.Execute(null);
            e.Handled = true;
            return;
        }

        // The keyboard's own Back and Forward keys, like the mouse buttons (#176).
        if (e.Key is VirtualKey.GoBack or VirtualKey.GoForward)
        {
            Execute(e.Key == VirtualKey.GoBack ? ViewModel.GoBackCommand : ViewModel.GoForwardCommand);
            e.Handled = true;
            return;
        }

        // The keys in effect, which the user may have changed in Settings (#68).
        var gesture = KeyboardInput.Gesture(e.Key);
        if (KeyboardInput.IsWindowsKeyDown || _shortcuts.Map.Find(gesture) is not { } action)
        {
            return;
        }

        var focused = FocusManager.GetFocusedElement(RootGrid.XamlRoot);
        if (focused is TextBox or PasswordBox or RichEditBox || (gesture == new KeyGesture("Space") && UsesSpace(focused)))
        {
            return;
        }

        e.Handled = true;
        if (e.KeyStatus.WasKeyDown && action is not (ShortcutAction.VolumeUp or ShortcutAction.VolumeDown))
        {
            return;
        }

        Run(action);
    }

    private void Run(ShortcutAction action)
    {
        switch (action)
        {
            case ShortcutAction.PlayPause:
                Execute(Player.PlayPauseCommand);
                break;
            case ShortcutAction.Next:
                Execute(Player.NextCommand);
                break;
            case ShortcutAction.Previous:
                Execute(Player.PreviousCommand);
                break;
            case ShortcutAction.VolumeUp:
                Execute(Player.VolumeUpCommand);
                break;
            case ShortcutAction.VolumeDown:
                Execute(Player.VolumeDownCommand);
                break;
            case ShortcutAction.Shuffle:
                Execute(Player.ToggleShuffleCommand);
                break;
            case ShortcutAction.Repeat:
                Execute(Player.CycleRepeatCommand);
                break;
            case ShortcutAction.FullScreen:
                Player.ToggleFullScreenCommand.Execute(null);
                break;
            case ShortcutAction.MiniPlayer:
                Player.ToggleMiniPlayerCommand.Execute(null);
                break;
            case ShortcutAction.Search:
                SearchBox.Focus(FocusState.Keyboard);
                break;
            case ShortcutAction.PrivacyMode:
                Privacy.ToggleCommand.Execute(null);
                break;
            case ShortcutAction.Settings:
                ViewModel.NavigateCommand.Execute(PageKeys.Settings);
                break;
            case ShortcutAction.Statistics:
                ViewModel.NavigateCommand.Execute(PageKeys.Statistics);
                break;
            case ShortcutAction.GoBack:
                Execute(ViewModel.GoBackCommand);
                break;
            case ShortcutAction.GoForward:
                Execute(ViewModel.GoForwardCommand);
                break;
            case ShortcutAction.Queue:
                // The panel becomes visible with the next layout pass; focus it once it is there.
                Queue.ToggleCommand.Execute(null);
                if (Queue.IsOpen)
                {
                    _ = DispatcherQueue.TryEnqueue(QueuePane.FocusPanel);
                }

                break;
            case ShortcutAction.Lyrics:
                Lyrics.ToggleCommand.Execute(null);
                if (Lyrics.IsOpen)
                {
                    _ = DispatcherQueue.TryEnqueue(LyricsPane.FocusPanel);
                }

                break;
        }
    }

    /// <summary>The mouse's back and forward buttons (XButton1, XButton2) go back and forward (#176).</summary>
    private void OnRootPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var properties = e.GetCurrentPoint(RootGrid).Properties;
        if (properties.IsXButton1Pressed || properties.IsXButton2Pressed)
        {
            Execute(properties.IsXButton1Pressed ? ViewModel.GoBackCommand : ViewModel.GoForwardCommand);
            e.Handled = true;
        }
    }

    private static void Execute(System.Windows.Input.ICommand command)
    {
        if (command.CanExecute(null))
        {
            command.Execute(null);
        }
    }

    /// <summary>Controls that act on Space themselves: buttons, toggles, list and menu items, combo boxes.</summary>
    private static bool UsesSpace(object? focused) =>
        focused is ButtonBase or ToggleSwitch or SelectorItem or ComboBox or ItemContainer or NavigationViewItemBase or MenuFlyoutItemBase or BreadcrumbBarItem;
}

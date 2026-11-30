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

// The window itself: start and close, the notification area, the full-screen and mini players, size and place, the backdrop.
internal sealed partial class MainWindow
{
    /// <summary>
    /// The queue and the lyrics are <c>SidePaneWidth</c> wide; in full screen half the window (#454), so the lyrics
    /// can be read from the sofa and the cover and the song's details keep the other half.
    /// </summary>
    private void FitPanes()
    {
        var side = (double)Application.Current.Resources["SidePaneWidth"];
        var width = Player.IsFullScreen ? Math.Max(side, Math.Floor(RootGrid.ActualWidth / 2)) : side;
        QueuePane.Width = width;
        LyricsPane.Width = width;
    }

    /// <summary>
    /// The mini player's seek bar (#406), like the now playing bar's: only a move by the user seeks, not the
    /// position updates that move the thumb.
    /// </summary>
    private void OnMiniSeekValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (Math.Abs(e.NewValue - Player.PositionSeconds) > MiniSeekThresholdSeconds)
        {
            Player.Seek(e.NewValue);
        }
    }

    /// <summary>Brings the window to the front, also from the notification area or minimized (#406).</summary>
    public void BringToFront() => ShowFromTray();

    /// <summary>
    /// Shows the window for the first time. <paramref name="minimized"/> (a start with Windows, #395) opens it
    /// minimized: in the notification area when its icon shows, otherwise on the taskbar.
    /// </summary>
    public void ShowAtStart(bool minimized)
    {
        if (!minimized || _windowPresenter is null)
        {
            Activate();
            return;
        }

        // Shown first, and minimized only once its content is laid out: the title bar laid out for the first
        // time in a minimized window ends WinUI (TitleBar.UpdatePadding makes a GridLength of its negative insets).
        Activate();
        if (Content is FrameworkElement { IsLoaded: false } content)
        {
            content.Loaded += OnLoadedMinimize;
        }
        else
        {
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, MinimizeAtStart);
        }
    }

    private void OnLoadedMinimize(object sender, RoutedEventArgs e)
    {
        ((FrameworkElement)sender).Loaded -= OnLoadedMinimize;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, MinimizeAtStart);
    }

    /// <summary>Minimizes the window at a start with Windows: hidden to the notification area when its icon shows.</summary>
    private void MinimizeAtStart()
    {
        _windowPresenter?.Minimize();
        if (_tray.IsVisible)
        {
            AppWindow.Hide();
        }
    }

    /// <summary>Quit in the notification area icon's menu: closes the window, which quits.</summary>
    private void Quit()
    {
        _quitting = true;
        Close();
    }

    /// <summary>With "keep playing" on and the icon shown, closing hides the window instead of quitting (#395).</summary>
    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_quitting || !_settings.Current.Appearance.CloseToTray || !_tray.IsVisible)
        {
            return;
        }

        args.Cancel = true;
        AppWindow.Hide();
    }

    /// <summary>Brings the window back from the notification area (or from minimized) and to the front.</summary>
    private void ShowFromTray()
    {
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
        {
            presenter.Restore();
        }

        Activate();
    }

    /// <summary>What the window shows: the app, the mini player or the full-screen player.</summary>
    private enum WindowMode
    {
        Normal,
        MiniPlayer,
        FullScreen,
    }

    /// <summary>Gets the mode of the presenter in place; only the mini player's window stays on top.</summary>
    private WindowMode CurrentMode => AppWindow.Presenter switch
    {
        { Kind: AppWindowPresenterKind.FullScreen } => WindowMode.FullScreen,
        OverlappedPresenter { IsAlwaysOnTop: true } => WindowMode.MiniPlayer,
        _ => WindowMode.Normal,
    };

    /// <summary>
    /// Shows the presenter the players ask for: the mini player's small window, full screen or the normal
    /// window. The normal window's place and size are kept while the mini player is open and come back after.
    /// </summary>
    private void ApplyPresenter()
    {
        var wanted = Player.IsMiniPlayer ? WindowMode.MiniPlayer
            : Player.IsFullScreen ? WindowMode.FullScreen
            : WindowMode.Normal;

        // The full-screen player covers the title bar, but its row kept the height and pushed the queue and
        // lyrics panes down: in full screen it is collapsed. Also when Windows' own controls left full screen.
        AppTitleBar.Visibility = wanted == WindowMode.FullScreen ? Visibility.Collapsed : Visibility.Visible;

        // The mini player covers the navigation view, which would otherwise shrink with the small window and
        // change its display mode there: WinUI then sometimes fails inside NavigationView.OnSizeChanged with
        // "Unspecified error" (#341). Collapsed, it sees no size change; back in the full window it is as it was.
        NavView.Visibility = wanted == WindowMode.MiniPlayer ? Visibility.Collapsed : Visibility.Visible;
        var current = CurrentMode;
        if (wanted == current)
        {
            return;
        }

        if (wanted == WindowMode.MiniPlayer && current == WindowMode.Normal && AppWindow.Presenter is OverlappedPresenter overlapped)
        {
            _restoreBounds = new RectInt32(AppWindow.Position.X, AppWindow.Position.Y, AppWindow.Size.Width, AppWindow.Size.Height);
            _restoreMaximized = overlapped.State == OverlappedPresenterState.Maximized;
        }

        switch (wanted)
        {
            case WindowMode.MiniPlayer:
                var mini = CreateMiniPlayerPresenter();
                AppWindow.SetPresenter(mini);
                SizeMiniPlayer(mini);
                break;
            case WindowMode.FullScreen:
                AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
                break;
            default:
                if (_windowPresenter is not null)
                {
                    AppWindow.SetPresenter(_windowPresenter);
                }
                else
                {
                    AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
                }

                break;
        }

        // Also after mini player → full screen → window.
        if (wanted == WindowMode.Normal && _restoreBounds is { } bounds)
        {
            AppWindow.MoveAndResize(bounds);
            if (_restoreMaximized && AppWindow.Presenter is OverlappedPresenter restored)
            {
                restored.Maximize();
            }

            _restoreBounds = null;
        }

        // Only the mini player's top strip can move the small window; its caption buttons fit that strip.
        SetTitleBar(Player.IsMiniPlayer ? MiniTitleBar : AppTitleBar);
        AppWindow.TitleBar.PreferredHeightOption = Player.IsMiniPlayer ? TitleBarHeightOption.Standard : TitleBarHeightOption.Tall;
    }

    /// <summary>
    /// The mini player's window (#183): always on top, resizable between its limits, with only a close button.
    /// A normal window rather than Windows' compact overlay, which sets its own size limits.
    /// </summary>
    private static OverlappedPresenter CreateMiniPlayerPresenter()
    {
        var presenter = OverlappedPresenter.Create();
        presenter.IsAlwaysOnTop = true;
        presenter.IsMaximizable = false;
        presenter.IsMinimizable = false;
        presenter.IsResizable = true;
        return presenter;
    }

    /// <summary>
    /// Gives the mini player's client area, where the layout goes, its start size and limits (#222). The window's
    /// size also counts Windows 11's invisible resize borders, which took the cover's bottom margin, so the frame
    /// is measured and added. Not <c>ResizeClient</c>: it adds a caption the window, with its content in the
    /// title bar, doesn't have (23 px too high in CI).
    /// </summary>
    private void SizeMiniPlayer(OverlappedPresenter presenter)
    {
        var client = Scaled(MiniPlayerWidth, MiniPlayerHeight);
        AppWindow.Resize(client);
        var frameWidth = AppWindow.Size.Width - AppWindow.ClientSize.Width;
        var frameHeight = AppWindow.Size.Height - AppWindow.ClientSize.Height;
        AppWindow.Resize(new SizeInt32(client.Width + frameWidth, client.Height + frameHeight));

        // The limits apply to the whole window too.
        var minimum = Scaled(MiniPlayerMinWidth, MiniPlayerMinHeight);
        var maximum = Scaled(MiniPlayerMaxWidth, MiniPlayerMaxHeight);
        presenter.PreferredMinimumWidth = minimum.Width + frameWidth;
        presenter.PreferredMinimumHeight = minimum.Height + frameHeight;
        presenter.PreferredMaximumWidth = maximum.Width + frameWidth;
        presenter.PreferredMaximumHeight = maximum.Height + frameHeight;
    }

    /// <summary>
    /// Gives the normal window its smallest size (#241), again whenever its XamlRoot changes (size, display
    /// scale). Like the mini player's limits (#222), they apply to the whole window, so its frame (Windows 11's
    /// invisible resize borders) is measured and added; that works only while the normal window shows, not
    /// maximized, so a window that starts maximized gets them once it is restored.
    /// </summary>
    private void ApplyMinimumSize()
    {
        if (_windowPresenter is null || CurrentMode != WindowMode.Normal || _windowPresenter.State != OverlappedPresenterState.Restored)
        {
            return;
        }

        var minimum = Scaled(MinWindowWidth, MinWindowHeight);
        var frameWidth = AppWindow.Size.Width - AppWindow.ClientSize.Width;
        var frameHeight = AppWindow.Size.Height - AppWindow.ClientSize.Height;
        _windowPresenter.PreferredMinimumWidth = minimum.Width + frameWidth;
        _windowPresenter.PreferredMinimumHeight = minimum.Height + frameHeight;

        // A window from a smaller screen or an earlier size grows to the minimum at once.
        if (AppWindow.ClientSize.Width < minimum.Width || AppWindow.ClientSize.Height < minimum.Height)
        {
            AppWindow.Resize(new SizeInt32(
                Math.Max(AppWindow.Size.Width, minimum.Width + frameWidth),
                Math.Max(AppWindow.Size.Height, minimum.Height + frameHeight)));
        }
    }

    /// <summary>
    /// Opens the window with its saved place, size and maximized state (#272): on the screen it was on if that
    /// is still there, otherwise centred on the primary screen; see <see cref="WindowPlacement.Restore"/>.
    /// </summary>
    private void RestorePlacement(WindowSettings? saved)
    {
        if (saved is null || _windowPresenter is null)
        {
            return;
        }

        var bounds = WindowPlacement.Restore(saved, Screens(), MinWindowWidth, MinWindowHeight);
        AppWindow.MoveAndResize(new RectInt32(bounds.X, bounds.Y, bounds.Width, bounds.Height));

        // Noted before maximizing: un-maximizing gives this size back, and it is what closing saves.
        _placement.Observe(true, WindowShowState.Normal, bounds, WindowDpi());
        if (saved.IsMaximized)
        {
            _windowPresenter.Maximize();
        }
    }

    /// <summary>Notes the window's place and state; only the full window's count (see <see cref="WindowPlacement"/>).</summary>
    private void ObservePlacement()
    {
        var state = _windowPresenter?.State switch
        {
            OverlappedPresenterState.Maximized => WindowShowState.Maximized,
            OverlappedPresenterState.Minimized => WindowShowState.Minimized,
            _ => WindowShowState.Normal,
        };
        var bounds = new PixelRect(AppWindow.Position.X, AppWindow.Position.Y, AppWindow.Size.Width, AppWindow.Size.Height);
        _placement.Observe(CurrentMode == WindowMode.Normal, state, bounds, WindowDpi());
    }

    private int WindowDpi() => (int)GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));

    /// <summary>The screens' work areas and DPIs. By index: enumerating the list fails in some Windows App SDK versions.</summary>
    private static List<ScreenArea> Screens()
    {
        var areas = DisplayArea.FindAll();
        var screens = new List<ScreenArea>(areas.Count);
        for (var i = 0; i < areas.Count; i++)
        {
            var area = areas[i];
            var work = area.WorkArea;
            var monitor = Microsoft.UI.Win32Interop.GetMonitorFromDisplayId(area.DisplayId);
            var dpi = GetDpiForMonitor(monitor, 0, out var dpiX, out _) == 0 ? (int)dpiX : 96;
            screens.Add(new ScreenArea(new PixelRect(work.X, work.Y, work.Width, work.Height), dpi, area.IsPrimary));
        }

        return screens;
    }

    /// <summary>Effective pixels in the physical pixels the window APIs take.</summary>
    private SizeInt32 Scaled(int width, int height)
    {
        var scale = RootGrid.XamlRoot?.RasterizationScale ?? 1;
        return new SizeInt32((int)Math.Round(width * scale), (int)Math.Round(height * scale));
    }

    /// <summary>Mica when supported, Desktop Acrylic as fallback, otherwise the default solid background.</summary>
    private static SystemBackdrop? CreateBackdrop()
    {
        if (MicaController.IsSupported())
        {
            return new MicaBackdrop { Kind = MicaKind.Base };
        }

        return DesktopAcrylicController.IsSupported() ? new DesktopAcrylicBackdrop() : null;
    }
}

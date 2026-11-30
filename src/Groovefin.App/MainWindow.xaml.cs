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

/// <summary>
/// Shell window: Mica backdrop, title bar with search, navigation pane and content frame.
/// </summary>
internal sealed partial class MainWindow : Window
{
    /// <summary>
    /// The mini player's start size in effective pixels, of the client area: a 32 px drag strip, then the 96 px
    /// cover with 12 px margins and the text beside it.
    /// </summary>
    private const int MiniPlayerWidth = 420;

    /// <summary>How far the mini player's seek bar must move from the position to seek, as on the now playing bar.</summary>
    private const double MiniSeekThresholdSeconds = 0.5;
    private const int MiniPlayerHeight = 140;

    /// <summary>How far the mini player's client area can be resized (#183): from just the layout to where it still makes sense.</summary>
    private const int MiniPlayerMinWidth = 320;
    private const int MiniPlayerMinHeight = 140;
    private const int MiniPlayerMaxWidth = 720;
    private const int MiniPlayerMaxHeight = 200;

    /// <summary>
    /// The smallest normal window's client area in effective pixels (#241). The now playing bar needs about 815
    /// for its columns (200, the transport and seek bar, 340), and beside the 400 px queue or lyrics the page
    /// keeps about 412 with the navigation folded to 48.
    /// </summary>
    private const int MinWindowWidth = 860;
    private const int MinWindowHeight = 600;

    /// <summary>The drag data of a favourite playlist being moved in the pane (#306): its ID.</summary>
    private const string PlaylistMoveFormat = "Groovefin.FavouritePlaylist";
    /// <summary>How far the mouse moves with the button held before a favourite playlist's drag starts.</summary>
    private const double PlaylistDragThreshold = 4;
    private const string UpGlyph = "\uE74A";
    private const string DownGlyph = "\uE74B";
    private const string PlayGlyph = "\uE768";

    private readonly FrameNavigationService _navigation;
    private readonly FavouritePlaylists _favouritePlaylists;
    private readonly TrackDrag _trackDrag;
    private readonly QuickPlay _quickPlay;
    private readonly IStringResources _strings;
    private readonly ISettingsService _settings;
    private readonly ShortcutService _shortcuts;
    private readonly NotificationAreaIcon _tray;

    // Quit in the notification area icon's menu: closing then quits, also with "keep playing" on (#395).
    private bool _quitting;
    /// <summary>The navigation pane's section items by page key, and the separator after Home (#255).</summary>
    private readonly Dictionary<string, NavigationViewItem> _sectionItems;
    private readonly NavigationViewItemSeparator _homeSeparator;
    /// <summary>The favourite playlists' items by playlist ID, after their separator at the end of the pane (#297).</summary>
    private readonly Dictionary<string, NavigationViewItem> _playlistItems = new(StringComparer.Ordinal);
    /// <summary>Whether the pane shows names: the favourite playlists then show their cover beside them, else as their icon (#299).</summary>
    private bool _paneOpen = true;
    /// <summary>The favourite playlist being dragged to another place in the pane (#306), or <see langword="null"/>.</summary>
    private string? _movingPlaylistId;
    /// <summary>Where the left mouse button went down on a favourite playlist, until it moves far enough to drag (#308).</summary>
    private Windows.Foundation.Point? _playlistPressPoint;
    private readonly NavigationViewItemSeparator _playlistsSeparator = new();
    /// <summary>The normal window's presenter, set again when the mini or full-screen player closes.</summary>
    private readonly OverlappedPresenter? _windowPresenter;
    /// <summary>The full window's place and size, saved on closing for the next start (#272).</summary>
    private readonly WindowPlacement _placement = new();
    private RectInt32? _restoreBounds;
    private bool _restoreMaximized;

    public MainWindow(
        ShellViewModel viewModel,
        FrameNavigationService navigation,
        ThemeService themeService,
        ContentDialogService dialogs,
        QueueViewModel queue,
        SearchSuggestionsViewModel suggestions,
        LyricsViewModel lyrics,
        NowPlayingViewModel nowPlaying,
        StreamQualityMonitor streamQuality,
        PrivacyMode privacy,
        OfflineSwitch workOffline,
        FavouritePlaylists favouritePlaylists,
        TrackDrag trackDrag,
        QuickPlay quickPlay,
        IStringResources strings,
        ISettingsService settings,
        ShortcutService shortcuts)
    {
        _navigation = navigation;
        _shortcuts = shortcuts;
        _favouritePlaylists = favouritePlaylists;
        _trackDrag = trackDrag;
        _quickPlay = quickPlay;
        _strings = strings;
        ViewModel = viewModel;
        Queue = queue;
        Lyrics = lyrics;
        Player = nowPlaying;
        StreamQuality = streamQuality;
        Privacy = privacy;
        WorkOffline = workOffline;
        Suggestions = suggestions;
        InitializeComponent();

        _sectionItems = NavView.MenuItems.OfType<NavigationViewItem>().ToDictionary(item => (string)item.Tag, StringComparer.Ordinal);
        _homeSeparator = NavView.MenuItems.OfType<NavigationViewItemSeparator>().Single();
        ApplyNavigationLayout();
        favouritePlaylists.Items.CollectionChanged += (_, _) => ApplyNavigationLayout();

        _settings = settings;
        Title = new ResourceLoader().GetString("AppDisplayName");
        AppWindow.SetIcon(Path.Join(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        SystemBackdrop = CreateBackdrop();
        _windowPresenter = AppWindow.Presenter as OverlappedPresenter;

        // Where the window was last (#272), before it first shows, so it doesn't jump.
        RestorePlacement(settings.Current.Window);
        ObservePlacement();
        AppWindow.Changed += (_, args) =>
        {
            if (args.DidPositionChange || args.DidSizeChange || args.DidPresenterChange)
            {
                ObservePlacement();
            }
        };

        navigation.Initialize(ContentFrame);
        themeService.Attach(this);
        RootGrid.Loaded += (_, _) =>
        {
            dialogs.Attach(RootGrid.XamlRoot);
            ApplyMinimumSize();
            RootGrid.XamlRoot.Changed += (_, _) => ApplyMinimumSize();
        };

        // Also when a control under the pointer (a list, a button) has handled the press itself.
        RootGrid.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnRootPointerPressed), handledEventsToo: true);

        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        Closed += (_, _) => ViewModel.PropertyChanged -= OnViewModelPropertyChanged;

        // The full-screen and mini players switch the window's presenter; leaving them by other means
        // (Windows' own controls) closes them too.
        Player.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(NowPlayingViewModel.IsFullScreen) or nameof(NowPlayingViewModel.IsMiniPlayer))
            {
                ApplyPresenter();
                FitPanes();
            }
        };
        RootGrid.SizeChanged += (_, _) => FitPanes();
        AppWindow.Changed += (_, args) =>
        {
            if (args.DidPresenterChange)
            {
                Player.IsFullScreen = CurrentMode == WindowMode.FullScreen;
                Player.IsMiniPlayer = CurrentMode == WindowMode.MiniPlayer;
            }

            // Minimized with "minimize to tray": only the notification area icon stays.
            if (_tray is { IsVisible: true } && _settings.Current.Appearance.MinimizeToTray && AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized })
            {
                AppWindow.Hide();
            }
        };

        // Closing with "keep playing" on (#395): the window hides to the notification area and the music goes on.
        AppWindow.Closing += OnAppWindowClosing;

        // The optional notification area icon follows its setting.
        _tray = new NotificationAreaIcon(Player, Privacy, strings, Title, ShowFromTray, Quit);
        _tray.SetVisible(settings.Current.Appearance.ShowTrayIcon);
        settings.Changed += OnSettingsChanged;
        Closed += (_, _) =>
        {
            settings.Changed -= OnSettingsChanged;
            _tray.Dispose();

            // Before the app's shutdown flushes the settings.
            if (_placement.ToSettings() is { } placement)
            {
                settings.Update(s => s with { Window = placement });
            }
        };

        // The queue and the lyrics share the right side: opening one closes the other.
        Queue.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(QueueViewModel.IsOpen) && Queue.IsOpen)
            {
                Lyrics.IsOpen = false;
            }

            if (e.PropertyName == nameof(QueueViewModel.IsOpen))
            {
                FitPanes();
            }
        };
        Lyrics.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(LyricsViewModel.IsOpen) && Lyrics.IsOpen)
            {
                Queue.IsOpen = false;
            }

            if (e.PropertyName == nameof(LyricsViewModel.IsOpen))
            {
                FitPanes();
            }
        };

        ViewModel.Start();
        _ = favouritePlaylists.StartAsync();
    }

    public ShellViewModel ViewModel { get; }

    public QueueViewModel Queue { get; }

    public SearchSuggestionsViewModel Suggestions { get; }

    public LyricsViewModel Lyrics { get; }

    /// <summary>Gets the now playing state, also shown by the full-screen player. (The bar itself is named NowPlaying.)</summary>
    public NowPlayingViewModel Player { get; }

    /// <summary>Gets what plays, for the full-screen player (#397).</summary>
    public StreamQualityMonitor StreamQuality { get; }

    /// <summary>Gets privacy mode, which the title bar button next to the search box turns on and off (#234).</summary>
    public PrivacyMode Privacy { get; }

    /// <summary>Gets "Work offline", which the title bar button next to privacy mode turns on and off (#400).</summary>
    public OfflineSwitch WorkOffline { get; }

    private void OnSettingsChanged(object? sender, SettingsChangedEventArgs e) =>
        DispatcherQueue.TryEnqueue(() => _tray.SetVisible(_settings.Current.Appearance.ShowTrayIcon));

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

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetDpiForWindow(IntPtr window);

    /// <summary>MDT_EFFECTIVE_DPI (0): the DPI the screen's scaling setting gives.</summary>
    [DllImport("shcore.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);

    private void OnNotificationCloseButtonClick(InfoBar sender, object args)
    {
        if (sender.DataContext is AppNotification notification)
        {
            ViewModel.DismissNotificationCommand.Execute(notification);
        }
    }
}

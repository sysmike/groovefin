using CommunityToolkit.Mvvm.Messaging;
using Groovefin.App.Services;
using Groovefin.Core;
using Groovefin.Core.Api;
using Groovefin.Core.AudioOutput;
using Groovefin.Core.Discord;
using Groovefin.Core.Downloads;
using Groovefin.Core.Equalizer;
using Groovefin.Core.Favourites;
using Groovefin.Core.History;
using Groovefin.Core.Images;
using Groovefin.Core.JumpLists;
using Groovefin.Core.Menus;
using Groovefin.Core.Mixes;
using Groovefin.Core.Notifications;
using Groovefin.Core.Playback;
using Groovefin.Core.Privacy;
using Groovefin.Core.Queue;
using Groovefin.Core.Security;
using Groovefin.Core.Servers;
using Groovefin.Core.Services;
using Groovefin.Core.Session;
using Groovefin.Core.Settings;
using Groovefin.Core.Shortcuts;
using Groovefin.Core.Statistics;
using Groovefin.Core.Updates;
using Groovefin.Core.ViewModels;
using Groovefin.Jellyfin;
using Groovefin.Playback.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;
using Serilog.Events;

namespace Groovefin.App.Hosting;

/// <summary>
/// Composition root: builds the generic host with logging and all service registrations.
/// </summary>
internal static class AppHost
{
    public static IHost Build()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            ContentRootPath = AppContext.BaseDirectory,
        });

        builder.Services.AddSerilog(config => config
            .MinimumLevel.Information()
#if DEBUG
            .MinimumLevel.Debug()
#endif
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .MinimumLevel.Override("System.Net.Http", LogEventLevel.Warning)
            .Enrich.FromLogContext()
            .WriteTo.File(
                Path.Join(AppPaths.Logs, "groovefin-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 7,
                fileSizeLimitBytes: 10 * 1024 * 1024,
                rollOnFileSizeLimit: true,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}"));

        var version = AppVersion.FromAssembly(typeof(AppHost).Assembly);
        builder.Services.AddSingleton(version);

        // Jellyfin
        builder.Services.AddSingleton(DeviceIdentity.Create(version));
        builder.Services.AddGroovefinJellyfin();

        // Offline browsing (#335): the pages' library and playlist services answer from the downloads when the
        // server cannot be reached. The download manager keeps the server's own (ServerServices).
        var serverLibrary = Take<ILibraryService>(builder.Services);
        var serverPlaylists = Take<IPlaylistService>(builder.Services);
        builder.Services.AddSingleton(sp => new ServerServices(
            (ILibraryService)ActivatorUtilities.CreateInstance(sp, serverLibrary),
            (IPlaylistService)ActivatorUtilities.CreateInstance(sp, serverPlaylists)));
        builder.Services.AddSingleton<OfflineCatalog>();
        builder.Services.AddSingleton<OfflineMode>();
        builder.Services.AddSingleton<OfflineAnswers>();
        builder.Services.AddSingleton<ILibraryService>(sp =>
            ActivatorUtilities.CreateInstance<OfflineLibraryService>(sp, sp.GetRequiredService<ServerServices>().Library));
        builder.Services.AddSingleton<IPlaylistService>(sp =>
            ActivatorUtilities.CreateInstance<OfflinePlaylistService>(sp, sp.GetRequiredService<ServerServices>().Playlists));
        // Search too (#400): the downloads are searched when the server cannot be reached.
        var serverSearch = builder.Services.Single(d => d.ServiceType == typeof(ISearchService));
        builder.Services.Remove(serverSearch);
        builder.Services.AddSingleton<ISearchService>(sp => new OfflineSearchService(
            (ISearchService)(serverSearch.ImplementationFactory ?? throw new InvalidOperationException("ISearchService is not registered by a factory."))(sp),
            sp.GetRequiredService<OfflineAnswers>()));

        // Settings: settings.json next to the logs (LocalFolder when packaged, %LOCALAPPDATA%\Groovefin otherwise).
        builder.Services.AddSingleton(new SettingsStoreOptions(Path.Join(AppPaths.LocalData, "settings.json")));
        builder.Services.AddSingleton<ISettingsService, JsonSettingsService>();
        builder.Services.AddSingleton<ShortcutService>();

        // Image cache: Cache\Images in local app data, size limit from settings (applies immediately).
        builder.Services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<ISettingsService>();
            return new ImageCacheOptions(
                Path.Join(AppPaths.LocalData, "Cache", "Images"),
                () => settings.Current.Cache.ImageCacheSizeMegabytes * 1024L * 1024L);
        });
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<IImageCache, DiskImageCache>();
        builder.Services.AddSingleton<ICoverColours, CoverColourSource>();

        // Platform services
        builder.Services.AddSingleton<IDispatcher, DispatcherQueueDispatcher>();
        builder.Services.AddSingleton<IStringResources, ResourceStringProvider>();
        builder.Services.AddSingleton<INotificationService, NotificationService>();
        builder.Services.AddSingleton<IErrorReporter, ErrorReporter>();
        builder.Services.AddSingleton<FrameNavigationService>();
        builder.Services.AddSingleton<INavigationService>(sp => sp.GetRequiredService<FrameNavigationService>());
        builder.Services.AddSingleton<ThemeService>();
        builder.Services.AddSingleton<IThemeService>(sp => sp.GetRequiredService<ThemeService>());
        builder.Services.AddSingleton<ICredentialStore, PasswordVaultCredentialStore>();
        builder.Services.AddSingleton<ContentDialogService>();
        builder.Services.AddSingleton<IDialogService>(sp => sp.GetRequiredService<ContentDialogService>());
        builder.Services.AddSingleton<ILauncherService, LauncherService>();
        builder.Services.AddSingleton<IFolderPicker, WindowsFolderPicker>();
        builder.Services.AddSingleton<IStartupRegistration, WindowsStartupRegistration>();

        // Playback
        builder.Services.AddSingleton<MediaPlayerEngine>();
        builder.Services.AddSingleton<IPlaybackEngine>(sp => sp.GetRequiredService<MediaPlayerEngine>());
        builder.Services.AddSingleton<IAudioEqualizer>(sp => sp.GetRequiredService<MediaPlayerEngine>());
        builder.Services.AddSingleton<EqualizerSync>();
        builder.Services.AddSingleton<IAudioOutput>(sp => sp.GetRequiredService<MediaPlayerEngine>());
        builder.Services.AddSingleton<AudioOutputSync>();
        builder.Services.AddSingleton(_ => new QueueManager());
        // Songs Windows can't open as streams, converted by the server instead (#361, #453).
        builder.Services.AddSingleton<StreamConversions>();
        builder.Services.AddSingleton<Player>();
        builder.Services.AddSingleton<IPlayer>(sp => sp.GetRequiredService<Player>());
        // Privacy mode (#234): not saved, so it is off at every start.
        builder.Services.AddSingleton<PrivacyMode>();
        builder.Services.AddSingleton<PlaybackReporting>();
        // The plays behind "On repeat" (#251): a file per server and user.
        builder.Services.AddSingleton(new PlayHistoryStoreOptions(Path.Join(AppPaths.LocalData, "history")));
        builder.Services.AddSingleton<IPlayHistoryStore, JsonPlayHistoryStore>();
        builder.Services.AddSingleton<PlayHistory>();
        builder.Services.AddSingleton<IPlayLog>(sp => sp.GetRequiredService<PlayHistory>());
        builder.Services.AddSingleton<IListeningStatistics, ListeningStatistics>();
        // Offline downloads (#327): a folder per server and user, with its index; in local app data, or in the
        // folder chosen in Settings (#399).
        builder.Services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<ISettingsService>();
            return new DownloadStoreOptions(Path.Join(AppPaths.LocalData, "Downloads")) { ChosenFolder = () => settings.Current.Downloads.Folder };
        });
        builder.Services.AddSingleton<IDownloadStore, JsonDownloadStore>();
        builder.Services.AddSingleton<NetworkStatus>();
        // "Work offline" (#400): the app sees the PC's network through the switch, offline while it is on.
        builder.Services.AddSingleton(sp => new OfflineSwitch(sp.GetRequiredService<NetworkStatus>(), sp.GetRequiredService<ISettingsService>()));
        builder.Services.AddSingleton<INetworkStatus>(sp => sp.GetRequiredService<OfflineSwitch>());
        // At home or away, for the stream quality limits (#453): the server says which.
        builder.Services.AddSingleton<HomeNetwork>();
        builder.Services.AddSingleton<IHomeNetwork>(sp => sp.GetRequiredService<HomeNetwork>());
        builder.Services.AddSingleton(sp =>
        {
            var server = sp.GetRequiredService<ServerServices>();
            return ActivatorUtilities.CreateInstance<DownloadManager>(sp, server.Library, server.Playlists);
        });
        // The player plays downloaded songs from their files (#333).
        builder.Services.AddSingleton<IOfflineLibrary>(sp => sp.GetRequiredService<DownloadManager>());
        builder.Services.AddSingleton<IDownloadChoices>(sp => sp.GetRequiredService<DownloadManager>());
        // Offline, the image cache shows the covers kept with the downloads (#335).
        builder.Services.AddSingleton<IImageFallback>(sp => sp.GetRequiredService<DownloadManager>());
        builder.Services.AddSingleton<ISystemMediaControls, SystemMediaControls>();
        builder.Services.AddSingleton<SystemMediaControlsSync>();
        builder.Services.AddSingleton(new SessionStoreOptions(Path.Join(AppPaths.LocalData, "session.json")));
        builder.Services.AddSingleton<ISessionStore, JsonSessionStore>();
        builder.Services.AddSingleton<SessionPersistence>();
        builder.Services.AddSingleton<ITaskbar>(sp => new Win32Taskbar(
            WinRT.Interop.WindowNative.GetWindowHandle(sp.GetRequiredService<MainWindow>()),
            Path.Join(AppContext.BaseDirectory, "Assets", "Taskbar"),
            sp.GetRequiredService<IStringResources>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Win32Taskbar>>()));
        builder.Services.AddSingleton<TaskbarSync>();

        // The check for a newer release (#432): GitHub's public API, without a token. On by default; a switch in
        // Settings > About turns the daily check off. The Store updates its own copy (#67): that one never asks.
        builder.Services.AddSingleton<IReleaseSource>(sp => AppPaths.IsFromStore
            ? new StoreReleaseSource()
            : new GitHubReleaseSource(sp.GetRequiredService<AppVersion>()));
        builder.Services.AddSingleton<UpdateChecker>();

        // Discord status over the local pipe (no key, no network); off until the user turns it on.
        builder.Services.AddSingleton(DiscordApplication.Groovefin);
        builder.Services.AddSingleton<IDiscordConnection, DiscordIpcConnection>();
        builder.Services.AddSingleton<DiscordPresence>();
        builder.Services.AddSingleton<NowPlayingViewModel>();
        builder.Services.AddSingleton<QueueViewModel>();
        builder.Services.AddSingleton<LyricsViewModel>();
        builder.Services.AddSingleton<SearchSuggestionsViewModel>();
        builder.Services.AddSingleton<AddToPlaylist>();
        builder.Services.AddSingleton<IMessenger>(WeakReferenceMessenger.Default);
        builder.Services.AddSingleton<FavouritesService>();
        builder.Services.AddSingleton<FavouritePlaylists>();
        builder.Services.AddSingleton<InstantMix>();
        builder.Services.AddSingleton<TrackDrag>();
        builder.Services.AddSingleton<CurrentTrack>();
        builder.Services.AddSingleton<ContextMenus>();
        builder.Services.AddSingleton<QuickPlay>();
        builder.Services.AddSingleton<StreamQualityMonitor>();
        builder.Services.AddSingleton<SleepTimer>();
        builder.Services.AddSingleton<MixStore>();
        builder.Services.AddSingleton<MixBuilder>();
        builder.Services.AddSingleton<MixEditing>();
        builder.Services.AddSingleton<IMixEditor, MixEditorDialog>();
        builder.Services.AddSingleton<IJumpList, WindowsJumpList>();
        builder.Services.AddSingleton<JumpListSync>();
        builder.Services.AddSingleton<JumpListActions>();

        // Servers
        builder.Services.AddSingleton<IServerManager, ServerManager>();

        // ViewModels. The disposable page view models (Home, Albums, Artists, Songs, Servers) are not
        // registered: pages create them with App.CreateViewModel, so the container does not keep them (#147).
        builder.Services.AddSingleton<ShellViewModel>();
        builder.Services.AddTransient<SettingsViewModel>();
        builder.Services.AddTransient<AlbumDetailViewModel>();
        builder.Services.AddTransient<AlbumPreviewViewModel>();
        builder.Services.AddTransient<ArtistDetailViewModel>();
        builder.Services.AddTransient<SearchViewModel>();
        builder.Services.AddTransient<PlaylistsViewModel>();
        builder.Services.AddTransient<PlaylistDetailViewModel>();
        builder.Services.AddTransient<FavouritesViewModel>();
        builder.Services.AddTransient<OnRepeatViewModel>();
        builder.Services.AddTransient<MixViewModel>();
        builder.Services.AddTransient<StatisticsViewModel>();
        builder.Services.AddTransient<ListeningHistoryViewModel>();
        builder.Services.AddTransient<GenresViewModel>();
        builder.Services.AddTransient<GenreDetailViewModel>();
        builder.Services.AddTransient<FoldersViewModel>();
        builder.Services.AddTransient<SignInViewModel>();

        // Views
        builder.Services.AddSingleton<MainWindow>();

        return builder.Build();
    }

    /// <summary>Removes the registration of <typeparamref name="TService"/> and gives its implementation type, to wrap it.</summary>
    private static Type Take<TService>(IServiceCollection services)
    {
        var descriptor = services.Single(d => d.ServiceType == typeof(TService));
        services.Remove(descriptor);
        return descriptor.ImplementationType
            ?? throw new InvalidOperationException($"{typeof(TService).Name} is not registered by its type.");
    }
}

using Groovefin.Core.Playback;
using Microsoft.Extensions.Logging;
using Windows.Media;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Groovefin.Playback.Windows;

/// <summary>
/// <see cref="ISystemMediaControls"/> on the System Media Transport Controls of
/// <see cref="MediaPlayerEngine"/>'s player: media keys, the media flyout and the lock screen.
/// </summary>
/// <remarks>
/// Every call to the controls runs on the engine's <see cref="PlayerThread"/> (#483), queued from wherever it
/// comes: the position is set several times a second, and on the UI thread each call would wait in COM, where a
/// message posted to the window can be lost.
/// </remarks>
public sealed partial class SystemMediaControls : ISystemMediaControls, IDisposable
{
    private readonly PlayerThread _thread;
    private readonly ILogger<SystemMediaControls> _logger;

    /// <summary>Set by the player thread's first work for this class; only used there.</summary>
    private SystemMediaTransportControls? _controls;
    private int _displayVersion;

    public SystemMediaControls(MediaPlayerEngine engine, ILogger<SystemMediaControls> logger)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _logger = logger;
        _thread = engine.PlayerThread;
        _thread.Post(() =>
        {
            var controls = engine.TransportControls;
            controls.IsEnabled = true;
            controls.IsPlayEnabled = true;
            controls.IsPauseEnabled = true;
            controls.IsNextEnabled = true;
            controls.IsPreviousEnabled = true;
            controls.ButtonPressed += OnButtonPressed;
            _controls = controls;
        });
    }

    public event EventHandler<MediaControlsButtonEventArgs>? ButtonPressed;

    public void Dispose() => _thread.Post(() =>
    {
        if (_controls is { } controls)
        {
            controls.ButtonPressed -= OnButtonPressed;
        }
    });

    public void SetStatus(PlaybackState state)
    {
        var status = state switch
        {
            PlaybackState.Opening or PlaybackState.Buffering => MediaPlaybackStatus.Changing,
            PlaybackState.Playing => MediaPlaybackStatus.Playing,
            PlaybackState.Paused => MediaPlaybackStatus.Paused,
            _ => MediaPlaybackStatus.Closed,
        };
        _thread.Post(() =>
        {
            if (_controls is { } controls)
            {
                controls.PlaybackStatus = status;
            }
        });
    }

    public void SetTimeline(TimeSpan position, TimeSpan duration) => _thread.Post(() =>
        _controls?.UpdateTimelineProperties(new SystemMediaTransportControlsTimelineProperties
        {
            StartTime = TimeSpan.Zero,
            MinSeekTime = TimeSpan.Zero,
            Position = position,
            MaxSeekTime = duration,
            EndTime = duration,
        }));

    public async Task SetDisplayAsync(MediaControlsDisplay? display)
    {
        var version = Interlocked.Increment(ref _displayVersion);

        // Opened off the calling thread: even starting the file operation is a WinRT call.
        var thumbnail = display?.ArtworkPath is { } path ? await Task.Run(() => OpenArtworkAsync(path)).ConfigureAwait(false) : null;
        if (version != Volatile.Read(ref _displayVersion))
        {
            // A newer call replaced this one while the artwork was opened.
            return;
        }

        await _thread.RunAsync(() =>
        {
            if (_controls is not { } controls || version != Volatile.Read(ref _displayVersion))
            {
                return;
            }

            var updater = controls.DisplayUpdater;
            updater.ClearAll();
            if (display is not null)
            {
                updater.Type = MediaPlaybackType.Music;
                updater.MusicProperties.Title = display.Title;
                updater.MusicProperties.Artist = display.Artist;
                updater.MusicProperties.AlbumTitle = display.Album;
                updater.Thumbnail = thumbnail;
            }

            updater.Update();
        }).ConfigureAwait(false);
    }

    private async Task<RandomAccessStreamReference?> OpenArtworkAsync(string path)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path).AsTask().ConfigureAwait(false);
            return RandomAccessStreamReference.CreateFromFile(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Evicted from the cache meanwhile, or unreadable: show the track without a cover.
            LogArtworkFailed(ex);
            return null;
        }
    }

    private void OnButtonPressed(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs args)
    {
        MediaControlsButton? button = args.Button switch
        {
            SystemMediaTransportControlsButton.Play => MediaControlsButton.Play,
            SystemMediaTransportControlsButton.Pause => MediaControlsButton.Pause,
            SystemMediaTransportControlsButton.Next => MediaControlsButton.Next,
            SystemMediaTransportControlsButton.Previous => MediaControlsButton.Previous,
            _ => null,
        };

        if (button is { } pressed)
        {
            ButtonPressed?.Invoke(this, new MediaControlsButtonEventArgs(pressed));
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The cover for the media controls could not be opened")]
    private partial void LogArtworkFailed(Exception exception);
}

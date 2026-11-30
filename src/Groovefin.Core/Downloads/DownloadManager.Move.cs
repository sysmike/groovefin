using System.Collections.Concurrent;
using CommunityToolkit.Mvvm.Messaging;
using Groovefin.Core.Api;
using Groovefin.Core.Favourites;
using Groovefin.Core.Images;
using Groovefin.Core.Models;
using Groovefin.Core.Servers;
using Groovefin.Core.Services;
using Groovefin.Core.Settings;
using Microsoft.Extensions.Logging;

namespace Groovefin.Core.Downloads;

// Moving the downloads to another folder (#399).
public sealed partial class DownloadManager
{
    /// <summary>
    /// Moves every download to the folder chosen in Settings (#399), or to the app's local data for
    /// <see langword="null"/>, and saves the choice. Syncs wait meanwhile; nothing downloads again. Runs the
    /// copying on the thread pool and returns on the caller's context, which saves the setting.
    /// </summary>
    public async Task<DownloadMoveResult> MoveAsync(string? folder, IProgress<DownloadMoveProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        folder = string.IsNullOrWhiteSpace(folder) ? null : Path.GetFullPath(folder);
        lock (_gate)
        {
            if (_disposed || _moving)
            {
                return new DownloadMoveResult(DownloadMoveOutcome.Failed);
            }

            _moving = true;
        }

        try
        {
            await StopRunningAsync().ConfigureAwait(true);
            await _indexGate.WaitAsync(CancellationToken.None).ConfigureAwait(true);
            try
            {
                var root = _store.RootOf(folder);
                var result = await Task.Run(() => _store.MoveAsync(root, progress, cancellationToken), CancellationToken.None).ConfigureAwait(true);
                if (result.Outcome is DownloadMoveOutcome.Moved or DownloadMoveOutcome.Same)
                {
                    // The index stays as it is: the files keep their names.
                    _settings.Update(s => s with { Downloads = s.Downloads with { Folder = folder } });
                }

                return result;
            }
            finally
            {
                _indexGate.Release();
            }
        }
        finally
        {
            lock (_gate)
            {
                _moving = false;
            }

            Publish(_client.Connection?.UserDataKey, _store.IsAvailable ? _stopped : DownloadStop.FolderMissing);
            SyncSoon();
        }
    }
}

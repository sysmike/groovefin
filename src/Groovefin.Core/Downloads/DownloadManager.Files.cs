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

// One song's file: the download (resumed from its part), and the clean-ups after it (#362, #363).
public sealed partial class DownloadManager
{
    /// <summary>Downloads one song; <see langword="false"/> when the server could not be reached, which stops the sync.</summary>
    private async Task<bool> DownloadAsync(string key, DownloadIndex index, Track track, TrackFile? serverFile, DownloadFormat format, CancellationToken cancellationToken)
    {
        // The index keeps the chosen format; an original Windows cannot play arrives as AAC (#362).
        var source = format.For(serverFile);
        var folder = _store.FolderOf(key);
        var part = Path.Join(folder, PartName(track.Id, source, serverFile));
        _current[track.Id] = track.Name;
        Publish(key, DownloadStop.None);
        try
        {
            Directory.CreateDirectory(folder);
            var offset = source.Kind == DownloadFormatKind.Original && File.Exists(part) ? new FileInfo(part).Length : 0;
            if (offset > 0 && serverFile is not null && offset >= serverFile.Size)
            {
                // As long as the server's file or longer: nothing is left to resume, and the server would answer 416.
                offset = 0;
            }

            using var response = await OpenAsync(track.Id, source, offset, part, cancellationToken).ConfigureAwait(false);
            var resumed = offset > 0 && response.Resumed;
            await using (var file = new FileStream(part, resumed ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await CopyAsync(response.Content, file, cancellationToken).ConfigureAwait(false);
            }

            var size = new FileInfo(part).Length;
            if (response.Length is { } length && size != (resumed ? offset : 0) + length)
            {
                // The .part stays: the next try resumes it.
                throw new IOException($"The download ended after {size} bytes.");
            }

            if (TryCompact(part, out var compactedSize) && compactedSize is { } newSize)
            {
                size = newSize;
            }

            var fileName = track.Id + (IsMp4Named(response.Extension, part) ? Mp4Extension : response.Extension);
            File.Move(part, Path.Join(folder, fileName), overwrite: true);
            await _indexGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (index.Tracks.TryGetValue(track.Id, out var old) && !string.Equals(old.FileName, fileName, StringComparison.OrdinalIgnoreCase))
                {
                    TryDelete(Path.Join(folder, old.FileName));
                }

                lock (_indexLock)
                {
                    index.Tracks[track.Id] = new DownloadedTrack
                    {
                        Track = track,
                        FileName = fileName,
                        Size = size,
                        Format = format.Key,
                        DownloadedAt = _time.GetUtcNow(),
                        FileVersion = serverFile?.Mark,
                    };
                }

                _unsaved++;
                await SaveIndexUnderGateAsync(key, index, onlyWhenDue: true).ConfigureAwait(false);
            }
            finally
            {
                _indexGate.Release();
            }

            _failures.TryRemove(track.Id, out _);
            LogDownloaded(track.Id, size);
            return true;
        }
        catch (JellyfinException ex) when (ex.StatusCode is null)
        {
            // Not the song's fault: it is not counted, and the next sync tries again.
            LogUnreachable(ex, track.Id);
            return false;
        }
        catch (Exception ex) when (ex is JellyfinException or IOException or UnauthorizedAccessException or HttpRequestException)
        {
            var reason = ex is JellyfinException { StatusCode: { } status } ? $"HTTP {(int)status}" : ex.Message;
            var failure = _failures.AddOrUpdate(
                track.Id,
                _ => new DownloadFailure(track.Id, track.Name, reason, 1),
                (_, previous) => previous with { Reason = reason, Attempts = previous.Attempts + 1 });
            LogDownloadFailed(ex, track.Id, failure.Attempts);
            return true;
        }
        finally
        {
            _current.TryRemove(track.Id, out _);
            Publish(key, DownloadStop.None);
        }
    }

    /// <summary>
    /// The name of a song's unfinished download (#427): <c>{id}.{tag}.part</c>, the tag a hash of the format and of
    /// the server's file (<see cref="TrackFile.Mark"/>). Only a part file of the same name is resumed, so bytes of
    /// another format or of a replaced file never end up in one song.
    /// </summary>
    private static string PartName(string trackId, DownloadFormat source, TrackFile? serverFile)
    {
        var tag = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{source.Key}|{serverFile?.Mark}"));
        return $"{trackId}.{Convert.ToHexStringLower(tag, 0, 4)}{PartExtension}";
    }

    /// <summary>
    /// Opens the song at <paramref name="offset"/>. A server that has nothing from there on (HTTP 416: the part
    /// file is complete, or not of this file) is asked for the whole file, which replaces the part file (#427).
    /// </summary>
    private async Task<DownloadResponse> OpenAsync(string trackId, DownloadFormat source, long offset, string part, CancellationToken cancellationToken)
    {
        try
        {
            return await _source.OpenAsync(trackId, source, offset, cancellationToken).ConfigureAwait(false);
        }
        catch (JellyfinException ex) when (offset > 0 && ex.StatusCode == System.Net.HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            LogPartDiscarded(trackId, offset);
            TryDelete(part);
            return await _source.OpenAsync(trackId, source, 0, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Copies the download; one that receives nothing for <see cref="IdleTimeout"/> fails.</summary>
    private static async Task CopyAsync(Stream from, Stream to, CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        while (true)
        {
            idle.CancelAfter(IdleTimeout);
            int read;
            try
            {
                read = await from.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new IOException("The download received nothing for a minute.");
            }

            if (read == 0)
            {
                return;
            }

            await to.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Moves the audio of a downloaded FLAC file to the front when it starts far in (<see cref="FlacMetadata"/>,
    /// #365). A file that is gone needs nothing; one in use is tried again at the next sync.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="size">The file's new size when it was rewritten.</param>
    /// <returns>Whether the file is done.</returns>
    private bool TryCompact(string path, out long? size)
    {
        size = null;
        try
        {
            size = FlacMetadata.Compact(path);
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogCompactFailed(ex, Path.GetFileName(path));
            return false;
        }
    }

    /// <summary>
    /// Whether a file named <c>.aac</c> is an MP4 file (its first box is <c>ftyp</c>): the server sends an AAC file
    /// within the bitrate as it is, often an <c>.m4a</c>. Windows reads a <c>.aac</c> as a raw AAC stream and
    /// cannot play it (#362).
    /// </summary>
    private static bool IsMp4Named(string extensionOrName, string path)
    {
        if (!extensionOrName.EndsWith(AacExtension, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            Span<byte> head = stackalloc byte[8];
            using var stream = File.OpenRead(path);
            return stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) == head.Length && head[4..].SequenceEqual("ftyp"u8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Gives an MP4 file named <c>.aac</c> the <c>.m4a</c> it needs (#362); in use, the next sync tries again.</summary>
    private DownloadedTrack TryRename(string folder, DownloadedTrack downloaded, ref bool failed)
    {
        var fileName = Path.ChangeExtension(downloaded.FileName, Mp4Extension);
        try
        {
            File.Move(Path.Join(folder, downloaded.FileName), Path.Join(folder, fileName), overwrite: true);
            return downloaded with { FileName = fileName };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogRenameFailed(ex, downloaded.FileName);
            failed = true;
            return downloaded;
        }
    }

    private void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // In use or locked: the next sync deletes it.
            LogDeleteFailed(ex, Path.GetFileName(path));
        }
    }
}

using System.Collections.Concurrent;

namespace Groovefin.Playback.Windows;

/// <summary>
/// The one thread that calls MediaPlayer and the System Media Transport Controls (#483). The UI thread only
/// queues work here and never waits for it: a synchronous WinRT call on the UI thread waits in COM, and that
/// wait can take a message posted to the window off its queue without dispatching it (a close request, for
/// one). The work runs in the order it was queued, on a multithreaded-apartment thread, which needs no message
/// loop.
/// </summary>
internal sealed class PlayerThread : IDisposable
{
    private readonly BlockingCollection<Action> _work = [];
    private readonly Thread _thread;
    private readonly Action<Exception> _failed;

    /// <summary>Starts the thread, which runs what is queued until <see cref="Complete"/>.</summary>
    /// <param name="failed">Told about an exception that work threw; the thread goes on with the next.</param>
    public PlayerThread(Action<Exception> failed)
    {
        _failed = failed;
        _thread = new Thread(Run) { IsBackground = true, Name = "Groovefin player" };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    /// <summary>Gets a value indicating whether the caller runs on this thread.</summary>
    public bool IsCurrent => Environment.CurrentManagedThreadId == _thread.ManagedThreadId;

    /// <summary>Queues <paramref name="action"/>. Returns <see langword="false"/> once the thread has ended.</summary>
    public bool Post(Action action)
    {
        try
        {
            _work.Add(action);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // Completed, or disposed after that: a late event of a player that is closing.
            return false;
        }
    }

    /// <summary>Queues <paramref name="action"/>; the task ends when it has run, with what it threw.</summary>
    public Task RunAsync(Action action)
    {
        // The task keeps what the action throws. Its continuations never run on this thread.
        var work = new Task(action, TaskCreationOptions.RunContinuationsAsynchronously);
        return Post(work.RunSynchronously) ? work : Task.FromCanceled(new CancellationToken(canceled: true));
    }

    /// <summary>
    /// Runs what is queued, then ends the thread. Waits at most <paramref name="timeout"/>: this is the one wait
    /// for the thread, when the app shuts down.
    /// </summary>
    public void Complete(TimeSpan timeout)
    {
        _work.CompleteAdding();
        if (!IsCurrent)
        {
            _thread.Join(timeout);
        }
    }

    public void Dispose()
    {
        Complete(TimeSpan.FromSeconds(5));

        // A thread still in a call after the wait keeps its queue; the process ends it.
        if (!_thread.IsAlive)
        {
            _work.Dispose();
        }
    }

    private void Run()
    {
        foreach (var action in _work.GetConsumingEnumerable())
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                _failed(ex);
            }
        }
    }
}

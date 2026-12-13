namespace OpenCfDrive.Core.CloudFiles;

/// <summary>
/// Lists a folder again right after an upload into it ends, so what the
/// upload changed on the server shows here then, and not only once all of
/// the run's uploads have ended and the background sync lists its folders.
/// One such change: rclone's temporary file of an upload
/// (<c>name.xxxxxxxx.partial</c>, on SFTP, FTP, SMB and other remotes where
/// rclone uploads under another name and renames at the end), shown here if
/// the folder was listed while the file was on its way, is gone from the
/// server when its upload ends, and its placeholder goes with the next
/// listing. A listing is cheap; still, a
/// folder is listed at most once a <see cref="Gap"/>: uploads that end close
/// together share one, which starts after the last of them ended.
/// </summary>
internal sealed class FolderRelister : IAsyncDisposable
{
    /// <summary>The shortest time between two listings of one folder.</summary>
    public static readonly TimeSpan DefaultGap = TimeSpan.FromSeconds(1);

    private readonly Func<string, CancellationToken, Task> _list;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private readonly Dictionary<string, Folder> _folders = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="list">Lists a folder and applies what changed; reports its own failures.</param>
    public FolderRelister(Func<string, CancellationToken, Task> list, TimeSpan? gap = null, TimeProvider? time = null)
    {
        _list = list;
        Gap = gap ?? DefaultGap;
        _time = time ?? TimeProvider.System;
    }

    public TimeSpan Gap { get; }

    /// <summary>
    /// The folder is listed once more, by a listing that starts after this
    /// call: at once, or a <see cref="Gap"/> after its last listing began.
    /// </summary>
    public void Request(string folder)
    {
        lock (_gate)
        {
            if (_stop.IsCancellationRequested)
            {
                return;
            }

            Forget();
            if (!_folders.TryGetValue(folder, out var state))
            {
                _folders[folder] = state = new Folder();
            }

            state.Again = true;
            state.Running ??= Task.Run(() => RunAsync(folder, state));
        }
    }

    /// <summary>Completes when the folder has no listing running or waiting (tests).</summary>
    internal Task Settled(string folder)
    {
        lock (_gate)
        {
            return _folders.TryGetValue(folder, out var state) ? state.Running ?? Task.CompletedTask : Task.CompletedTask;
        }
    }

    /// <summary>Lists the folder while it was asked for again since its last listing began.</summary>
    private async Task RunAsync(string folder, Folder state)
    {
        var token = _stop.Token;
        while (true)
        {
            TimeSpan wait;
            lock (_gate)
            {
                if (!state.Again || token.IsCancellationRequested)
                {
                    state.Running = null;
                    return;
                }

                wait = state.LastStart + Gap - _time.GetUtcNow();
            }

            try
            {
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, _time, token).ConfigureAwait(false);
                }

                lock (_gate)
                {
                    // What was asked for until now, this listing takes.
                    state.Again = false;
                    state.LastStart = _time.GetUtcNow();
                }

                await _list(folder, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                lock (_gate)
                {
                    state.Running = null;
                }

                return;
            }
            catch (Exception)
            {
                // Reported by the listing itself; the background sync lists
                // the folder anyway.
            }
        }
    }

    /// <summary>Folders with nothing running whose gap has passed: nothing to keep of them.</summary>
    private void Forget()
    {
        var now = _time.GetUtcNow();
        foreach (var (folder, state) in _folders.Where(f => f.Value.Running is null && f.Value.LastStart + Gap <= now).ToList())
        {
            _folders.Remove(folder);
        }
    }

    /// <summary>
    /// No more listings; waits for those running to stop. Can be called again
    /// (the source has no timer, so it is not disposed).
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        Task[] running;
        lock (_gate)
        {
            _stop.Cancel();
            running = _folders.Values.Select(f => f.Running).OfType<Task>().ToArray();
        }

        await Task.WhenAll(running).ConfigureAwait(false);
    }

    private sealed class Folder
    {
        /// <summary>When its last listing began.</summary>
        public DateTimeOffset LastStart = DateTimeOffset.MinValue;

        /// <summary>Asked for since its last listing began.</summary>
        public bool Again;

        /// <summary>The loop listing it, while there is one.</summary>
        public Task? Running;
    }
}

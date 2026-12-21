using OpenCfDrive.Core.Backends;

namespace OpenCfDrive.Core.CloudFiles;

// One binding per CF connection. A callback queued on an old connection
// can never resolve against a later source, even for the same path.
public sealed class NativeEpoch : IRangeSource, IDisposable
{
    private readonly object _gate = new();
    private Generation? _current;
    private bool _disposed;

    public NativeEpoch(IRangeSource source) => _current = new(source);

    internal sealed class Generation(IRangeSource source) : IRangeSource
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly object _gate = new();
        private bool _closed;
        private int _callbacks;
        private TaskCompletionSource? _idle;
        private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Stop()
        {
            lock (_gate)
            {
                if (_closed) return;
                _closed = true;
                if (_callbacks == 0) _drained.TrySetResult();
            }
            _stop.Cancel();
        }

        internal Task Drain => _drained.Task;

        // CfExecute may wake the file reader before the callback commits
        // its receipt. Wait for that receipt without retiring the reader.
        internal Task WaitForIdle(CancellationToken token)
        {
            lock (_gate)
            {
                if (_closed) throw new IOException("Read generation retired.");
                if (_callbacks == 0) return Task.CompletedTask;
                _idle ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                return _idle.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
            }
        }

        internal IDisposable Enter()
        {
            lock (_gate)
            {
                if (_closed) throw new IOException("Read generation retired.");
                _callbacks++;
                return new Lease(this);
            }
        }

        private sealed class Lease(Generation owner) : IDisposable
        {
            private int _done;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _done, 1) != 0) return;
                lock (owner._gate)
                {
                    if (--owner._callbacks != 0) return;
                    owner._idle?.TrySetResult();
                    owner._idle = null;
                    if (owner._closed) owner._drained.TrySetResult();
                }
            }
        }

        // Serialize the last validity check with retirement, not just the HTTP fetch.
        internal void Deliver(Action transfer)
        {
            lock (_gate)
            {
                if (_closed) throw new IOException("Read generation retired.");
                transfer();
            }
        }

        public async Task<Stream> OpenRangeAsync(string path, long offset, long length,
            CancellationToken cancellationToken = default)
        {
            using var lease = Enter();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
            var stream = await source.OpenRangeAsync(path, offset, length, linked.Token).ConfigureAwait(false);
            if (!linked.IsCancellationRequested) return stream;
            await stream.DisposeAsync().ConfigureAwait(false);
            throw new OperationCanceledException(linked.Token);
        }
    }

    internal Generation Capture()
    {
        lock (_gate) return _current ?? throw new IOException("No active read generation.");
    }

    public Task<Stream> OpenRangeAsync(string path, long offset, long length, CancellationToken cancellationToken = default)
        => Capture().OpenRangeAsync(path, offset, length, cancellationToken);

    private Generation? _retiring;
    public void Retire()
    {
        Generation? old;
        lock (_gate)
        {
            old = _retiring ??= _current;
            _current = null;
        }
        old?.Stop();
    }

    public async Task DrainAsync(CancellationToken token)
    {
        Retire();
        Task? drain;
        lock (_gate) drain = _retiring?.Drain;
        if (drain != null) await drain.WaitAsync(token).ConfigureAwait(false);
    }

    public void Replace(IRangeSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        lock (_gate)
        {
            if (_disposed || _current != null || _retiring?.Drain.IsCompletedSuccessfully != true)
                throw new InvalidOperationException("Drain the prior generation first.");
            _current = new(source);
            _retiring = null;
        }
    }

    public void Dispose()
    {
        lock (_gate) _disposed = true;
        Retire();
    }
}

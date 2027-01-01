using System.Buffers;
using System.Security.Cryptography;

namespace OpenCfDrive.Core.Backends;

// A reader never reopens the backing object by name. For an adopted peer,
// lifetime holds all identity and sharing locks from verification to close.
// For a scratch object, the version owner controls the lifetime and each
// delivered block is checked against a local digest of the verified response.
internal sealed class VerifiedSlice : Stream
{
    internal const int PageSize = 64 * 1024;
    private readonly FileStream _file;
    private readonly long _start, _length, _size;
    private readonly byte[]? _pages;
    private readonly Action? _invalidate;
    private readonly Action<int>? _hit;
    private IDisposable? _lifetime;
    private long _at;
    private volatile bool _closed;

    private VerifiedSlice(FileStream file, long start, long count, long size,
        IDisposable? lifetime, byte[]? pages, Action? invalidate, Action<int>? hit)
    {
        if (!file.CanRead || start < 0 || count < 0 || start > size - count || size < 0 ||
            pages != null && pages.LongLength != ((size + PageSize - 1) / PageSize) * SHA256.HashSizeInBytes)
            throw new IOException("Invalid verified range.");
        _file = file;
        _start = start;
        _length = count;
        _size = size;
        _lifetime = lifetime;
        _pages = pages;
        _invalidate = invalidate;
        _hit = hit;
    }

    internal static Stream Hold(FileStream verified, IDisposable lifetime, long start, long length)
    {
        if (verified.CanWrite) throw new IOException("A read lock is required.");
        return new VerifiedSlice(verified, start, length, verified.Length, lifetime, null, null, null);
    }

    internal static Stream Cached(FileStream file, long start, long length, long size, byte[] pages,
        Action invalidate, Action<int>? hit) => new VerifiedSlice(file, start, length, size, null, pages, invalidate, hit);

    public override bool CanRead => !_closed && _file.CanRead;
    public override bool CanSeek => CanRead;
    public override bool CanWrite => false;
    public override long Length => _length;
    public override long Position { get => _at; set => Seek(value, SeekOrigin.Begin); }
    private static IOException Invalid() => new("Verified range unavailable.");

    public override long Seek(long offset, SeekOrigin origin)
    {
        if (!CanRead) throw Invalid();
        var basis = origin switch
        {
            SeekOrigin.Begin => 0, SeekOrigin.Current => _at, SeekOrigin.End => _length, _ => throw Invalid()
        };
        if (offset < -basis || offset > _length - basis) throw Invalid();
        return _at = basis + offset;
    }

    private int Limit(int length)
    {
        if (!CanRead) throw Invalid();
        return (int)Math.Min(length, _length - _at);
    }

    // Return at most one page per call. The caller loops for larger spans.
    // No byte from a truncated or corrupt page reaches caller-owned memory.
    private async ValueTask<int> Fill(byte[] staging, int length, bool asyncRead, CancellationToken token)
    {
        var at = _start + _at;
        int skip = _pages == null ? 0 : (int)(at % PageSize);
        long first = at - skip;
        int need = (int)Math.Min(PageSize, _pages == null ? length : _size - first);
        try
        {
            var handle = _file.SafeFileHandle;
            if (RandomAccess.GetLength(handle) != _size) throw Invalid();
            for (int got = 0; got < need;)
            {
                int n = asyncRead
                    ? await RandomAccess.ReadAsync(handle, staging.AsMemory(got, need - got), first + got, token).ConfigureAwait(false)
                    : RandomAccess.Read(handle, staging.AsSpan(got, need - got), first + got);
                if (n == 0) throw Invalid();
                got += n;
            }
            if (_pages != null)
            {
                Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
                SHA256.HashData(staging.AsSpan(0, need), hash);
                if (!hash.SequenceEqual(_pages.AsSpan(checked((int)(first / PageSize * hash.Length)), hash.Length)))
                    throw Invalid();
            }
            token.ThrowIfCancellationRequested();
            if (!CanRead) throw Invalid();
            return Math.Min(need - skip, length);
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException)
        {
            _invalidate?.Invoke();
            throw Invalid();
        }
    }

    private int Deliver(byte[] staging, Span<byte> buffer, int n)
    {
        if (!CanRead) throw Invalid();
        int skip = _pages == null ? 0 : (int)((_start + _at) % PageSize);
        staging.AsSpan(skip, n).CopyTo(buffer);
        _at += n;
        _hit?.Invoke(n);
        return n;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        int length = Limit(buffer.Length);
        if (length == 0) return 0;
        var staging = ArrayPool<byte>.Shared.Rent(PageSize);
        try
        {
            int n = Fill(staging, length, false, default).GetAwaiter().GetResult();
            return Deliver(staging, buffer, n);
        }
        finally { ArrayPool<byte>.Shared.Return(staging, clearArray: true); }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        int length = Limit(buffer.Length);
        if (length == 0) return 0;
        var staging = ArrayPool<byte>.Shared.Rent(PageSize);
        try
        {
            int n = await Fill(staging, length, true, token).ConfigureAwait(false);
            return Deliver(staging, buffer.Span, n);
        }
        finally { ArrayPool<byte>.Shared.Return(staging, clearArray: true); }
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int length) => throw new NotSupportedException();
    protected override void Dispose(bool disposing)
    {
        _closed = true;
        if (disposing) Interlocked.Exchange(ref _lifetime, null)?.Dispose();
        base.Dispose(disposing);
    }
}

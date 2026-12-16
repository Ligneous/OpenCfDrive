using System.Text.Json.Serialization;

namespace OpenCfDrive.Core.Control;

public enum TransferKind
{
    Upload,
    Download,

    // A presentation row in the flyout only. Never submitted as a transfer.
    Activity,
}

public enum TransferState
{
    Active,
    Done,
    Failed,

    /// <summary>Not sent yet: another program holds it open.</summary>
    Waiting,
}

/// <summary>One file on its way to or from the server, or that was lately.</summary>
/// <param name="Path">In the drive, with forward slashes.</param>
/// <param name="Bytes">How much of it is there; null when it is not known (an upload rclone is sent as a stream).</param>
/// <param name="Speed">Bytes per second, or null.</param>
/// <param name="Time">When it started, or ended.</param>
/// <param name="Problem">Why it failed, in one line.</param>
/// <param name="RetryAt">When one that failed is sent again.</param>
public sealed record Transfer(
    long Id,
    TransferKind Kind,
    string Path,
    long Size,
    TransferState State,
    DateTimeOffset Time,
    long? Bytes = null,
    double? Speed = null,
    string? Problem = null,
    DateTimeOffset? RetryAt = null)
{
    [JsonIgnore]
    public ActivityEvent? Activity { get; init; }

    [JsonIgnore]
    internal string? OperationId { get; init; }

    [JsonIgnore]
    internal long? Received { get; init; }

    // Done means bytes were sent. Preserve the independent verification
    // outcome across both the existing IPC contract and the recent cache.
    [JsonIgnore]
    public bool VerificationPending => State == TransferState.Done && Problem != null;

    /// <summary>The file's name.</summary>
    [JsonIgnore]
    public string Name => Path[(Path.LastIndexOf('/') + 1)..];

    /// <summary>The folder it is in, or "" at the top.</summary>
    [JsonIgnore]
    public string Folder => Path.LastIndexOf('/') is >= 0 and var slash ? Path[..slash] : "";
}

/// <summary>What is on its way now, oldest first, and what was lately, newest first.</summary>
public sealed record TransferList(IReadOnlyList<Transfer> Active, IReadOnlyList<Transfer> Recent)
{
    public IReadOnlyList<ActivityEvent>? History { get; init; }
    public static TransferList Empty { get; } = new([], []);
}

/// <summary>
/// Keeps what the drive sends and downloads, file by file, for the app's
/// window at the notification area: what is on its way, and the last
/// <see cref="Capacity"/> that ended, as OneDrive's shows them. A file that
/// comes again takes its earlier line's place.
/// </summary>
public sealed class TransferLog
{
    public const int Capacity = 50;

    private readonly object _gate = new();
    private readonly List<Transfer> _active = [];
    private readonly List<Transfer> _recent = [];
    private readonly Dictionary<long, long> _received = [];
    private readonly Action<Transfer>? _ended;
    private readonly Action<Transfer>? _removed;
    private readonly TimeProvider _time;
    private long _lastId;

    /// <param name="earlier">What ended before this run, newest first.</param>
    /// <param name="ended">Told each one that ends, to keep it.</param>
    /// <param name="removed">Told each one that is no longer to be kept.</param>
    public TransferLog(IEnumerable<Transfer>? earlier = null, Action<Transfer>? ended = null, TimeProvider? time = null, Action<Transfer>? removed = null)
    {
        _removed = removed;
        _recent.AddRange((earlier ?? []).Take(Capacity));
        _lastId = _recent.Count == 0 ? 0 : _recent.Max(t => t.Id);
        _ended = ended;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>A file is on its way; the number is for what follows about it.</summary>
    public long Begin(TransferKind kind, string path, long size)
    {
        lock (_gate)
        {
            // A download can come in several parts: one line.
            if (_active.FirstOrDefault(t => Same(t, kind, path)) is { } running)
            {
                return running.Id;
            }

            var id = ++_lastId;
            _active.Add(new Transfer(id, kind, path, size, TransferState.Active, _time.GetUtcNow(), kind == TransferKind.Download ? 0 : null));
            return id;
        }
    }

    /// <param name="bytes">How much of the file is there.</param>
    /// <param name="received">How much of it came since the last time, where that tells the speed: a download may start anywhere in the file.</param>
    public void Progress(long id, long bytes, double? speed = null, long? size = null, long received = 0)
    {
        lock (_gate)
        {
            var at = _active.FindIndex(t => t.Id == id);
            if (at >= 0)
            {
                var elapsed = (_time.GetUtcNow() - _active[at].Time).TotalSeconds;
                var sofar = _received[id] = _received.GetValueOrDefault(id) + received;
                _active[at] = _active[at] with
                {
                    Bytes = bytes,
                    Speed = speed ?? (elapsed > 0.5 ? sofar / elapsed : null),
                    Size = size ?? _active[at].Size,
                };
            }
        }
    }

    internal void BindOperation(long id, string operationId)
    {
        lock (_gate)
        {
            var at = _active.FindIndex(t => t.Id == id);
            if (at >= 0) _active[at] = _active[at] with { OperationId = operationId };
        }
    }

    public void Done(long id) => End(id, TransferState.Done, null);

    internal void SentUnverified(long id) => End(id, TransferState.Done, "Upload verification pending");

    public void Failed(long id, string problem) => End(id, TransferState.Failed, problem);

    /// <summary>
    /// An upload that did not arrive, and what comes of it: when it is sent
    /// again, or that it waits for a program. Its line, or a new one when it
    /// failed before it was on its way.
    /// </summary>
    public void NotSent(string path, long size, TransferState state, string? problem, DateTimeOffset? retryAt)
    {
        Transfer line;
        lock (_gate)
        {
            _active.RemoveAll(t => Same(t, TransferKind.Upload, path));
            var before = _recent.FirstOrDefault(t => Same(t, TransferKind.Upload, path));
            line = new Transfer(
                before is { State: TransferState.Failed or TransferState.Waiting } ? before.Id : ++_lastId,
                TransferKind.Upload, path, size, state, _time.GetUtcNow(), null, null, problem, retryAt);
            _recent.RemoveAll(t => Same(t, TransferKind.Upload, path));
            Keep(line);
        }

        _ended?.Invoke(line);
    }

    /// <summary>
    /// What was not sent is no longer to be: it was deleted here, or there was
    /// nothing to send after all.
    /// </summary>
    /// <param name="what">Told each path, in the drive, of an upload that failed or waits.</param>
    public void RemoveNotSent(Func<string, bool> what)
    {
        List<Transfer> gone;
        lock (_gate)
        {
            gone = _recent.Where(t => IsNotSent(t) && what(t.Path)).ToList();
            _recent.RemoveAll(gone.Contains);
        }

        gone.ForEach(t => _removed?.Invoke(t));
    }

    /// <summary>It is not sent again by itself: no more than why it failed is said.</summary>
    public void NoMoreTries(string path)
    {
        lock (_gate)
        {
            var at = _recent.FindIndex(t => IsNotSent(t) && Same(t, TransferKind.Upload, path));
            if (at >= 0)
            {
                _recent[at] = _recent[at] with { RetryAt = null };
            }
        }
    }

    private static bool IsNotSent(Transfer transfer) =>
        transfer is { Kind: TransferKind.Upload, State: TransferState.Failed or TransferState.Waiting };

    /// <summary>Nothing to tell: it waits (offline), or there was nothing to send after all.</summary>
    public void Drop(long id)
    {
        lock (_gate)
        {
            _active.RemoveAll(t => t.Id == id);
            _received.Remove(id);
        }
    }

    public TransferList Now()
    {
        lock (_gate)
        {
            return new TransferList(_active.ToList(), _recent.ToList());
        }
    }

    private void End(long id, TransferState state, string? problem)
    {
        Transfer ended;
        lock (_gate)
        {
            var at = _active.FindIndex(t => t.Id == id);
            if (at < 0)
            {
                return; // ended already (a download that failed ends after it)
            }

            var was = _active[at];
            _active.RemoveAt(at);
            _received.Remove(id, out var received);
            ended = was with
            {
                Received = received > 0 ? received : null,
                State = state,
                Time = _time.GetUtcNow(),
                Bytes = state == TransferState.Done ? was.Size : was.Bytes,
                Speed = null,
                Problem = problem,
            };
            _recent.RemoveAll(t => Same(t, ended.Kind, ended.Path));
            Keep(ended);
        }

        _ended?.Invoke(ended);
    }

    private void Keep(Transfer line)
    {
        _recent.Insert(0, line);
        if (_recent.Count > Capacity)
        {
            _recent.RemoveRange(Capacity, _recent.Count - Capacity);
        }
    }

    private static bool Same(Transfer transfer, TransferKind kind, string path) =>
        transfer.Kind == kind && string.Equals(transfer.Path, path, StringComparison.OrdinalIgnoreCase);
}

using System.Collections.Concurrent;
using System.Globalization;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Interop;
using OpenCfDrive.Core.Models;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Core.CloudFiles;

public sealed record SyncRootStatus(
    bool CloudFilesSupported,
    string CapabilityReason,
    bool Registered,
    bool Connected,
    string SyncRootPath,
    string Remote,
    int RegisteredItems);

/// <summary>
/// End-to-end orchestrator: registers the sync root, connects cfapi callbacks,
/// populates placeholders from rclone and uploads local edits back.
/// When the Cloud Files API is unavailable the engine falls back to an explicit
/// simulation mode (plain empty files) and never claims to be a mount.
/// </summary>
public sealed partial class CloudSyncEngine : IAsyncDisposable, ILocalSide
{
    private readonly string _syncRootPath;
    private readonly string _remote;
    private readonly RcloneEndpoint _rclone;
    private readonly SqliteMetadataStore _store;
    private readonly Action<string>? _log;

    private readonly SyncRootRegistrar _registrar = new();
    private readonly CloudPlaceholderService _placeholders = new();
    private readonly ItemStates _itemStates;
    private readonly Action<string> _folderChanged;

    private RcloneRcClient? _rc;
    private RcloneServeClient? _serve;
    private SyncRootConnection? _connection;
    private FileSystemWatcher? _watcher;

    private readonly Guid _syncRootId = new("6f2a1f1e-6a4b-4f5b-9c2a-0d5d5c1b9e10");
    private static readonly Guid ProviderId = new("d022a580-8ff9-4d6f-9d87-2c0951d08246");

    private readonly bool _forceSimulation;
    private readonly HashSet<string> _stateFiles = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// When each listed folder was last listed from the server, by server
    /// path. A folder that holds nothing local is not listed every run: once
    /// it is older than the poll interval it is given on-demand population
    /// again, and Windows lists it when it is next opened. Missing here (a
    /// restart), every online-only folder is marked on the first pass.
    /// </summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _listedAt =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// When each folder the background sync keeps current is next listed: one
    /// whose listing keeps coming back the same is asked less and less often
    /// (see <see cref="FolderPollSchedule"/>).
    /// </summary>
    private readonly FolderPollSchedule _pollSchedule =
        new(SyncScheduler.ConfiguredInterval(), FolderPollSchedule.ConfiguredMaxInterval());

    /// <summary>The folders the last full run kept current, for <see cref="FoldersKeptCurrent"/>.</summary>
    private volatile IReadOnlyList<string> _keptCurrent = [];

    /// <summary>
    /// Folders whose last listing the server answered with "not found". The
    /// first time is expected (deleted or renamed there) and only logged: the
    /// folder above is listed and removes it. A second time in a row means
    /// the folder above still lists it, which is reported as a problem.
    /// </summary>
    private readonly HashSet<string> _notFound = new(StringComparer.OrdinalIgnoreCase);

    private volatile bool _populating;

    /// <summary>
    /// Local paths the provider itself just wrote: placeholders handed out by
    /// FETCH_PLACEHOLDERS and placeholders updated for a server-side change.
    /// Those writes raise watcher events that are not user edits, so they
    /// must not be queued for upload.
    /// </summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _providerWrites =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly TimeSpan ProviderWriteGuard = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Remote paths (files) and directory prefixes (ending in '/') that were
    /// deleted on the server and are now being deleted locally. The local
    /// delete raises NOTIFY_DELETE and watcher events; they must not be
    /// propagated back as remote deletes.
    /// </summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _serverDeletes =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly TimeSpan ServerDeleteGuard = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The local changes reported since the last sync run, sent by the next
    /// one as one plan (see <see cref="SendLocalChangesAsync"/>).
    /// </summary>
    private readonly LocalChanges _changes;

    /// <summary>Changes already logged as kept while offline, by sequence number.</summary>
    private readonly HashSet<long> _reportedOffline = [];

    /// <summary>Uploads one run sends at a time.</summary>
    private const int ParallelUploads = 3;

    /// <summary>
    /// When a local change (upload, rename) last reached the server, by remote
    /// path. A listing that started before that moment can predate the change,
    /// so it must not be used to delete or overwrite that file.
    /// </summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _localChangeAt =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether the server answers (cloud mode); see <see cref="ServerConnection"/>.</summary>
    private ServerConnection? _server;

    /// <summary>The sync runs; see <see cref="SyncScheduler"/>.</summary>
    private SyncScheduler? _scheduler;

    /// <summary>
    /// False for remotes that have folders only as parts of file names (S3
    /// and other bucket stores): an empty folder made here cannot be on the
    /// server, so its absence there does not mean it was deleted.
    /// </summary>
    private bool _remoteKeepsEmptyFolders = true;

    /// <summary>What the remote keeps: its hashes and how exact its times are.</summary>
    private RemoteCapabilities _capabilities = RemoteCapabilities.Unknown;

    /// <summary>The store's note of the hash type its hashes are of.</summary>
    private const string HashTypeKey = "HashType";

    /// <summary>
    /// The most a listing without times may leave for lookups one by one;
    /// past that, the folder is listed again with times, one call to rclone
    /// instead of many (each file's time still costs the server a request).
    /// </summary>
    private const int MaxTimeLookups = 8;

    /// <summary>Listings and lookups return the remote's hash, when it keeps one.</summary>
    private ListingOptions Listing(bool withTimes = true) => new(_capabilities.HashType, withTimes);

    /// <summary>False while the server cannot be reached; folders then show what is on this PC.</summary>
    public bool IsOnline => _server?.IsOnline ?? true;

    /// <summary>Why the server cannot be reached, while offline.</summary>
    public string? OfflineReason => _server?.OfflineReason;

    /// <summary>
    /// Mock mode only (plain files, no in-sync state): length and write time
    /// of each file when it last matched the server, so a change event with
    /// nothing new is not uploaded again.
    /// </summary>
    private readonly ConcurrentDictionary<string, (long Length, DateTime LastWriteUtc)> _lastSyncedState =
        new(StringComparer.OrdinalIgnoreCase);

    private void RememberSyncedState(string localPath)
    {
        try
        {
            var info = new FileInfo(localPath);
            _lastSyncedState[localPath] = (info.Length, info.LastWriteTimeUtc);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>Server-side changes found by a listing, applied after the shell got its reply.</summary>
    private readonly ConcurrentDictionary<string, DirectoryDiff> _pendingDiffs =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly SemaphoreSlim _applyGate = new(1, 1);

    // Serialize competing listings of a directory. Never hold a listing lock
    // while applying CFAPI changes, which can call back into the provider.
    private readonly SemaphoreSlim[] _listingLocks = Enumerable.Range(0, 32)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    /// <summary>
    /// Held by a move on the server of something renamed here, and by a first
    /// listing (<see cref="ListFolderForWindowsAsync"/>) or a download
    /// (<see cref="PrepareDownload"/>) of what that move is about: neither
    /// sees the other half done.
    /// </summary>
    private readonly SemaphoreSlim _moveGate = new(1, 1);

    /// <summary>
    /// How long such a listing waits for a move under way, within the
    /// listing's own limit (<see cref="SyncRootConnection.ListingLimit"/>).
    /// </summary>
    private static readonly TimeSpan FolderMoveWait = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long such a download waits, well within the 60 s Windows gives a
    /// download before it fails the read.
    /// </summary>
    private static readonly TimeSpan DownloadMoveWait = TimeSpan.FromSeconds(30);

    private sealed record ChangedFile(FileRecord Record, long Size, DateTimeOffset? ModifiedUtc, string? Hash);

    private sealed record DirectoryDiff(
        DateTimeOffset ListedAt,
        IReadOnlyList<FileRecord> Deleted,
        IReadOnlyList<ChangedFile> Changed);

    /// <param name="forceSimulation">
    /// Runs the full remote pipeline (list, materialise, hydrate, watch, upload)
    /// against a plain directory instead of a cfapi sync root. Used by the
    /// mock E2E so the client-side flow can be validated without Cloud Files
    /// registration.
    /// </param>
    public CloudSyncEngine(
        string syncRootPath,
        string remote,
        string rcUrl,
        string dbPath,
        Action<string>? log = null,
        bool forceSimulation = false)
        : this(syncRootPath, remote, new RcloneEndpoint(rcUrl), dbPath, log, forceSimulation)
    {
    }

    /// <param name="folderChanged">
    /// Tells Explorer a folder's contents changed, after placeholders are put
    /// there outside a request from Windows (default <see cref="ShellNotify.FolderChanged"/>).
    /// </param>
    public CloudSyncEngine(
        string syncRootPath,
        string remote,
        RcloneEndpoint rclone,
        string dbPath,
        Action<string>? log = null,
        bool forceSimulation = false,
        Action<string>? folderChanged = null)
    {
        _folderChanged = folderChanged ?? ShellNotify.FolderChanged;
        _syncRootPath = syncRootPath;
        _remote = remote;
        _rclone = rclone;
        _store = new SqliteMetadataStore(dbPath);
        _log = log;
        _forceSimulation = forceSimulation;
        _changes = new LocalChanges(_store);
        _changes.Recorded += () => _scheduler?.RequestLocalRun();
        // Plain files in mock mode are outside a sync root, where the shell
        // has no state column to fill.
        _itemStates = new ItemStates(log, enabled: !forceSimulation);
        _itemStates.FailingChanged += OnActivityChanged;

        // The metadata DB and its SQLite side files are engine state, never
        // user data. If they live inside the sync root they must not be
        // uploaded, deleted or renamed through watcher events.
        foreach (var path in new[] { dbPath, dbPath + "-journal", dbPath + "-wal", dbPath + "-shm" })
        {
            try
            {
                _stateFiles.Add(Path.GetFullPath(path));
            }
            catch (ArgumentException)
            {
                // Ignore unparsable paths; they cannot be watcher events either.
            }
        }
    }

    /// <summary>
    /// A sync step that failed for a file or folder (an upload, rename,
    /// delete, download, a listing, a server change that could not be put in
    /// place), as one line. The service shows each to the user. Without a
    /// handler it goes to the log like any other line.
    /// </summary>
    public event Action<string>? ProblemReported;

    /// <summary>
    /// Raised, on any thread, when <see cref="Activity"/> or
    /// <see cref="IsOnline"/> may have changed. Handlers must not block.
    /// </summary>
    public event Action? ActivityChanged;

    /// <summary>What the drive is doing now: what it sends, downloads, keeps offline, and what failed.</summary>
    public SyncActivity Activity => new(
        Sending: Math.Max(0, Volatile.Read(ref _sending)),
        Downloading: _connection?.ActiveDownloads ?? 0,
        Waiting: Volatile.Read(ref _waiting),
        Failing: _itemStates.Failing);

    // The steps of the run's plan not yet done, and the changes the last
    // plan kept while offline.
    private int _sending;
    private int _waiting;

    // What is sent and downloaded, file by file, and the downloads' lines by
    // their local path.
    private TransferLog _transfers = new();
    private readonly ConcurrentDictionary<string, long> _downloads = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The files on their way and lately sent or downloaded. How far uploads
    /// are is asked of rclone here, so only while someone looks.
    /// </summary>
    public async Task<TransferList> GetTransfersAsync(CancellationToken cancellationToken = default)
    {
        var now = _transfers.Now();
        try
        {
            now = now with { History = _store.Activities(12, excludeTransfers: true, cancellationToken: cancellationToken, latestOnly: true) };
        }
        catch (Microsoft.Data.Sqlite.SqliteException) when (!cancellationToken.IsCancellationRequested)
        {
            _log?.Invoke("Recent activity could not be read.");
        }
        if (_rc is not { } rc || now.Active.All(t => t.Kind != TransferKind.Upload))
        {
            return now;
        }

        try
        {
            var progress = await rc.GetUploadProgressAsync(cancellationToken).ConfigureAwait(false);
            foreach (var transfer in now.Active)
            {
                if (progress.TryGetValue(UploadGroup(transfer.Id), out var sent))
                {
                    _transfers.Progress(transfer.Id, Math.Min(sent.Bytes, transfer.Size), sent.Speed);
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or ObjectDisposedException or OperationCanceledException)
        {
            // rclone is restarting, or the service stops: as it was.
        }

        return _transfers.Now() with { History = now.History };
    }

    // What failed to be sent, and when it is tried again.
    private readonly UploadRetries _retries = new();

    /// <summary>
    /// The files and folders that could not be synced (those
    /// <see cref="Activity"/> counts as failing), newest first, at most
    /// <paramref name="most"/>: what went wrong, and when one is sent again.
    /// </summary>
    public IReadOnlyList<NotSyncedItem> NotSynced(int most = NotSyncedItem.Most) =>
        _itemStates.NotSynced(most)
            .Select(item => new NotSyncedItem(RelativeOf(item.LocalPath), item.Problem, item.Time, _retries.NextTry(item.LocalPath)))
            .ToList();

    /// <summary>
    /// What failed before and is due goes with this run as any other change,
    /// so what the server has meanwhile is looked at first. One that another
    /// program holds open only once it opens: that asks the disk alone.
    /// </summary>
    private void QueueRetries()
    {
        if (_server is { IsOnline: false })
        {
            return;
        }

        foreach (var retry in _retries.Due())
        {
            if (!File.Exists(retry.LocalPath) && !Directory.Exists(retry.LocalPath))
            {
                // Renamed or deleted: the step that sends that knows what to do.
                if (!_changes.IsPendingAt(retry.LocalPath))
                {
                    _retries.Forget(retry.LocalPath);
                    _transfers.NoMoreTries(RelativeOf(retry.LocalPath));
                }
            }
            else if (!_changes.HasChangeFor(retry.LocalPath) && (!retry.InUse || !IsOpenElsewhere(retry.LocalPath)))
            {
                _changes.Changed(retry.LocalPath);
            }
        }
    }

    /// <summary>
    /// A file or folder is gone from here for good: what of it was not sent is
    /// not to be sent any more.
    /// </summary>
    private void ForgetNotSent(string localPath)
    {
        _retries.ForgetUnder(localPath);
        _transfers.RemoveNotSent(path => LocalChanges.IsAtOrUnder(LocalPathOf(path), localPath));
    }

    /// <summary>A program holds the file so that it cannot be sent (as <see cref="RcloneRcClient.UploadFileAsync"/> opens it).</summary>
    private static bool IsOpenElsewhere(string localPath)
    {
        try
        {
            using var file = File.OpenRead(localPath);
            return false;
        }
        catch (IOException ex)
        {
            return IsInUse(ex);
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsInUse(Exception ex)
    {
        const int SharingViolation = 32;
        const int LockViolation = 33;
        return ex is IOException && (ex.HResult & 0xFFFF) is SharingViolation or LockViolation;
    }

    private static string UploadGroup(long transfer) => $"opencfdrive/{transfer}";

    private void KeepTransfer(Transfer ended)
    {
        try
        {
            _store.AddTransfer(ended, TransferLog.Capacity);
        }
        catch (Exception)
        {
            // Shown until the service stops, only not kept. Whatever it was:
            // a file that arrived must not count as failed for its line here.
            ReportProblem("Activity storage failed. Check the local state database.");
        }
    }

    private void RemoveTransfer(Transfer gone)
    {
        try
        {
            _store.RemoveTransfer(gone);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"Could not take '{gone.Path}' out of the list of recent files: {ex.Message}");
        }
    }

    /// <summary>A download that did not arrive: failed, or (offline, or stopped) still to come, which is no line.</summary>
    private void EndDownload(long transfer, Exception ex)
    {
        if (ex is OperationCanceledException || (_server is not null && ServerConnection.IsUnreachable(ex)))
        {
            _transfers.Drop(transfer);
        }
        else
        {
            _transfers.Failed(transfer, ProblemText.Reason(ex.Message));
        }
    }

    private static long SizeOf(string localPath)
    {
        try
        {
            return new FileInfo(localPath) is { Exists: true } file ? file.Length : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private void OnActivityChanged() => ActivityChanged?.Invoke();

    private void SetSending(int steps)
    {
        if (Interlocked.Exchange(ref _sending, steps) != steps)
        {
            OnActivityChanged();
        }
    }

    private void AddSending(int steps)
    {
        Interlocked.Add(ref _sending, steps);
        OnActivityChanged();
    }

    private void SetWaiting(int changes)
    {
        if (Interlocked.Exchange(ref _waiting, changes) != changes)
        {
            OnActivityChanged();
        }
    }

    private void ReportProblem(string message)
    {
        if (ProblemReported is { } report)
        {
            report(message);
        }
        else
        {
            _log?.Invoke(message);
        }
    }

    private bool IsStateFile(string localPath)
    {
        try
        {
            return _stateFiles.Contains(Path.GetFullPath(localPath));
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Exposed so hosts/tests can observe cfapi callback activity.</summary>
    public SyncRootConnection? Connection => _connection;

    /// <summary>Payload bytes pulled from the remote so far (hydration telemetry).</summary>
    public long BytesFetched => _serve?.BytesFetched ?? 0;

    /// <summary>Zeroes the hydration byte counter; used by range-hydration tests.</summary>
    public void ResetBytesFetched() => _serve?.ResetBytesFetched();

    public bool IsSimulated { get; private set; }

    private static bool IsRcStartUpTransient(Exception ex)
    {
        if (ex is HttpRequestException httpEx)
        {
            var msg = httpEx.Message ?? string.Empty;
            return httpEx.InnerException is System.Net.Sockets.SocketException
                || msg.Contains("actively refused", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("404", StringComparison.Ordinal)
                || msg.Contains("directory not found", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("No connection could be made", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    // No registration, cleanup or materialization before this check.
    // A backend description detects drift, not ownership.
    internal async Task VerifyEndpointAsync(CancellationToken token)
    {
        _rc ??= new RcloneRcClient(_rclone);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                _capabilities = await _rc.GetCapabilitiesAsync(_remote, token).ConfigureAwait(false);
                if (_rc.BackendStamp is not { } backend || !_store.BindEvidence("GuardBackend", backend))
                    throw new SyncHeldException();
                _remoteKeepsEmptyFolders = _capabilities.CanHaveEmptyDirectories;
                return;
            }
            catch (Exception ex) when (attempt < 12 && IsRcStartUpTransient(ex))
            {
                await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
            }
        }
    }

    // No production issuer. A reviewed hosted session may start one engine only.
    internal sealed record Handoff(string Approval, string Remote, string Endpoint, IAdoptionTarget Target,
        Func<CancellationToken, Task<bool>> VerifyBackend);
    internal static Guid RegistrationProvider => ProviderId;
    internal Handoff? ReviewedAdoption { get; init; }
    internal sealed record Continuation(string Approval, string Scope, Func<CancellationToken, Task<bool>> VerifyIdentity);
    internal Continuation? ActivatedAdoption { get; init; }
    internal (Guid Root, Guid Provider) RegistrationIds => (_syncRootId, ProviderId);
    private EventWaitHandle? _rootOwner;
    private string ActivationBinding() => SqliteMetadataStore.Evidence(new
        { _syncRootPath, _remote, _rclone.BaseUrl, Config = ConfigStamp(), _syncRootId, ProviderId });

    private FileStream? _adoptionLease;
    private int _claimed;

    internal async Task AdmitAsync(CancellationToken token)
    {
        if (KnownPath(_syncRootPath, directory: true))
            _rootOwner ??= SqliteMetadataStore.OwnRoot(_syncRootPath);
        var review = ReviewedAdoption;
        var resume = ActivatedAdoption;
        if (review == null && resume == null)
        {
            if (SqliteMetadataStore.HasAdoption(_store.DbPath)) throw new SyncHeldException();
            return;
        }
        if (_rootOwner == null || _forceSimulation || Interlocked.Exchange(ref _claimed, 1) != 0 ||
            (review != null && resume != null) || !SqliteMetadataStore.HasAdoption(_store.DbPath) ||
            !SyncRootRegistrar.RegistrationMatches(_syncRootPath, _syncRootId, ProviderId))
            throw new SyncHeldException();
        var lease = _store.AcquireAdoption();
        try
        {
            if (resume != null)
            {
                _store.CheckActivation(_syncRootPath, resume.Approval, resume.Scope, ActivationBinding(), false, token);
                if (!await resume.VerifyIdentity(token)) throw new SyncHeldException();
            }
            else
            {
                if (review!.Remote != _remote || review.Endpoint != _rclone.BaseUrl) throw new SyncHeldException();
                await _store.CheckHandoffAsync(_syncRootPath, review.Approval, review.Target, lease, token);
                if (!await review.VerifyBackend(token)) throw new SyncHeldException();
            }
            _adoptionLease = lease;
        }
        catch { lease.Dispose(); throw; }
    }

    public async Task<SyncRootStatus> InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (!_store.StillCurrent(ExpectedGeneration)) throw new SyncHeldException();
        await AdmitAsync(cancellationToken).ConfigureAwait(false);
        var missingRoot = !KnownPath(_syncRootPath, directory: true);
        _store.Initialize();
        if (missingRoot && (_store.TrackedCount() != 0 || _store.GetPendingChanges().Count != 0))
            throw new SyncHeldException();
        if (_store.PendingHold() != null) throw new SyncHeldException();
        await VerifyEndpointAsync(cancellationToken).ConfigureAwait(false);
        Directory.CreateDirectory(_syncRootPath);
        _rootOwner ??= SqliteMetadataStore.OwnRoot(_syncRootPath);
        BindExecutionRoot();
        RequireHealthyScope();
        _transfers = new TransferLog(_store.GetTransfers(), KeepTransfer, removed: RemoveTransfer);

        var support = CloudFilesCapability.Current;
        IsSimulated = _forceSimulation || !support.IsSupported;

        var registered = false;
        var connected = false;

        if (_forceSimulation)
        {
            // Mock mode still needs the rclone clients so hydration + upload
            // exercise the same code paths as the real mount.
            _rc ??= new RcloneRcClient(_rclone);
            _serve = new RcloneServeClient(_rclone, _remote);
            _scheduler = new SyncScheduler(RunAsync, SyncScheduler.ConfiguredInterval());
            _log?.Invoke("MOCK MODE: no sync root registration; using a plain directory.");
        }
        else if (support.IsSupported)
        {
            var registration = _adoptionLease == null
                ? _registrar.Register(_syncRootPath, _syncRootId, ProviderId)
                : SyncRootRegistrar.RegistrationMatches(_syncRootPath, _syncRootId, ProviderId)
                    ? new SyncRootRegistrar.RegistrationResult(true, 0, "Verified existing registration.")
                    : throw new SyncHeldException();
            registered = registration.Success;
            _log?.Invoke(registration.Message);

            if (registered)
            {
                _rc ??= new RcloneRcClient(_rclone);
                _serve = new RcloneServeClient(_rclone, _remote);

                // Checked with a request for one name in the drive's top
                // folder: never a listing, which can take long for a big
                // folder however well the server answers.
                var backend = new Backends.RcloneBackend(_rc, _serve, _remote, Listing());
                _server = new ServerConnection(
                    cancellationToken => backend.CheckAsync(cancellationToken),
                    ServerConnection.CheckTimeout,
                    _log);
                // Back online, a full run (Nextcloud runs a sync then too):
                // everything kept for the server goes first.
                _server.Changed += online =>
                {
                    OnActivityChanged();
                    if (online)
                    {
                        // What changed on the server meanwhile is not known:
                        // every folder kept current is looked at once.
                        _pollSchedule.MakeAllDue();
                        _ = _scheduler?.SyncNowAsync();
                    }
                };
                _scheduler = new SyncScheduler(RunAsync, SyncScheduler.ConfiguredInterval());

                _connection = new SyncRootConnection(
                    _store,
                    backend,
                    _log,
                    localDelete: RecordNotifiedDelete,
                    localRename: (oldLocalPath, newLocalPath, remotePath, source) => _changes.Renamed(oldLocalPath, newLocalPath, remotePath, source),
                    listDirectory: ListFolderForWindowsAsync,
                    server: _server,
                    prepareDownload: PrepareDownload,
                    problem: ReportProblem,
                    folderChanged: _folderChanged);

                // What a listing found changed on the server is applied by
                // the next run, after its local changes.
                _connection.DirectoryListed += _ => _scheduler.RequestLocalRun();
                _connection.DownloadStarted += path =>
                {
                    _downloads[path] = _transfers.Begin(TransferKind.Download, RelativeOf(path), SizeOf(path));
                    OnActivityChanged();
                    TouchFolderOf(path);
                };
                _connection.DownloadProgress += (path, completed, total, received) =>
                {
                    if (_downloads.TryGetValue(path, out var transfer))
                    {
                        _transfers.Progress(transfer, completed, size: total, received: received);
                    }
                };
                _connection.DownloadFailed += (path, ex) =>
                {
                    if (_downloads.TryRemove(path, out var transfer))
                    {
                        EndDownload(transfer, ex);
                    }
                };

                // A change that waited for a download can go now, whether it
                // was sent or failed.
                _connection.DownloadEnded += path =>
                {
                    if (_connection?.IsHydrating(path) != true && _downloads.TryRemove(path, out var transfer))
                    {
                        _transfers.Done(transfer);
                    }

                    OnActivityChanged();
                    if (!_changes.IsEmpty)
                    {
                        _scheduler.RequestLocalRun();
                    }
                };
                connected = _connection.Connect(_syncRootPath);

                // Temporary: see UnreadableItemsCleanup. Before the watcher
                // starts, which would take its removals for deletes made here.
                if (connected)
                {
                    UnreadableItemsCleanup.Run(_store.GetAll().Select(row => row.LocalPath), _log, ReportProblem);
                }
            }
        }
        else
        {
            // Without Cloud Files there are no placeholders, and showing the
            // remote would mean downloading all of it into a plain folder.
            // That is never done: nothing is synced.
            _log?.Invoke($"Cloud Files is not available: {support.Reason} Nothing is synced.");
            return new SyncRootStatus(false, support.Reason, false, false, _syncRootPath, _remote, 0);
        }

        var items = 0;
        for (var attempt = 1; attempt <= 12; attempt++)
        {
            try
            {
                items = await PopulateAsync(cancellationToken).ConfigureAwait(false);
                break;
            }
            catch (Exception ex) when (IsRcStartUpTransient(ex) && attempt < 12)
            {
                _log?.Invoke($"Rclone RC not ready yet (attempt {attempt}/12): {ex.Message}");
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            }
        }

        if (_rc is not null)
        {
            try
            {
                if (!_remoteKeepsEmptyFolders)
                {
                    _log?.Invoke($"'{_remote}' keeps no empty folders (folders are parts of file names there): an empty folder made here stays only here until a file is put in it.");
                }

                _log?.Invoke(_capabilities.Describe(_remote));

                if (!await _rc.SeesLocalFilesAsync(cancellationToken).ConfigureAwait(false))
                {
                    _log?.Invoke("rclone does not read this PC's files (it runs elsewhere): uploads are sent through it.");
                }

                // Another kind of hash than last time (the remote was set up
                // again): the ones kept say nothing about the new kind.
                var hashType = _capabilities.HashType ?? string.Empty;
                if (!string.Equals(_store.GetConfig(HashTypeKey), hashType, StringComparison.Ordinal))
                {
                    _store.ClearHashes();
                    _store.SetConfig(HashTypeKey, hashType);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or System.Text.Json.JsonException)
            {
                // Optional discovery cannot authorize a different backend.
            }
        }

        if (_adoptionLease != null)
        {
            if (!connected || !RootCurrent() ||
                !SyncRootRegistrar.RegistrationMatches(_syncRootPath, _syncRootId, ProviderId)) throw new SyncHeldException();
            if (ReviewedAdoption is { } initial)
                _store.CheckActivation(_syncRootPath, initial.Approval, initial.Target.Scope, ActivationBinding(), true, cancellationToken);
        }
        return new SyncRootStatus(
            support.IsSupported,
            support.Reason,
            registered,
            connected,
            _syncRootPath,
            _remote,
            items);
    }

    /// <summary>
    /// Pillar 2: the namespace. In cloud mode the drive is never crawled and
    /// nothing is listed up front: Windows asks for a folder's contents the
    /// first time it is opened (FETCH_PLACEHOLDERS), and that request lists
    /// the one folder. From then on the folder is fully populated and the
    /// background sync keeps it current (see <see cref="SyncRemoteAsync"/>).
    /// A folder that cannot be listed shows what is already local, which is
    /// nothing if it was never opened. Mock mode, a test stand-in, has no such
    /// callback and copies the remote into a plain folder.
    /// </summary>
    public async Task<int> PopulateAsync(CancellationToken cancellationToken = default)
    {
        if (!IsSimulated)
        {
            _log?.Invoke($"{ListedDirectories().Count()} folder(s) listed on this PC; the background sync keeps them current.");
            return 0;
        }

        _rc ??= new RcloneRcClient(_rclone);

        var items = await _rc.ListFilesAsync(_remote, cancellationToken).ConfigureAwait(false);
        if (items.Count == 0)
        {
            _log?.Invoke($"Remote '{_remote}' returned no items.");
            return 0;
        }

        // rclone's recursive listing only reports files, so the directory
        // entries that make up the namespace are synthesised from the file
        // paths.
        var all = BuildNamespace(items);
        var files = all.Where(i => !i.IsDirectory).ToList();

        // Plain-directory mode: materialise the real folder tree and file
        // contents. Directories have to be created explicitly because
        // MaterializeFilesAsync only creates the parents of real files.
        foreach (var directory in all.Where(i => i.IsDirectory))
        {
            Directory.CreateDirectory(Path.Combine(
                _syncRootPath,
                directory.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
        }

        // The watcher must not see the files we are writing while the
        // namespace is being populated, or it would echo them back.
        _populating = true;
        try
        {
            return await MaterializeFilesAsync(files, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _populating = false;
        }
    }

    /// <summary>
    /// FETCH_PLACEHOLDERS: a folder opened for the first time, listed where
    /// its placeholder says it is on the server. A folder renamed or moved
    /// here (or one inside such a folder) whose move has not reached the
    /// server yet still has its contents under the old path there, and its
    /// placeholder still names that path: they are listed from there into
    /// the folder under its new name, and the move re-keys them with the
    /// rest. Such a listing and the move never overlap: a move under way is
    /// waited for, and then the folder is listed where it went. Answered
    /// with nothing, it would be marked fully populated and stay empty.
    /// </summary>
    private async Task<SyncRootConnection.DirectoryListing?> ListFolderForWindowsAsync(
        string remoteDirectory,
        string localDirectory,
        CancellationToken cancellationToken)
    {
        if (!IsLocalChangePending(localDirectory))
        {
            var entries = await ListNewRemoteEntriesAsync(remoteDirectory, cancellationToken).ConfigureAwait(false);
            return new SyncRootConnection.DirectoryListing(entries, Listed: true);
        }

        if (!await _moveGate.WaitAsync(FolderMoveWait, cancellationToken).ConfigureAwait(false))
        {
            _log?.Invoke($"'{RelativeOf(localDirectory)}' is being moved on the server; it is listed when it is next opened.");
            return null;
        }

        try
        {
            // Moved while this waited: its row says where it is now.
            var current = _store.GetByLocalPath(localDirectory) is { IsDirectory: true } row
                ? row.RemotePath.TrimEnd('/')
                : remoteDirectory;
            var entries = await ListNewRemoteEntriesAsync(current, cancellationToken, landingDirectory: localDirectory).ConfigureAwait(false);
            return new SyncRootConnection.DirectoryListing(entries, Listed: true);
        }
        finally
        {
            _moveGate.Release();
        }
    }

    /// <summary>
    /// FETCH_DATA: a file renamed or moved here, or inside a folder that was,
    /// whose move has not reached the server yet is read from the path its
    /// placeholder names, which the server still has; the move waits until
    /// the read has begun. A read waits for a move under way, then reads from
    /// where the move put the file: its row is gone from the old path once the
    /// move re-keyed it. The move updates the placeholders only after it lets
    /// reads go, because marking a file in sync waits for its download
    /// (RenamedFolderContractTest).
    /// </summary>
    private SyncRootConnection.DownloadSource? PrepareDownload(string remotePath)
    {
        if (_changes.PendingRenameOf(remotePath) is not { NewLocalPath: { } newLocalPath } rename)
        {
            return new SyncRootConnection.DownloadSource(remotePath, null);
        }

        if (!_moveGate.Wait(DownloadMoveWait))
        {
            _log?.Invoke($"'{remotePath}' is being moved on the server; it opens once that is done.");
            return null;
        }

        var current = remotePath;
        if (_store.GetByRemotePath(remotePath) is null)
        {
            var oldPrefix = rename.RemotePath!.TrimEnd('/');
            current = RelativeOf(newLocalPath) + remotePath[oldPrefix.Length..];
        }

        return new SyncRootConnection.DownloadSource(current, new GateHold(_moveGate));
    }

    /// <summary>Lets go of a gate once, however often it is disposed.</summary>
    private sealed class GateHold(SemaphoreSlim gate) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                gate.Release();
            }
        }
    }

    /// <summary>
    /// FETCH_PLACEHOLDERS source: lists one remote directory live and returns
    /// the entries that have no placeholder yet. Their rows are written before
    /// returning, because the platform can issue FETCH_DATA as soon as the
    /// placeholders exist.
    ///
    /// The remote is the source of truth: a known item whose placeholder is
    /// gone (the folder was unregistered and registered again, or handing it
    /// out failed) is handed out again. The one exception is an item the user
    /// deleted, moved or renamed whose change has not reached the server yet:
    /// the server still lists it only because it has not been told.
    ///
    /// The same listing also reveals files changed or deleted on the server.
    /// The reply to the platform can only add entries, so those are recorded
    /// here and applied by <see cref="ApplyServerChangesAsync"/> once the
    /// shell has its reply (see <see cref="SyncRootConnection.DirectoryListed"/>).
    /// </summary>
    /// <param name="landingDirectory">
    /// Set for a folder renamed here whose move has not reached the server:
    /// where its entries land on disk. Their rows keep the server's paths
    /// until the move re-keys them.
    /// </param>
    internal async Task<IReadOnlyList<PlaceholderEntry>> ListNewRemoteEntriesAsync(
        string relativeDirectory, CancellationToken cancellationToken, string? landingDirectory = null)
    {
        var gate = _listingLocks[(int)((uint)StringComparer.OrdinalIgnoreCase.GetHashCode(relativeDirectory) % _listingLocks.Length)];
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Only a recomputable server observation. Never discard journal entries.
            _pendingDiffs.TryRemove(relativeDirectory, out _);
            var checkpoint = _store.TakeCheck(relativeDirectory);
            return await ReadDirectoryAsync(relativeDirectory, cancellationToken, landingDirectory, checkpoint).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    private static InvalidDataException InconsistentListing() =>
        new("Remote listing could not be confirmed. Local data retained for recheck.");

    private async Task<List<FileRecord>> ConfirmOmissionsAsync(string directory, IReadOnlyList<CloudItem> items,
        IReadOnlyDictionary<string, FileRecord> known, DateTimeOffset listedAt, CancellationToken token,
        (int Count, long Stamp, string Hash)? checkpoint)
    {
        var prior = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in known.Keys)
            if (!prior.TryAdd(name.TrimEnd('/').Normalize(), name)) throw InconsistentListing();
        var listed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var name = item.Path + (item.IsDirectory ? "/" : "");
            if (prior.TryGetValue(item.Path.Normalize(), out var old) && old != name) throw InconsistentListing();
            listed.Add(name);
        }

        var missing = known.Values.Where(row => !listed.Contains(row.RemotePath) &&
            // Object stores need not represent empty prefixes, even after
            // unregister removed their local placeholders. Preserve these rows.
            !(!_remoteKeepsEmptyFolders && row.IsDirectory && !_store.GetTree(row.RemotePath).Any(r => !r.IsDirectory)) &&
            !IsOwnChangeInFlight(row.LocalPath, row.RemotePath, listedAt) &&
            !IsLocalChangePending(row.LocalPath)).ToList();
        if (missing.Count == 0) return missing;
        // A valid empty array alone cannot distinguish an empty mount from a lost one.
        if (directory.Length == 0 && items.Count == 0) throw InconsistentListing();

        const int probeBudget = 8;
        var probes = new List<FileRecord>();
        var empty = new HashSet<long>();
        foreach (var row in missing)
        {
            probes.Add(row);
            if (!row.IsDirectory) continue;
            var children = _store.GetTree(row.RemotePath).Where(r => !r.IsDirectory).ToList();
            if (children.Count == 0) empty.Add(row.Id);
            probes.AddRange(children);
        }

        // No partial diff. A change in either inventory starts a new round.
        // The first large observation only schedules the work.
        var start = 0;
        var stamp = listedAt.ToUnixTimeMilliseconds();
        string? hash = null;
        if (probes.Count + empty.Count > probeBudget)
        {
            probes.Sort((a, b) => a.Id.CompareTo(b.Id));
            hash = SqliteMetadataStore.Evidence(new
            {
                Scope = _store.GetBinding(), Rows = probes,
                Server = items.OrderBy(i => i.Path, StringComparer.Ordinal)
            });
            if (checkpoint is { } previous && previous.Hash == hash &&
                (previous.Count < 0 || previous.Stamp > stamp || previous.Stamp < stamp - 30 * 60_000))
            {
                if (previous.Count >= 0) _store.SaveCheck(directory, hash, -1, stamp);
                throw ExpiredVerification(probes.Count);
            }
            if (checkpoint is not { } priorCheck || priorCheck.Hash != hash ||
                priorCheck.Count >= probes.Count)
            {
                _store.SaveCheck(directory, hash, 0, stamp);
                throw InconsistentListing();
            }
            start = priorCheck.Count;
            stamp = priorCheck.Stamp;
        }
        // For larger batches make progress independently of the normal
        // polling interval. Keep one request stream, yield between groups
        // and return the listing lock periodically. No partial publication.
        var sustained = probes.Count > 32;
        var began = System.Diagnostics.Stopwatch.StartNew();
        var budget = probeBudget;
        for (int i = start; i < probes.Count; i++)
        {
            var row = probes[i];
            var leaf = empty.Contains(row.Id);
            budget -= leaf ? 2 : 1;
            if (budget < 0)
            {
                if (!sustained || began.Elapsed >= TimeSpan.FromSeconds(30))
                {
                    _store.SaveCheck(directory, hash!, i, stamp);
                    throw new InvalidDataException($"Checking remote omissions ({i} of {probes.Count}). Local files retained.");
                }
                await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
                RequireHealthyScope();
                budget = probeBudget - (leaf ? 2 : 1);
            }
            var path = row.RemotePath.TrimEnd('/');
            if (await _rc!.LookupAsync(_remote, path, new ListingOptions(WithTimes: false),
                filesOnly: !row.IsDirectory, token).ConfigureAwait(false) is not null)
                throw InconsistentListing();
            if (!row.IsDirectory && !await NoDirectoryAtAsync(path, token).ConfigureAwait(false))
                throw InconsistentListing();
            // A directory stat may itself use the same parent listing. Also
            // require a known surviving sibling and a typed child-list error.
            if (leaf && (!items.Any(item => !item.IsDirectory && known.TryGetValue(item.Path, out var sibling)
                    && Original(sibling, item)) ||
                !await _rc.ConfirmsMissingDirectoryAsync(_remote, path, token).ConfigureAwait(false)))
                throw InconsistentListing();
        }
        if (sustained)
        {
            var final = await _rc!.ListDirectoryAsync(_remote, directory,
                Listing(withTimes: !_capabilities.ListsWithoutTimes), token).ConfigureAwait(false);
            if (_capabilities.ListsWithoutTimes)
                final = await WithTimesWhereNeededAsync(directory, final, known, token).ConfigureAwait(false);
            if (SqliteMetadataStore.Evidence(items.OrderBy(x => x.Path, StringComparer.Ordinal)) !=
                SqliteMetadataStore.Evidence(final.OrderBy(x => x.Path, StringComparer.Ordinal)) ||
                probes.Any(row => !SameRow(row, _store.GetByRemotePath(row.RemotePath)) ||
                    IsLocalChangePending(row.LocalPath))) throw InconsistentListing();
        }
        var age = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - stamp;
        if (!RootCurrent()) throw InconsistentListing();
        if (age < 0 || age > 30 * 60_000)
        {
            if (hash != null) _store.SaveCheck(directory, hash, -1, stamp);
            throw ExpiredVerification(probes.Count);
        }
        return missing;
    }

    private static InvalidDataException ExpiredVerification(int count) =>
        new($"Verification expired for {count} candidates. Local data retained. Use Sync now to start fresh checks.");

    // filesOnly suppresses directories. Check for a same-name namespace
    // independently. Object stores may represent only nonempty prefixes.
    private async Task<bool> NoDirectoryAtAsync(string path, CancellationToken token)
    {
        if (_remoteKeepsEmptyFolders)
            return await _rc!.ConfirmsMissingDirectoryAsync(_remote, path, token).ConfigureAwait(false);
        var children = await _rc!.ListDirectoryAsync(_remote, path,
            new ListingOptions(WithTimes: false), token).ConfigureAwait(false);
        return children.Count == 0;
    }

    private static void CheckSupplement(CloudItem original, CloudItem? timed)
    {
        if (timed is null || original.Path != timed.Path || original.IsDirectory != timed.IsDirectory ||
            original.Size != timed.Size || original.Hash != timed.Hash || (!timed.IsDirectory && timed.ModifiedTime == null))
            throw InconsistentListing();
    }

    private async Task<IReadOnlyList<PlaceholderEntry>> ReadDirectoryAsync(
        string relativeDirectory,
        CancellationToken cancellationToken,
        string? landingDirectory,
        (int Count, long Stamp, string Hash)? checkpoint)
    {
        _rc ??= new RcloneRcClient(_rclone);
        var listedAt = DateTimeOffset.UtcNow;
        var known = _store.GetChildren(relativeDirectory)
            .ToDictionary(r => r.RemotePath, StringComparer.Ordinal);

        // On a remote where each file's time costs a request of its own (S3),
        // and the hash tells what changed, a folder is listed without times,
        // the first time too: a big folder opens as fast as its listing.
        // Only a time a change is told by is asked for (see ListingTimes).
        var withoutTimes = _capabilities.ListsWithoutTimes;
        var items = await _rc.ListDirectoryAsync(_remote, relativeDirectory, Listing(withTimes: !withoutTimes), cancellationToken).ConfigureAwait(false);
        var fingerprint = FolderPollSchedule.Fingerprint(items, withTimes: !_capabilities.ListsWithoutTimes);
        if (withoutTimes)
        {
            items = await WithTimesWhereNeededAsync(relativeDirectory, items, known, cancellationToken).ConfigureAwait(false);
        }
        var deleted = await ConfirmOmissionsAsync(relativeDirectory, items, known, listedAt, cancellationToken, checkpoint).ConfigureAwait(false);
        RequireHealthyScope();
        cancellationToken.ThrowIfCancellationRequested();
        var changed = new List<ChangedFile>();

        var entries = new List<PlaceholderEntry>();
        // The new items' rows, written together once all are known.
        var rows = new List<FileRow>();
        var now = DateTimeOffset.UtcNow;
        foreach (var item in items)
        {
            var relative = item.RelativePath.Replace('\\', '/').Trim('/');
            if (relative.Length == 0)
            {
                continue;
            }

            // Same identity convention as BuildNamespace: directories end in '/'.
            var remotePath = item.IsDirectory ? relative + "/" : relative;

            var localPath = Path.Combine(_syncRootPath, relative.Replace('/', Path.DirectorySeparatorChar));

            // Listed into a renamed folder, its contents are what is given
            // out: only an item's own delete or rename leaves it alone.
            if (landingDirectory is null ? IsLocalChangePending(localPath) : _changes.IsPendingAt(localPath))
            {
                continue;
            }

            // A server folder that is on disk as a plain folder (unregistering
            // leaves them so) would never be asked for its contents. Made a
            // placeholder again, it is listed when it is opened.
            if (item.IsDirectory && Directory.Exists(localPath) && !_placeholders.QueryState(localPath).IsPlaceholder)
            {
                var converted = _placeholders.ConvertToPlaceholder(
                    localPath,
                    CloudPlaceholderService.BuildFileIdentity(remotePath),
                    markInSync: true,
                    enableOnDemandPopulation: true);
                _log?.Invoke(converted
                    ? $"'{remotePath}' was a plain folder; now a placeholder, listed when opened."
                    : $"'{remotePath}' is a plain folder and could not be made a placeholder.");
                _store.UpsertFile(
                    remotePath,
                    localPath,
                    fileIdentity: remotePath,
                    fileId: 0,
                    isPlaceholder: converted,
                    isDirectory: true,
                    size: 0,
                    modifiedUtc: item.ModifiedTime,
                    inSync: converted);
                continue;
            }

            var isKnown = known.TryGetValue(remotePath, out var record) || (record = _store.GetByRemotePath(remotePath)) is not null;

            // A file made here and not uploaded yet, where the server got one
            // of its own: never taken for the server's. Its upload finds the
            // server's and keeps both.
            var onDisk = !isKnown && !item.IsDirectory && File.Exists(localPath);
            if (onDisk && !_placeholders.QueryState(localPath).IsPlaceholder)
            {
                _changes.Changed(localPath);
                _itemStates.WaitingToUpload(localPath);
                continue;
            }

            if (isKnown)
            {
                var present = item.IsDirectory ? Directory.Exists(localPath) : File.Exists(localPath);
                if (present)
                {
                    if (!item.IsDirectory && !record!.IsDirectory)
                    {
                        if (DiffersFromServer(record, item))
                        {
                            changed.Add(new ChangedFile(record, item.Size, item.ModifiedTime, item.Hash));
                        }
                        else if (record.Hash is null && item.Hash is not null)
                        {
                            // Known from before hashes were kept: from now on the hash tells.
                            _store.SetHash(record.RemotePath, item.Hash);
                        }
                    }

                    continue;
                }

                // Known, but its placeholder is gone: handed out again below.
            }

            var size = item.IsDirectory ? 0 : item.Size;
            var time = ListingTimes.ForPlaceholder(item, record, listedAt);
            if (onDisk)
            {
                // A placeholder already there (its row was lost) is not made
                // again and keeps its own time: the listing's is not its.
                time = time with { LocalWriteUtc = null };
            }

            rows.Add(new FileRow(
                remotePath,
                localPath,
                FileIdentity: remotePath,
                FileId: 0,
                IsPlaceholder: true,
                IsDirectory: item.IsDirectory,
                Size: size,
                ModifiedUtc: time.Server,
                InSync: true,
                LocalSize: time.LocalWriteUtc is null ? null : size,
                LocalWriteUtc: time.LocalWriteUtc,
                Hash: item.IsDirectory ? null : item.Hash));

            _providerWrites[landingDirectory is null ? localPath : Path.Combine(landingDirectory, Path.GetFileName(relative))] = now;
            entries.Add(new PlaceholderEntry(
                RelativeName: Path.GetFileName(relative),
                IsDirectory: item.IsDirectory,
                Size: size,
                ModifiedUtc: time.Shown,
                FileIdentity: remotePath));
        }

        // In one transaction: a commit per row made a folder of 10,000 files
        // take 32 s to open, and Windows waits only 60 s for the answer.
        _store.UpsertFiles(rows);

        if (deleted.Count > 0 || changed.Count > 0)
        {
            _pendingDiffs[relativeDirectory] = new DirectoryDiff(listedAt, deleted, changed);
        }

        // The background sync asks again after one interval while there is
        // something to apply: what cannot be applied now (the file is open, or
        // the client's own change is still on its way) is left to the next
        // listing. With nothing to apply and the same listing as before, it
        // asks less and less often. An item that could not be shown here does
        // not count: each listing hands it out again, so it is tried again at
        // every one, less and less often too, and one that never can be shown
        // does not keep its folder asked about at every run.
        _pollSchedule.Listed(
            relativeDirectory,
            fingerprint,
            changed: changed.Count > 0 || deleted.Any(r => !IsEmptyFolderTheServerCannotKeep(r)));

        // A folder listed from the server is not marked for population again
        // until the interval has passed (see SyncRemoteAsync). A folder
        // renamed here was listed where the server still had it; the folder
        // its entries landed in is the one Windows will next open.
        _listedAt[relativeDirectory] = listedAt;
        if (landingDirectory is not null)
        {
            _listedAt[RelativeOf(landingDirectory)] = listedAt;
        }

        // Also kept in the store, which an empty folder has no other row in:
        // one listed before is answered from disk when it cannot be listed.
        if (relativeDirectory.Length > 0)
        {
            _store.MarkListed(relativeDirectory);
        }

        return entries;
    }

    /// <summary>
    /// A listing without times still needs the time of a file without a hash,
    /// whose time is what tells a change, and of a file whose hash changed
    /// (see <see cref="ListingTimes.Needed"/>). A new file needs none: its
    /// placeholder shows the listing's time. Those few are looked up one by
    /// one; past a few, the folder is listed again with times.
    /// </summary>
    private async Task<IReadOnlyList<CloudItem>> WithTimesWhereNeededAsync(
        string relativeDirectory,
        IReadOnlyList<CloudItem> items,
        IReadOnlyDictionary<string, FileRecord> known,
        CancellationToken cancellationToken)
    {
        bool NeedsTime(CloudItem item)
        {
            if (item.IsDirectory)
            {
                return false;
            }

            var relative = item.RelativePath.Replace('\\', '/').Trim('/');
            var record = known.GetValueOrDefault(relative);
            return ListingTimes.Needed(item, record, present: record is not null && File.Exists(LocalPathOf(relative)));
        }

        var needed = items.Where(NeedsTime).ToList();
        if (needed.Count == 0)
        {
            return items;
        }

        _rc ??= new RcloneRcClient(_rclone);
        if (needed.Count > MaxTimeLookups)
        {
            var timed = await _rc.ListDirectoryAsync(_remote, relativeDirectory, Listing(), cancellationToken).ConfigureAwait(false);
            if (timed.Count != items.Count) throw InconsistentListing();
            var index = timed.ToDictionary(item => item.Path, StringComparer.Ordinal);
            foreach (var item in items) CheckSupplement(item, index.GetValueOrDefault(item.Path));
            return timed;
        }

        var looked = new Dictionary<string, CloudItem>(StringComparer.Ordinal);
        foreach (var item in needed)
        {
            var found = await _rc.StatAsync(_remote, item.RelativePath, Listing(), cancellationToken).ConfigureAwait(false);
            CheckSupplement(item, found);
            looked[item.Path] = found!;
        }

        return items.Select(item => looked.GetValueOrDefault(item.Path, item)).ToList();
    }

    /// <summary>
    /// Starts what runs beside the drive once it is connected and watched, as
    /// Nextcloud does on start: the deletes and renames the journal kept, and
    /// what changed here while the service was not running, go with the first
    /// run, which starts now; then a full run every interval.
    /// </summary>
    public void StartBackgroundSync()
    {
        if (_scheduler is null)
        {
            return;
        }

        LoadPendingOperations();
        _ = Task.Run(() =>
        {
            try
            {
                if (!IsSimulated)
                {
                    DiscoverLocalChanges();
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ReportProblem($"Looking for changes made while OpenCfDrive was not running failed: {ex.Message}");
            }

            _scheduler.Start();
        });
    }

    /// <summary>
    /// Syncs now (the app's or a script's "sync now"): the local changes, then
    /// a look at the server, at every folder it keeps current however long
    /// each was to wait. Completes once that run has finished.
    /// </summary>
    public Task SyncNowAsync()
    {
        // Only drop expired probe cursors. Never clear a risk receipt,
        // a queue notification or a review requirement here.
        if (RootCurrent()) _store.RestartExpiredChecks();
        _pollSchedule.MakeAllDue();
        _retries.MakeAllDue();
        return _scheduler?.SyncNowAsync() ?? Task.CompletedTask;
    }

    /// <summary>
    /// A sync run as the interval starts one, now: the local changes, then a
    /// look at the folders that are due. Completes once that run has finished.
    /// </summary>
    public Task ScheduledSyncAsync() => _scheduler?.SyncNowAsync() ?? Task.CompletedTask;

    /// <summary>How many folders the background sync keeps current (as of its last run).</summary>
    public int FoldersKeptCurrent => _keptCurrent.Count;

    /// <summary>How many of those it lists within <paramref name="within"/> from now.</summary>
    public int FoldersDueWithin(TimeSpan within) => _pollSchedule.CountDueWithin(_keptCurrent, within);

    /// <summary>
    /// The folders that hold what was changed or downloaded here are in use:
    /// the background sync looks at them every interval again.
    /// </summary>
    private void TouchFolderOf(string localPath)
    {
        var relative = Path.IsPathRooted(localPath) ? RelativeOf(localPath) : localPath.Replace('\\', '/');
        if (relative.StartsWith("..", StringComparison.Ordinal))
        {
            return;
        }

        // The item itself in case it is a folder, and the folder it is in.
        _pollSchedule.Touch(relative.Trim('/'));
        _pollSchedule.Touch(FolderPollSchedule.ParentOf(relative));
    }

    /// <summary>
    /// One sync run, as Nextcloud's: the local changes since the last run go
    /// to the server as one plan, then what listings found changed on the
    /// server is applied. A full run then looks at every listed folder too
    /// (cloud mode; mock mode never looks at the server after startup).
    /// One run at a time, so none of this runs beside another part of it.
    /// </summary>
    private async Task RunAsync(bool full, CancellationToken cancellationToken)
    {
        QueueRetries();
        await SendLocalChangesAsync(cancellationToken).ConfigureAwait(false);

        foreach (var directory in _pendingDiffs.Keys.ToList())
        {
            // Shell observations may predate a local upload, failure or recovery.
            await RefreshDirectoryAsync(directory, cancellationToken).ConfigureAwait(false);
        }

        if (full && !IsSimulated)
        {
            await SyncRemoteAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Sends the local changes reported since the last run as one plan (see
    /// <see cref="LocalChangePlanner"/>): moves in the order they were made,
    /// then deletes (a folder's as one), new folders (parents first), then
    /// uploads, a few at a time. Offline nothing is sent and everything waits;
    /// a server that stops answering midway stops the run, and what is left
    /// waits for the next one. A change that fails otherwise is logged and
    /// dropped, as before.
    /// </summary>
    internal async Task SendLocalChangesAsync(CancellationToken cancellationToken)
    {
        RequireHealthyScope();
        if (_changes.IsEmpty)
        {
            SetWaiting(0);
            return;
        }

        var plan = LocalChangePlanner.Plan(_changes.Pending(), this, DateTimeOffset.UtcNow);
        CheckPlan(plan);
        foreach (var dropped in plan.Dropped)
        {
            if (dropped.Reason is not null)
            {
                _log?.Invoke(dropped.Reason);
            }

            // Nothing to send (the client's own write, gone again, or with its
            // folder): no state stays on the file for it.
            ClearStates(dropped.Changes);
            _changes.Complete(dropped.Changes);
        }

        // Where something was really changed here (not the client's own
        // writes, which the plan dropped), the folder is in use. Asked of the
        // disk once per file: the same uploads are marked as waiting below.
        var changedUploads = plan.Uploads.Where(u => HasUnsyncedLocalChanges(u.LocalPath)).ToList();
        foreach (var path in plan.Moves.SelectMany(m => new[] { m.OldLocalPath, m.NewLocalPath })
                     .Concat(plan.Deletes.Select(d => d.LocalPath))
                     .Concat(plan.Folders.Select(f => f.LocalPath))
                     .Concat(changedUploads.Select(u => u.LocalPath)))
        {
            TouchFolderOf(path);
        }

        if (_server is { IsOnline: false })
        {
            ReportKeptOffline(plan);
            _server.CheckNow();
            return;
        }

        SetWaiting(0);

        // "Waiting to upload" is shown where the plan has something to send,
        // not for every file event: most of those are the client's own writes,
        // which the plan drops.
        foreach (var move in plan.Moves)
        {
            _itemStates.WaitingToUpload(move.NewLocalPath);
        }

        // A folder made here is no placeholder until the server has it.
        foreach (var folder in plan.Folders.Where(f => Directory.Exists(f.LocalPath) && !_placeholders.QueryState(f.LocalPath).IsPlaceholder))
        {
            _itemStates.WaitingToUpload(folder.LocalPath);
        }

        foreach (var upload in changedUploads)
        {
            _itemStates.WaitingToUpload(upload.LocalPath);
        }

        // New items found on the way (a folder moved in, or renamed before the
        // server had it) join the plan's later steps.
        var folders = new Queue<PlannedItem>(plan.Folders);
        var uploads = new List<PlannedItem>(plan.Uploads);
        void Follow(string localPath)
        {
            if (Directory.Exists(localPath))
            {
                folders.Enqueue(new PlannedItem(localPath, []));
                AddSending(1);
            }
            else if (File.Exists(localPath) && !uploads.Any(u => LocalChanges.Same(u.LocalPath, localPath)))
            {
                uploads.Add(new PlannedItem(localPath, []));
                AddSending(1);
            }
        }

        var steps = plan.Moves.Count + plan.Deletes.Count + plan.Folders.Count + plan.Uploads.Count;
        if (steps > 0)
        {
            _log?.Invoke(
                $"Local changes: {plan.Moves.Count} move(s), {plan.Deletes.Count} delete(s), " +
                $"{plan.Folders.Count} new folder(s), {plan.Uploads.Count} upload(s).");
        }

        SetSending(steps);
        try
        {
            foreach (var move in plan.Moves)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await StepAsync(move.From, $"Rename propagation failed for '{move.RemotePath}'", "Renaming it on the server failed.", async () =>
                {
                    if (!await RenameRemoteAsync(move.RemotePath, move.NewLocalPath, move.Source, move.From).ConfigureAwait(false))
                    {
                        Follow(move.NewLocalPath);
                        if (File.Exists(move.NewLocalPath))
                        {
                            ForgetNotSent(move.OldLocalPath); // sent under its new name
                        }
                    }
                    else if (File.Exists(move.NewLocalPath) &&
                             (_retries.Has(move.OldLocalPath) || (!IsSimulated && !_placeholders.QueryState(move.NewLocalPath).IsPlaceholder)))
                    {
                        // Its edit failed and waits under the old name. Or:
                        // renamed just as its upload finished, before it was
                        // made a placeholder; the upload step makes it one
                        // (and sends it only if it changed since).
                        Follow(move.NewLocalPath);
                        ForgetNotSent(move.OldLocalPath);
                    }
                }).ConfigureAwait(false);
            }

            foreach (var delete in plan.Deletes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var remotePath = delete.IsDirectory ? delete.RemotePath.TrimEnd('/') + "/" : delete.RemotePath;
                await StepAsync(delete.From, $"Delete propagation failed for '{remotePath}'", "Deleting it on the server failed.",
                    () => PropagateDeletionAsync(remotePath, delete.From, moveOut: false)).ConfigureAwait(false);
                ForgetNotSent(delete.LocalPath);
            }

            while (folders.TryDequeue(out var folder))
            {
                cancellationToken.ThrowIfCancellationRequested();
                await StepAsync(folder.From, $"Upload failed for folder '{RelativeOf(folder.LocalPath)}'", "Creating the folder on the server failed.", async () =>
                {
                    foreach (var inside in await CreateRemoteFolderAsync(folder.LocalPath).ConfigureAwait(false))
                    {
                        Follow(inside);
                    }
                }, folder.LocalPath).ConfigureAwait(false);
            }

            using var slots = new SemaphoreSlim(ParallelUploads);
            await Task.WhenAll(uploads.Select(async upload =>
            {
                await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    await StepAsync(upload.From, $"Upload failed for '{upload.LocalPath}'", "Upload failed.", async () =>
                    {
                        try
                        {
                            await SendFileAsync(upload.LocalPath, cancellationToken).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException && !File.Exists(upload.LocalPath))
                        {
                            // Renamed or deleted here while it was sent: that
                            // change was recorded, and the next run sends it.
                            _log?.Invoke($"'{RelativeOf(upload.LocalPath)}' was renamed or deleted here while it was sent; the next run sends that change.");
                        }
                    }, upload.LocalPath).ConfigureAwait(false);
                }
                finally
                {
                    slots.Release();
                }
            })).ConfigureAwait(false);
        }
        catch (Exception ex) when (_server is not null && ServerConnection.IsUnreachable(ex))
        {
            _server.Failed(ex.Message);
            ReportKeptOffline(LocalChangePlanner.Plan(_changes.Pending(), this, DateTimeOffset.UtcNow));
        }
        finally
        {
            SetSending(0);
        }
    }

    /// <summary>How often a file that was lost on its way is sent again at once.</summary>
    private const int Resends = 2;

    /// <summary>
    /// Sends a file, again at once if it was lost on its way (the connection
    /// broke, and the server said nothing). Each time as from the start, so
    /// what the server has meanwhile is looked at first, which rclone's own
    /// tries do not do. What fails after that waits (<see cref="UploadRetries"/>).
    /// </summary>
    private async Task SendFileAsync(string localPath, CancellationToken cancellationToken)
    {
        for (var resends = 0; ; resends++)
        {
            try
            {
                await UploadAsync(localPath, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (UploadFailedException ex) when (!ex.Answered && resends < Resends)
            {
                _log?.Invoke($"'{RelativeOf(localPath)}' was lost on its way and is sent again: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// One step of the plan; its changes are done with once it has run, or
    /// failed for any reason but an unreachable server. A failure is shown on
    /// the file (except while offline, when it is still waiting to upload).
    /// </summary>
    /// <param name="failure">What failed, for the log.</param>
    /// <param name="failed">What failed, for the user: "Upload failed."</param>
    /// <param name="sent">The file or folder the step sends: tried again later if it fails.</param>
    private async Task StepAsync(IReadOnlyList<LocalChange> from, string failure, string failed, Func<Task> step, string? sent = null)
    {
        try
        {
            await step().ConfigureAwait(false);
            if (sent is not null)
            {
                _retries.Forget(sent);
                _transfers.RemoveNotSent(path => LocalChanges.Same(LocalPathOf(path), sent));
            }

            ClearStates(from);
        }
        catch (Exception ex) when (ex is SyncHeldException ||
            (sent == null && ex is not MoveRefusedException &&
             from.Any(c => c.JournalId != 0 && c.Kind == LocalChangeKind.Renamed)) ||
            (sent == null && ex is not RemovalRefusedException &&
             from.Any(c => c.JournalId != 0 && c.Kind == LocalChangeKind.Deleted)))
        {
            // A journal entry stays pending until the outcome is known.
            ReportProblem("A pending change could not be confirmed. Synchronization paused.");
            throw;
        }
        catch (IOException ex) when (sent is not null && IsInUse(ex))
        {
            var isNew = _retries.InUse(sent);
            if (File.Exists(sent))
            {
                _itemStates.OpenElsewhere(sent);
                _transfers.NotSent(RelativeOf(sent), SizeOf(sent), TransferState.Waiting, null, null);
            }

            if (isNew)
            {
                _log?.Invoke($"'{RelativeOf(sent)}' is open in another program; it is sent once that closes it.");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !(_server is not null && ServerConnection.IsUnreachable(ex)))
        {
            // Told once; a later try that fails the same way is only logged.
            var told = false;
            if (sent is not null)
            {
                var (retry, isNew) = _retries.Failed(sent, ex.Message);
                told = !isNew;
                if (File.Exists(sent))
                {
                    _transfers.NotSent(RelativeOf(sent), SizeOf(sent), TransferState.Failed, retry.Reason, retry.At);
                }

                _log?.Invoke($"'{RelativeOf(sent)}' is tried again in {retry.Wait}.");
            }

            // Marked before it is told: the app, told, lists them.
            var problem = $"{failed} {ProblemText.Reason(ex.Message)}";
            foreach (var localPath in ChangedPaths(from).Append(sent ?? "").Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (File.Exists(localPath) || Directory.Exists(localPath))
                {
                    _itemStates.CouldNotSync(localPath, ex.Message, problem);
                }
            }

            if (told)
            {
                _log?.Invoke($"{failure}, again: {ex.Message}");
            }
            else
            {
                ReportProblem($"{failure}: {ex.Message}");
            }
        }

        _changes.Complete(from);
        AddSending(-1);
    }

    /// <summary>The local paths a plan step touched (a rename has both names).</summary>
    private static IEnumerable<string> ChangedPaths(IReadOnlyList<LocalChange> from)
    {
        foreach (var change in from)
        {
            yield return change.LocalPath;
            if (change.NewLocalPath is not null)
            {
                yield return change.NewLocalPath;
            }
        }
    }

    /// <summary>
    /// Done with <paramref name="from"/>: their files show no state, unless
    /// another change of the file still waits (one reported again while this
    /// was sent, or put back because the file was still downloading).
    /// </summary>
    private void ClearStates(IReadOnlyList<LocalChange> from)
    {
        foreach (var localPath in ChangedPaths(from).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!_changes.HasChangeFor(localPath, from))
            {
                _itemStates.Clear(localPath);
            }
        }
    }

    /// <summary>
    /// The file reached the server, or has nothing to send: it shows no
    /// state, unless a change of it still waits. Inside a plan step that is
    /// the step's own change, so the step clears it once done (ClearStates).
    /// </summary>
    private void ClearState(string localPath)
    {
        if (!_changes.HasChangeFor(localPath))
        {
            _itemStates.Clear(localPath);
        }
    }

    /// <summary>Says once per change what waits for the server, as before, and counts it.</summary>
    private void ReportKeptOffline(LocalChangePlan plan)
    {
        SetWaiting(plan.Moves.Count + plan.Deletes.Count + plan.Folders.Count +
                   plan.Uploads.Count(u => HasUnsyncedLocalChanges(u.LocalPath)));

        bool First(IReadOnlyList<LocalChange> from)
        {
            lock (_reportedOffline)
            {
                return from.Count(c => _reportedOffline.Add(c.Seq)) > 0;
            }
        }

        foreach (var move in plan.Moves.Where(m => First(m.From)))
        {
            _log?.Invoke($"Offline: '{move.RemotePath}' is renamed to '{RelativeOf(move.NewLocalPath)}' on the server once it answers.");
        }

        foreach (var delete in plan.Deletes.Where(d => First(d.From)))
        {
            _log?.Invoke($"Offline: '{delete.RemotePath}' is deleted on the server once it answers.");
        }

        foreach (var folder in plan.Folders.Where(f => First(f.From)))
        {
            _log?.Invoke($"Offline: folder '{RelativeOf(folder.LocalPath)}' is created on the server once it answers.");
        }

        foreach (var upload in plan.Uploads.Where(u => HasUnsyncedLocalChanges(u.LocalPath) && First(u.From)))
        {
            // FileSystemWatcher is not guaranteed to report edits made through
            // a hydrated Cloud Files placeholder. The offline plan is the
            // authoritative point at which we know the upload is waiting, so
            // also set the Explorer state here.
            _itemStates.WaitingToUpload(upload.LocalPath);
            _log?.Invoke($"Offline: '{RelativeOf(upload.LocalPath)}' is uploaded once the server answers.");
        }
    }

    LocalItem? ILocalSide.Find(string localPath)
    {
        if (Directory.Exists(localPath))
        {
            return new LocalItem(true, _placeholders.QueryState(localPath).FileId, 0, default);
        }

        var info = new FileInfo(localPath);
        return info.Exists
            ? new LocalItem(false, _placeholders.QueryState(localPath).FileId, info.Length, info.LastWriteTimeUtc)
            : null;
    }

    bool ILocalSide.IsHydrating(string localPath) => _connection?.IsHydratingUnder(localPath) == true;

    bool ILocalSide.IsOwnWrite(string localPath) => IsProviderWrite(localPath) && !HasUnsyncedLocalChanges(localPath);

    /// <summary>
    /// A delete Cloud Files reported. One the server made, carried out here,
    /// is not sent back.
    /// </summary>
    private void RecordNotifiedDelete(string localPath, string remotePath, long fileId, bool isDirectory)
    {
        if (!IsServerDelete(remotePath))
        {
            _changes.Deleted(localPath, remotePath, fileId, isDirectory);
            ClearState(localPath);
        }
    }

    /// <summary>
    /// One background sync run, the counterpart of a Nextcloud sync run's
    /// remote discovery for the folders this PC has listed. A folder that
    /// holds something local (the root, a pinned folder, a downloaded, kept or
    /// edited file) is kept current: listed, parents first, one at a time,
    /// never recursively, and what changed on the server is applied: new items
    /// appear, changed files take the new version (keeping a local edit as a
    /// conflict copy), and deleted ones go. Not every one at every run: the
    /// server has no cheap way to say that nothing changed (Nextcloud asks for
    /// one ETag), so a folder whose listing keeps coming back the same is
    /// listed less and less often, and at every run again once it changes or
    /// is used here (<see cref="FolderPollSchedule"/>). "Sync now" and coming
    /// back online list them all. A folder that holds nothing local
    /// is online-only: it is not listed; once it is older than the poll
    /// interval it is given on-demand population again, and Windows lists it
    /// from the server when it is next opened. Folders never opened are left
    /// to be listed when they are. Offline, nothing is asked; the connection
    /// check runs instead.
    /// </summary>
    private async Task SyncRemoteAsync(CancellationToken cancellationToken)
    {
        if (_server is { IsOnline: false })
        {
            _server.CheckNow();
            return;
        }

        // The run sent the local changes before this, so no listing takes
        // what they change for the server's current state.
        var relistAge = SyncScheduler.ConfiguredRelistAge();
        var local = LocalDirectories();
        var listed = ListedDirectories().ToList();
        var keptCurrent = listed.Where(directory => local.Contains(directory) || IsPinnedFolder(directory)).ToList();
        _keptCurrent = keptCurrent;
        _pollSchedule.Retain(listed.ToHashSet(StringComparer.OrdinalIgnoreCase));

        // A folder the server no longer had is not listed any more once the
        // folder above removed it here: forgotten, so one of that name that
        // comes back and goes again is not said to be a problem at once.
        _notFound.IntersectWith(listed);

        // Those that are due; one whose listing has not changed for a while
        // waits longer each time (see FolderPollSchedule).
        if (!await _pollSchedule.RunAsync(keptCurrent, RefreshDirectoryAsync, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        foreach (var directory in listed.Except(keptCurrent, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Online-only: nothing here would be lost by asking the server
            // only when it is opened. Leave it fully populated until it is
            // older than the relist age, then let the next opening list it.
            if (_listedAt.TryGetValue(directory, out var listedAt) &&
                DateTimeOffset.UtcNow - listedAt < relistAge)
            {
                continue;
            }

            if (_placeholders.EnableOnDemandPopulation(LocalPathOf(directory)))
            {
                _log?.Invoke($"'{RelativeOf(LocalPathOf(directory))}' holds nothing local; it is listed from the server when it is next opened.");
            }
        }
    }

    /// <summary>
    /// The folders a sync run keeps listing, as server paths ("" for the
    /// root): each holds, at any depth below it, something whose local copy a
    /// server change could not simply replace or drop: a downloaded, kept or
    /// edited file, a plain local file, or a change made here not sent yet.
    /// Any depth, so a server delete or rename of a folder above a downloaded
    /// file is still seen. Worked out once per run (see
    /// <see cref="LocalDirectories(SqliteMetadataStore, string, bool, Func{string, bool})"/>).
    /// A pinned folder counts too; that is checked per listed folder
    /// (<see cref="IsPinnedFolder"/>).
    /// </summary>
    private HashSet<string> LocalDirectories()
    {
        var local = LocalDirectories(_store, _syncRootPath, IsSimulated, CloudPlaceholderService.HasLocalData);
        foreach (var change in _changes.Pending())
        {
            foreach (var path in change.NewLocalPath is null ? [change.LocalPath] : new[] { change.LocalPath, change.NewLocalPath })
            {
                var relative = RelativeOf(path);
                if (!relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative))
                {
                    // The item itself, in case it is a folder, and every folder above it.
                    AddWithParents(local, relative);
                }
            }
        }

        return local;
    }

    /// <summary>
    /// The folders holding local data at any depth, from one pass over the
    /// store: a file the provider downloaded (also "Always keep"), or one
    /// whose data is on this PC by its attributes (one lookup each, no handle
    /// opened), which also takes in edits and plain files the store knows.
    /// In mock mode also plain files the store does not know yet.
    /// </summary>
    internal static HashSet<string> LocalDirectories(
        SqliteMetadataStore store,
        string syncRootPath,
        bool simulated,
        Func<string, bool> hasLocalData)
    {
        // The root is always kept current: it is what Explorer opens first.
        var local = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { string.Empty };
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in store.GetAll())
        {
            if (row.IsDirectory)
            {
                continue;
            }

            known.Add(row.LocalPath);
            if ((row.IsHydrated && File.Exists(row.LocalPath)) || hasLocalData(row.LocalPath))
            {
                AddWithParents(local, FolderPollSchedule.ParentOf(row.RemotePath));
            }
        }

        if (simulated && Directory.Exists(syncRootPath))
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(syncRootPath, "*", SearchOption.AllDirectories).Where(f => !known.Contains(f)))
                {
                    AddWithParents(local, FolderPollSchedule.ParentOf(Path.GetRelativePath(syncRootPath, file).Replace('\\', '/')));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Unreadable: the folders found so far stand.
            }
        }

        return local;
    }

    /// <summary>For tests: whether a sync run keeps listing this folder.</summary>
    internal static bool HoldsLocalFiles(
        SqliteMetadataStore store,
        string syncRootPath,
        string directory,
        bool simulated = false,
        Func<string, bool>? hasLocalData = null)
    {
        var relative = directory.Trim('/');
        return relative.Length == 0 ||
               IsPinned(Path.Combine(syncRootPath, relative.Replace('/', Path.DirectorySeparatorChar))) ||
               LocalDirectories(store, syncRootPath, simulated, hasLocalData ?? CloudPlaceholderService.HasLocalData).Contains(relative);
    }

    /// <summary>"Always keep on this device" on the folder itself.</summary>
    private bool IsPinnedFolder(string directory) => directory.Length > 0 && IsPinned(LocalPathOf(directory));

    private static bool IsPinned(string localDirectory)
    {
        try
        {
            return Directory.Exists(localDirectory) && (File.GetAttributes(localDirectory) & PinnedAttribute) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unreadable: treat it as local rather than risk missing a change.
            return true;
        }
    }

    /// <summary>Adds a folder and every folder above it, up to the root.</summary>
    private static void AddWithParents(HashSet<string> folders, string relative)
    {
        // A folder already there came with its parents.
        for (var folder = relative.Trim('/'); folders.Add(folder) && folder.Length > 0; folder = FolderPollSchedule.ParentOf(folder))
        {
        }
    }

    /// <summary>
    /// The folders Windows has had listed (fully populated directory
    /// placeholders; the platform keeps that state on disk), parents first.
    /// </summary>
    private IEnumerable<string> ListedDirectories() =>
        _store.GetDirectories()
            .Select(row => row.RemotePath.TrimEnd('/'))
            .Prepend(string.Empty)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(directory => directory.Length == 0 ? 0 : directory.Count(c => c == '/') + 1)
            .Where(directory => IsListed(LocalPathOf(directory)));

    private bool IsListed(string localDirectory) =>
        Directory.Exists(localDirectory) &&
        _placeholders.QueryState(localDirectory) is { IsPlaceholder: true, Partial: false };

    private string LocalPathOf(string relative) =>
        relative.Length == 0
            ? _syncRootPath
            : Path.Combine(_syncRootPath, relative.TrimEnd('/').Replace('/', Path.DirectorySeparatorChar));

    /// <summary>
    /// Lists one listed folder and applies what changed.
    /// <see cref="FolderCheck.Unreachable"/> when the server could not be
    /// reached: the drive is offline and the run stops.
    /// <see cref="FolderCheck.NotFound"/> when the server has no such folder
    /// any more: the run then lists the folder above, which removes it here.
    /// </summary>
    private async Task<FolderCheck> RefreshDirectoryAsync(string directory, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(LocalPathOf(directory)))
        {
            _notFound.Remove(directory);
            return FolderCheck.Gone; // removed by a listing above it in this run
        }

        IReadOnlyList<PlaceholderEntry> entries;
        try
        {
            entries = _server is { } server
                ? await server.RunAsync(
                    token => ListNewRemoteEntriesAsync(directory, token),
                    SyncRootConnection.BackgroundListingLimit,
                    $"the listing of '{directory}'",
                    cancellationToken).ConfigureAwait(false)
                : await ListWithoutServerCheckAsync(directory, cancellationToken).ConfigureAwait(false);
            _server?.Succeeded();
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            var reason = ex.Message;
            if (ServerConnection.IsUnreachable(ex))
            {
                _server?.Failed(reason);
                return FolderCheck.Unreachable;
            }

            // Deleted or renamed on the server since the folder above was
            // last listed (which can be a while ago: see
            // FolderPollSchedule): the run lists that one now, and its
            // listing removes this folder here. Said as a problem only
            // if the folder above still lists it.
            if (directory.Length > 0 && IsNotFound(ex) && _notFound.Add(directory))
            {
                _log?.Invoke($"The server returned 404 for '{directory}'; rechecking its parent.");
                return FolderCheck.NotFound;
            }

            ReportProblem($"Background sync could not list '{directory}' ({reason}); the next run tries again.");
            return IsNotFound(ex) && directory.Length > 0 ? FolderCheck.NotFound : FolderCheck.Failed;
        }

        _notFound.Remove(directory);

        if (entries.Count > 0)
        {
            var items = entries
                .Select(entry => new RcloneItemMetadata(
                    entry.FileIdentity,
                    directory.Length == 0 ? entry.RelativeName : $"{directory}/{entry.RelativeName}",
                    entry.Size,
                    entry.ModifiedUtc,
                    entry.IsDirectory))
                .ToList();
            var result = _placeholders.CreatePlaceholders(_syncRootPath, items);
            _log?.Invoke(
                $"Server added in '{directory}': {string.Join(", ", entries.Select(e => e.RelativeName))}" +
                (result.Failed > 0 ? $" ({result.Failed} could not be shown: {string.Join("; ", result.Errors)})." : "."));

            // A window open on the folder would not show them: Explorer is
            // not told of placeholders made this way.
            if (result.Created > 0)
            {
                _folderChanged(LocalPathOf(directory));
            }
        }

        await ApplyServerChangesAsync(directory).ConfigureAwait(false);
        return FolderCheck.Listed;
    }

    /// <summary>A background listing where no server state is kept: within its limit alone.</summary>
    private async Task<IReadOnlyList<PlaceholderEntry>> ListWithoutServerCheckAsync(string directory, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(SyncRootConnection.BackgroundListingLimit);
        return await ListNewRemoteEntriesAsync(directory, limit.Token).ConfigureAwait(false);
    }

    /// <summary>rclone's answer for a folder the server does not have (404).</summary>
    private static bool IsNotFound(Exception ex) =>
        ex is System.Net.Http.HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound } ||
        (ex.InnerException is { } inner && IsNotFound(inner));

    /// <summary>
    /// True when the server's copy is not the one this client last saw: a
    /// known file changed or gone, or a file at a path this client never saw.
    /// </summary>
    private static bool ServerMovedOn(FileRecord? record, CloudItem? server) =>
        record is null
            ? server is { IsDirectory: false }
            : server is null || server.IsDirectory || DiffersFromServer(record, server);

    private static bool DiffersFromServer(FileRecord record, CloudItem item) =>
        FileVersions.Differs(record.Size, record.ModifiedUtc, record.Hash, item.Size, item.ModifiedTime, item.Hash);

    /// <summary>
    /// Applies what the last listing of a directory found, as Nextcloud does:
    /// files deleted on the server are deleted locally, files changed on the
    /// server get their new size/time and drop their local copy. A local
    /// change that has not reached the server is never lost: an edited file
    /// the server changed too is kept as a conflict copy, and one the server
    /// deleted is uploaded again. Only the client's own upload or rename still
    /// on its way is waited for (the listing may predate it); the upload then
    /// checks the server itself.
    /// </summary>
    internal async Task ApplyServerChangesAsync(string relativeDirectory)
    {
        await _applyGate.WaitAsync().ConfigureAwait(false);
        try
        {
            RequireHealthyScope();
            if (!_pendingDiffs.TryGetValue(relativeDirectory, out var diff)) return;
            CheckIncoming(diff);
            if (!_pendingDiffs.TryRemove(new KeyValuePair<string, DirectoryDiff>(relativeDirectory, diff))) return;
            foreach (var record in diff.Deleted)
            {
                if (record.IsDirectory)
                {
                    ApplyServerDirectoryDelete(record, diff.ListedAt);
                }
                else if (!IsOwnChangeInFlight(record.LocalPath, record.RemotePath, diff.ListedAt))
                {
                    ApplyServerFileDelete(record);
                }
            }

            foreach (var change in diff.Changed)
            {
                if (!IsOwnChangeInFlight(change.Record.LocalPath, change.Record.RemotePath, diff.ListedAt))
                {
                    await ApplyServerVersionAsync(change.Record.LocalPath, change.Record.RemotePath, change.Size, change.ModifiedUtc, change.Hash).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            ReportProblem($"Applying server changes in '{relativeDirectory}' failed: {ex.Message}");
        }
        finally
        {
            _applyGate.Release();
        }
    }

    /// <summary>
    /// The file is gone from the server, so it goes locally too; the local
    /// delete is not sent back. One with local changes the server never got
    /// stays and is uploaded again instead (Nextcloud restores it the same way).
    /// </summary>
    private void ApplyServerFileDelete(FileRecord record)
    {
        if (!RootCurrent() || !SameRow(record, _store.GetByRemotePath(record.RemotePath))) throw new SyncHeldException();
        var existed = KnownPath(record.LocalPath, directory: false);
        if (HasUnsyncedLocalChanges(record.LocalPath))
        {
            RestoreToServer(record, "deleted it");
            return;
        }

        _serverDeletes[record.RemotePath] = DateTimeOffset.UtcNow;
        try
        {
            var removing = KnownPath(record.LocalPath, directory: false);
            if (removing)
            {
                if (!existed || !RootCurrent() || _changes.HasChangeFor(record.LocalPath) ||
                    HasUnsyncedLocalChanges(record.LocalPath)) throw new SyncHeldException();
                File.Delete(record.LocalPath);
            }

            if (!RootCurrent() || KnownPath(record.LocalPath, directory: false)) throw new SyncHeldException();
            _store.DeleteByRemotePath(record.RemotePath, confirmedLocalRemoval: removing);
            _log?.Invoke($"Server deleted '{record.RemotePath}'; removed the local file.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Typically open in another program. The row stays, so the next
            // listing of this directory tries again.
            _serverDeletes.TryRemove(record.RemotePath, out _);
            ReportProblem($"Server deleted '{record.RemotePath}', but the local file could not be removed: {ex.Message}");
        }
    }

    /// <summary>
    /// A remote without empty folders never lists one: an empty folder here
    /// that is absent there was not deleted.
    /// </summary>
    private bool IsEmptyFolderTheServerCannotKeep(FileRecord record)
    {
        try
        {
            return record.IsDirectory && !_remoteKeepsEmptyFolders && Directory.Exists(record.LocalPath) &&
                   !Directory.EnumerateFileSystemEntries(record.LocalPath).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// The folder is gone from the server, so it goes locally too. Files in
    /// it with local changes the server never got stay, with the folders
    /// they are in, and are uploaded again (as Nextcloud keeps them); only
    /// the rest goes. The client's own upload or rename still on its way is
    /// waited for.
    /// </summary>
    private void ApplyServerDirectoryDelete(FileRecord record, DateTimeOffset listedAt)
    {
        var prefix = record.RemotePath.TrimEnd('/') + "/";

        if (IsEmptyFolderTheServerCannotKeep(record))
        {
            return;
        }

        var edited = new List<string>();
        var (files, folders) = InspectSubtree(record.LocalPath);
        if (KnownPath(record.LocalPath, directory: true))
        {
            // Only enumerations by other processes are forwarded to the
            // provider, so this sees exactly what is on disk.
            foreach (var file in files)
            {
                if (IsOwnChangeInFlight(file, RelativeOf(file), listedAt))
                {
                    _log?.Invoke($"Server deleted folder '{prefix}', but '{RelativeOf(file)}' is still being sent; the next listing deletes it.");
                    return;
                }

                if (HasUnsyncedLocalChanges(file))
                {
                    edited.Add(file);
                }
            }
        }

        if (edited.Count > 0)
        {
            KeepEditedInDeletedFolder(record, prefix, edited, files, folders);
            return;
        }

        _serverDeletes[prefix] = DateTimeOffset.UtcNow;
        try
        {
            var removing = KnownPath(record.LocalPath, directory: true);
            if (removing)
            {
                // A new arrival must prevent removal, never be swept up.
                foreach (var file in files)
                {
                    if (!RootCurrent() || HasUnsyncedLocalChanges(file) ||
                        IsOwnChangeInFlight(file, RelativeOf(file), listedAt)) throw new SyncHeldException();
                    File.Delete(file);
                }
                foreach (var folder in folders) Directory.Delete(folder);
                Directory.Delete(record.LocalPath);
            }

            if (!RootCurrent() || KnownPath(record.LocalPath, directory: true)) throw new SyncHeldException();
            _store.DeleteTree(prefix);
            _store.DeleteByRemotePath(record.RemotePath, confirmedLocalRemoval: removing);
            _log?.Invoke($"Server deleted folder '{prefix}'; removed the local folder.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _serverDeletes.TryRemove(prefix, out _);
            ReportProblem($"Server deleted folder '{prefix}', but the local folder could not be removed: {ex.Message}");
        }
    }

    /// <summary>
    /// Deleted folder, edited files: those files and their folders stay and
    /// are uploaded again; every other file goes, and so do folders left
    /// empty. Rows go for what is deleted and for the kept files (which are
    /// new to the server now); the folders kept keep theirs.
    /// </summary>
    private void KeepEditedInDeletedFolder(FileRecord record, string prefix, IReadOnlyList<string> edited,
        List<string> files, List<string> folders)
    {
        var keep = new HashSet<string>(edited, StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            if (keep.Contains(file))
            {
                continue;
            }

            var remotePath = RelativeOf(file);
            _serverDeletes[remotePath] = DateTimeOffset.UtcNow;
            try
            {
                if (!RootCurrent() || HasUnsyncedLocalChanges(file) || _changes.HasChangeFor(file))
                    throw new SyncHeldException();
                File.Delete(file);
                _store.DeleteByRemotePath(remotePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _serverDeletes.TryRemove(remotePath, out _);
                ReportProblem($"Server deleted '{remotePath}', but the local file could not be removed: {ex.Message}");
                throw;
            }
        }

        foreach (var directory in folders)
        {
            if (!Directory.EnumerateFileSystemEntries(directory).Any())
            {
                var remotePath = RelativeOf(directory) + "/";
                _serverDeletes[remotePath] = DateTimeOffset.UtcNow;
                try
                {
                    Directory.Delete(directory);
                    _store.DeleteByRemotePath(remotePath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _serverDeletes.TryRemove(remotePath, out _);
                    throw;
                }
            }
        }

        // What stays is new to the server now: no rows, so no listing takes
        // it for deleted again; the uploads bring the folders back with them.
        _store.DeleteTree(prefix);
        _store.DeleteByRemotePath(record.RemotePath);
        foreach (var file in edited)
        {
            _log?.Invoke($"Server deleted folder '{prefix}', but '{RelativeOf(file)}' has local changes: it is kept and uploaded again.");
            _changes.Changed(file);
            _itemStates.WaitingToUpload(file);
        }
    }

    /// <summary>
    /// A file with local changes the server lost track of (it deleted the
    /// file, or its folder): the local version stays and is uploaded as new.
    /// </summary>
    private void RestoreToServer(FileRecord record, string what)
    {
        _store.DeleteByRemotePath(record.RemotePath);
        _log?.Invoke($"Server {what} '{record.RemotePath}', which has local changes: they are kept and uploaded again.");
        _changes.Changed(record.LocalPath);
        _itemStates.WaitingToUpload(record.LocalPath);
    }

    /// <summary>
    /// Keeps the local version of a file the server changed too: a copy of
    /// it next to it, named like Nextcloud's conflict copies, which is
    /// uploaded as a file of its own (OneDrive and Nextcloud keep both).
    /// A copy kept already of the file as it is now is used again: the
    /// server's version could not be put in place then (the file was in
    /// use), and this is the next try. Returns the copy's path, or null if it
    /// could not be made.
    /// </summary>
    private string? KeepConflictCopy(string localPath, string remotePath)
    {
        try
        {
            if (ConflictCopies.KeptCopyOf(localPath) is { } kept)
            {
                _log?.Invoke($"Conflict: '{remotePath}' changed here and on the server; this PC's version is kept as '{RelativeOf(kept)}' already.");
                return kept;
            }

            var copy = ConflictCopies.PathFor(localPath, File.GetLastWriteTime(localPath));
            File.Copy(localPath, copy);
            _itemStates.ConflictCopy(copy);
            _store.RecordConflictCopy(remotePath, RelativeOf(copy));
            _log?.Invoke($"Conflict: '{remotePath}' changed here and on the server; the server's version keeps the name, this PC's is kept as '{RelativeOf(copy)}'.");
            return copy;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ReportProblem($"Conflict: '{remotePath}' changed here and on the server, and the local version could not be copied aside ({ex.Message}); it is kept as it is for now.");
            return null;
        }
    }

    /// <summary>
    /// The local copy is replaced by the server's version. A local change
    /// not yet sent is kept first as a conflict copy, and if it cannot be,
    /// nothing is replaced; unless it is the server's content already, which
    /// is no conflict (Nextcloud compares content hashes the same way). In
    /// cloud mode the file becomes a dehydrated placeholder with the server's
    /// size and time (a plain local file is made a placeholder first); in mock
    /// mode the server's bytes are written over it.
    /// What the file holds goes only if it is still as it was when this was
    /// decided: the step that replaces it checks the file's size and write
    /// time while no other program can open it, so a save made meanwhile is
    /// never thrown away. Such a file is left as it is and looked at again.
    /// </summary>
    /// <param name="hash">The server version's hash, when the remote keeps one.</param>
    /// <param name="compareContent">False when the caller has just found the content differs.</param>
    private async Task<bool> ApplyServerVersionAsync(
        string localPath,
        string remotePath,
        long size,
        DateTimeOffset? modifiedUtc,
        string? hash,
        bool compareContent = true,
        (long Length, DateTime WriteUtc)? expected = null)
    {
        // The file as it is when what to do with it is decided.
        if (CloudPlaceholderService.LocalVersion(localPath) is not { } seen ||
            expected.HasValue && expected.Value != seen)
        {
            return false;
        }

        if (HasUnsyncedLocalChanges(localPath))
        {
            if (compareContent && await IsServerContentAsync(localPath, hash).ConfigureAwait(false))
            {
                TakeAsInSync(localPath, remotePath, size, modifiedUtc, hash, seen);
                ClearState(localPath);
                return true;
            }

            if (KeepConflictCopy(localPath, remotePath) is null)
            {
                return false;
            }
        }

        RequireHealthyScope();
        _providerWrites[localPath] = DateTimeOffset.UtcNow;
        Replacement replaced;
        if (IsSimulated)
        {
            replaced = DownloadOver(localPath, remotePath, seen);
        }
        else
        {
            if (!_placeholders.QueryState(localPath).IsPlaceholder &&
                !_placeholders.ConvertToPlaceholder(localPath, CloudPlaceholderService.BuildFileIdentity(remotePath), markInSync: false))
            {
                ReportProblem($"Server changed '{remotePath}', but the local file could not be made a placeholder to take it.");
                return false;
            }

            var hr = _placeholders.UpdateFromRemote(localPath, size, modifiedUtc, discardLocalChanges: true, unchangedFrom: seen);
            replaced = CfApi.Succeeded(hr) ? Replacement.Done
                : hr == CloudPlaceholderService.ChangedSinceLookedAt ? Replacement.ChangedMeanwhile
                : Replacement.Failed;
            if (replaced == Replacement.Failed)
            {
                // Typically open in another program. The row keeps the old
                // metadata, so the next listing retries.
                ReportProblem($"Server changed '{remotePath}', but the local copy could not be updated: {HResult.Describe(hr)}.");
            }
        }

        if (replaced == Replacement.ChangedMeanwhile)
        {
            // Saved again meanwhile: that is a change of its own, which the
            // check before its upload compares with the server again (and,
            // the server's version being newer, keeps as a conflict copy).
            _log?.Invoke($"Server changed '{remotePath}', but the local file changed again meanwhile; it is left as it is and looked at again.");
            _changes.Changed(localPath);
            _itemStates.WaitingToUpload(localPath);
            return false;
        }

        if (replaced != Replacement.Done)
        {
            return false;
        }

        _store.UpdateRemoteMetadata(remotePath, size, modifiedUtc, dehydrated: !IsSimulated, hash);
        ClearState(localPath);
        _log?.Invoke($"Server changed '{remotePath}' ({size} bytes); local copy will be re-downloaded on next open.");
        return true;
    }

    /// <summary>Whether a local file surely holds the server's content (<see cref="HasServerContentAsync"/>).</summary>
    private async Task<bool> IsServerContentAsync(string localPath, string? serverHash) =>
        await HasServerContentAsync(localPath, serverHash).ConfigureAwait(false) == true;

    /// <summary>
    /// Whether a local file holds the server's content: its hash, of the
    /// type the remote keeps, made by rclone, equals the server's. Null when
    /// the remote keeps no hash or this version has none, and for a file not
    /// all here, which reading would download.
    /// </summary>
    private async Task<bool?> HasServerContentAsync(string localPath, string? serverHash)
    {
        if (_capabilities.HashType is not { } hashType || serverHash is null ||
            (!IsSimulated && (File.GetAttributes(localPath) & RecallOnDataAccessAttribute) != 0))
        {
            return null;
        }

        try
        {
            _rc ??= new RcloneRcClient(_rclone);
            var local = await _rc.HashLocalFileAsync(localPath, hashType).ConfigureAwait(false);
            return local is null ? null : FileVersions.SameHash($"{hashType}:{local}", serverHash);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or IOException or TaskCanceledException)
        {
            _log?.Invoke($"Could not hash '{RelativeOf(localPath)}' to compare it with the server's: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// The local file is the server's version already, though it changed on
    /// both sides (the same edit made twice, or saved again): it is recorded
    /// as in sync with no copy and nothing sent.
    /// </summary>
    /// <param name="compared">
    /// The file's size and write time from before its content was compared.
    /// They are what is recorded as in sync, not the file's as it is now: if
    /// it was saved again meanwhile, it no longer matches them and still
    /// counts as edited.
    /// </param>
    private void TakeAsInSync(string localPath, string remotePath, long size, DateTimeOffset? modifiedUtc, string? hash, (long Length, DateTime WriteUtc) compared)
    {
        var state = _placeholders.QueryState(localPath);
        _store.UpsertFile(
            remotePath: remotePath,
            localPath: localPath,
            fileIdentity: remotePath,
            fileId: state.FileId != 0 ? state.FileId : _store.GetByRemotePath(remotePath)?.FileId ?? 0,
            isPlaceholder: !IsSimulated,
            isDirectory: false,
            size: size,
            modifiedUtc: modifiedUtc,
            inSync: true,
            localSize: compared.Length,
            localWriteUtc: compared.WriteUtc,
            hash: hash);
        _localChangeAt[remotePath] = DateTimeOffset.UtcNow;
        _lastSyncedState[localPath] = compared;

        if (!IsSimulated)
        {
            var identity = CloudPlaceholderService.BuildFileIdentity(remotePath);
            if (state.IsPlaceholder)
            {
                _placeholders.MarkInSync(localPath, identity, compared.Length);
            }
            else
            {
                _placeholders.ConvertToPlaceholder(localPath, identity, markInSync: true);
            }
        }

        _log?.Invoke($"'{remotePath}' changed here and on the server to the same content: no conflict, nothing to send.");
    }

    /// <summary>How putting the server's version in place of a local file went.</summary>
    private enum Replacement
    {
        Done,
        Failed,

        /// <summary>The file changed since it was looked at, and was left as it is.</summary>
        ChangedMeanwhile,
    }

    /// <summary>
    /// Mock mode: writes the server's current bytes over the local file, if
    /// it still has the size and write time it had when this was decided. It
    /// is opened sharing nothing, so no other program has it open or can open
    /// it while it is checked and written.
    /// </summary>
    private Replacement DownloadOver(string localPath, string remotePath, (long Length, DateTime WriteUtc) unchangedFrom)
    {
        if (_serve is null)
        {
            return Replacement.Failed;
        }

        try
        {
            using (var source = _serve.OpenRangeAsync(remotePath, 0, -1).GetAwaiter().GetResult())
            using (var target = new FileStream(localPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                if (target.Length != unchangedFrom.Length || File.GetLastWriteTimeUtc(target.SafeFileHandle) != unchangedFrom.WriteUtc)
                {
                    return Replacement.ChangedMeanwhile;
                }

                target.SetLength(0);
                source.CopyTo(target);
            }

            RememberSyncedState(localPath);
            return Replacement.Done;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException)
        {
            ReportProblem($"Server changed '{remotePath}', but the local file could not be replaced: {ex.Message}");
            return Replacement.Failed;
        }
    }

    /// <summary>
    /// What is wrong with what the server has after an upload, or null: the
    /// size or, where the server keeps one, the hash is not the file's. A file
    /// written here since it was sent cannot be compared; that is a change of
    /// its own, sent next.
    /// </summary>
    private async Task<string?> FindWhatArrivedWrongAsync(string localPath, (long Length, DateTime WriteUtc) sent, CloudItem? arrived)
    {
        if (arrived is null)
        {
            return "The server took the file, but does not have it.";
        }

        // (A size below zero: the server has none to say, as for a Google document.)
        var wrong = arrived.Size >= 0 && arrived.Size != sent.Length
            ? $"What the server has is not what was sent: {arrived.Size} bytes instead of {sent.Length}."
            : await HasServerContentAsync(localPath, arrived.Hash).ConfigureAwait(false) == false
                ? "What the server has is not what was sent: as many bytes, but others."
                : null;
        return CloudPlaceholderService.LocalVersion(localPath) == sent ? wrong : null;
    }

    /// <summary>
    /// Whether what the server has after an upload that arrived wrong is
    /// surely from that upload, and no version that another PC put there
    /// since: it has the file's own time, where the server keeps times, or
    /// else is the beginning of the file. And nobody else writes a file under
    /// a conflict copy's name.
    /// </summary>
    private async Task<bool> IsOwnUploadAsync(
        string localPath, string relative, (long Length, DateTime WriteUtc) sent, CloudItem arrived, CancellationToken cancellationToken)
    {
        if (ConflictCopies.IsConflictCopy(Path.GetFileName(localPath)))
        {
            return true;
        }

        if (_capabilities.KeepsFileTimes)
        {
            return arrived.ModifiedTime is { } time && (time.UtcDateTime - sent.WriteUtc).Duration() < _capabilities.TimeTolerance;
        }

        return arrived.Size >= 0 && arrived.Size < sent.Length &&
               await IsBeginningOfAsync(localPath, relative, arrived.Size, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether the server's file of that size is the beginning of the local
    /// one: its first and last megabyte are compared, so that a large one is
    /// not downloaded for it.
    /// </summary>
    private async Task<bool> IsBeginningOfAsync(string localPath, string relative, long size, CancellationToken cancellationToken)
    {
        const int Part = 1024 * 1024;
        if (_serve is null)
        {
            return false;
        }

        try
        {
            using var local = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            foreach (var offset in new[] { 0, Math.Max(0, size - Part) }.Distinct())
            {
                var here = new byte[(int)Math.Min(Part, size - offset)];
                var there = new byte[here.Length];
                if (here.Length == 0)
                {
                    continue;
                }

                await using var server = await _serve.OpenRangeAsync(relative, offset, there.Length, cancellationToken).ConfigureAwait(false);
                local.Position = offset;
                if (await server.ReadAtLeastAsync(there, there.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false) < there.Length ||
                    await local.ReadAtLeastAsync(here, here.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false) < here.Length ||
                    !here.AsSpan().SequenceEqual(there))
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException)
        {
            _log?.Invoke($"Could not compare '{relative}' with the server's: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// An upload that arrived wrong: the version of the server's that this
    /// client knows is the one it left there, so the file is sent over it
    /// again, and the version is not taken for someone else's change. The
    /// file stays as it was last in sync, so it still has a change to send.
    /// </summary>
    private void RememberOwnUpload(string localPath, string relative, FileRecord? record, PlaceholderState state, CloudItem arrived)
    {
        var synced = record?.SyncedLocalState ?? (Size: -1, WriteUtc: DateTime.UnixEpoch); // never in sync: no file is like it
        _store.UpsertFile(
            remotePath: relative,
            localPath: localPath,
            fileIdentity: relative,
            fileId: state.FileId != 0 ? state.FileId : record?.FileId ?? 0,
            isPlaceholder: state.IsPlaceholder,
            isDirectory: false,
            size: arrived.Size,
            modifiedUtc: arrived.ModifiedTime,
            inSync: false,
            localSize: synced.Size,
            localWriteUtc: synced.WriteUtc,
            hash: arrived.Hash);
        _localChangeAt[relative] = DateTimeOffset.UtcNow;
    }

    // A missing or invalid response after a write must not mark the local
    // version in sync. The retry path rechecks the remote before sending.
    private async Task<CloudItem> GetServerMetadataAsync(string relative, string? restoredParent, CancellationToken cancellationToken)
    {
        _rc ??= new RcloneRcClient(_rclone);
        // Restoring a missing file can recreate a whole folder. For a small
        // known sibling set, read back the namespace and uploaded version in
        // one request. Omitted siblings still require direct object checks.
        var item = restoredParent == null
            ? await _rc.StatAsync(_remote, relative, Listing(), cancellationToken).ConfigureAwait(false)
            : (await _rc.ListDirectoryAsync(_remote, restoredParent, Listing(), cancellationToken)
                .ConfigureAwait(false)).SingleOrDefault(i => i.Path == relative);
        return item is { IsDirectory: false } ? item : throw InconsistentListing();
    }

    /// <summary>
    /// True while the client's own change of the file may not show in a
    /// listing yet: a change of it waiting for a run or being sent (an upload
    /// checks the server itself before sending, and the server wins there
    /// too), or an upload or rename that landed around when the listing was
    /// taken. That is not a conflict, just a listing that may predate the change.
    /// </summary>
    private bool IsOwnChangeInFlight(string localPath, string remotePath, DateTimeOffset listedAt) =>
        _changes.HasChangeFor(localPath) ||
        (_localChangeAt.TryGetValue(remotePath, out var changedAt) && changedAt >= listedAt - TimeSpan.FromSeconds(2));

    /// <summary>
    /// True when the local file holds something the server does not have: a
    /// placeholder edited since it was last in sync, or a plain local file
    /// (mock mode: a file that differs from when it last matched the server).
    /// </summary>
    private bool HasUnsyncedLocalChanges(string localPath)
    {
        if (!File.Exists(localPath))
        {
            return false;
        }

        if (IsSimulated)
        {
            var info = new FileInfo(localPath);
            return !(_lastSyncedState.TryGetValue(localPath, out var synced) &&
                     synced == (info.Length, info.LastWriteTimeUtc));
        }

        var state = _placeholders.QueryState(localPath);
        return !state.IsPlaceholder || !state.InSync || !MatchesLastSync(localPath, _store.GetByLocalPath(localPath));
    }

    /// <summary>
    /// Whether a file still has the size and write time it had when it was
    /// last in sync. In-sync alone does not prove a file unchanged: Windows
    /// does not clear it for every write (an append that starts on a page
    /// boundary leaves it set). So, like other sync clients (Nextcloud
    /// compares both with its journal), an edit is also told by these. True
    /// when the record cannot say, which leaves it to in-sync.
    /// </summary>
    private static bool MatchesLastSync(string localPath, FileRecord? record)
    {
        if (record is null || record.IsDirectory || record.SyncedLocalState is not { } synced)
        {
            return true;
        }

        var info = new FileInfo(localPath);
        return info.Exists && info.Length == synced.Size && info.LastWriteTimeUtc == synced.WriteUtc;
    }

    private bool IsProviderWrite(string localPath)
    {
        if (!_providerWrites.TryGetValue(localPath, out var at))
        {
            return false;
        }

        if (DateTimeOffset.UtcNow - at <= ProviderWriteGuard)
        {
            return true;
        }

        _providerWrites.TryRemove(localPath, out _);
        return false;
    }

    private bool IsServerDelete(string remotePath)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (key, at) in _serverDeletes)
        {
            if (now - at > ServerDeleteGuard)
            {
                _serverDeletes.TryRemove(key, out _);
                continue;
            }

            // A folder is guarded as "dir/". Its own local delete may come as
            // "dir" too: once its row is gone, nothing says it was a folder.
            if (string.Equals(key.TrimEnd('/'), remotePath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase) ||
                (key.EndsWith('/') && remotePath.StartsWith(key, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Turns a flat remote listing into the full namespace: every file plus
    /// every ancestor directory, parents before children. Directories reported
    /// by the listing are kept as-is; missing ones are synthesised because
    /// rclone's recursive listing omits them.
    /// </summary>
    public static IReadOnlyList<RcloneItemMetadata> BuildNamespace(IReadOnlyList<CloudItem> items)
    {
        var directories = new Dictionary<string, RcloneItemMetadata>(StringComparer.OrdinalIgnoreCase);
        var files = new List<RcloneItemMetadata>();

        foreach (var item in items)
        {
            var relative = item.RelativePath.Replace('\\', '/').Trim('/');
            if (relative.Length == 0)
            {
                continue;
            }

            if (item.IsDirectory)
            {
                directories[relative] = new RcloneItemMetadata(
                    item.Path.TrimEnd('/') + "/",
                    relative,
                    0,
                    item.ModifiedTime,
                    IsDirectory: true);
                continue;
            }

            files.Add(new RcloneItemMetadata(
                item.Path,
                relative,
                item.Size,
                item.ModifiedTime,
                IsDirectory: false));

            // Add every ancestor so CfCreatePlaceholders can create the file
            // inside a directory placeholder instead of a plain directory.
            var separator = relative.LastIndexOf('/');
            while (separator > 0)
            {
                var parent = relative[..separator];
                directories.TryAdd(parent, new RcloneItemMetadata(
                    parent + "/",
                    parent,
                    0,
                    ModifiedUtc: null,
                    IsDirectory: true));
                separator = parent.LastIndexOf('/');
            }
        }

        return directories.Values
            .OrderBy(d => d.RelativePath.Count(c => c == '/'))
            .ThenBy(d => d.RelativePath, StringComparer.OrdinalIgnoreCase)
            .Concat(files)
            .ToList();
    }

    /// <summary>
    /// Mock-mode materialisation: writes the remote bytes to a real file so the
    /// E2E can read them back, instead of creating dehydrated placeholders.
    /// </summary>
    private async Task<int> MaterializeFilesAsync(
        IReadOnlyList<RcloneItemMetadata> files,
        CancellationToken cancellationToken)
    {
        var created = 0;
        foreach (var file in files)
        {
            var localPath = Path.Combine(
                _syncRootPath,
                file.RelativePath.Replace('/', Path.DirectorySeparatorChar));

            var parent = Path.GetDirectoryName(localPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            var downloaded = false;
            if (_serve is not null && file.Size > 0)
            {
                try
                {
                    await using var source = await _serve
                        .OpenRangeAsync(file.RelativePath, 0, -1, cancellationToken)
                        .ConfigureAwait(false);
                    await using var target = File.Create(localPath);
                    await source.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
                    downloaded = true;
                }
                catch (Exception ex)
                {
                    ReportProblem($"Mock download failed for '{file.RelativePath}': {ex.Message}");
                }
            }

            if (!downloaded && !File.Exists(localPath))
            {
                using var stream = File.Create(localPath);
                stream.SetLength(0);
            }

            _store.UpsertFile(
                file.RemotePath,
                localPath,
                file.RemotePath,
                fileId: 0,
                isPlaceholder: false,
                isDirectory: false,
                size: file.Size,
                modifiedUtc: file.ModifiedUtc);

            _store.MarkHydrated(file.RemotePath);
            RememberSyncedState(localPath);
            created++;
        }

        _log?.Invoke($"MOCK: materialised {created} file(s).");
        return created;
    }

    /// <summary>Pillar 4: watch the sync root and push local edits back to rclone.</summary>
    public void StartWatcher()
    {
        if (_watcher is not null)
        {
            return;
        }

        _watcher = new FileSystemWatcher(_syncRootPath)
        {
            IncludeSubdirectories = true,
            // Attributes: "Always keep on this device" / "Free up space" only
            // set the pinned / unpinned attribute; acting on it is up to us.
            // DirectoryName: folder deletes and renames (in mock mode the
            // watcher is the only source of them).
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite |
                           NotifyFilters.Size | NotifyFilters.Attributes,
            InternalBufferSize = 64 * 1024,
            EnableRaisingEvents = true,
        };

        // Like Nextcloud's folder watcher, it only marks what changed for the
        // next sync run; the run reads the drive and decides.
        _watcher.Created += (_, e) => RecordChanged(e.FullPath);
        _watcher.Changed += (_, e) =>
        {
            QueuePinChange(e.FullPath);

            // A folder's write time moves with what is inside it; that is not
            // a folder made here.
            if (!Directory.Exists(e.FullPath))
            {
                RecordChanged(e.FullPath);
            }
        };

        // Cloud Files reports deletes and renames of placeholders itself; the
        // watcher covers mock mode and items that are not placeholders yet.
        _watcher.Deleted += (_, e) => RecordWatcherDelete(e.FullPath);
        _watcher.Renamed += (_, e) => RecordWatcherRename(e.OldFullPath, e.FullPath);

        _log?.Invoke($"Watching '{_syncRootPath}' for local changes.");
    }

    private const FileAttributes PinnedAttribute = (FileAttributes)0x00080000;
    private const FileAttributes UnpinnedAttribute = (FileAttributes)0x00100000;
    private const FileAttributes RecallOnDataAccessAttribute = (FileAttributes)0x00400000;

    /// <summary>
    /// Explorer's "Always keep on this device" sets the pinned attribute and
    /// "Free up space" sets unpinned (on a folder, also on what is inside);
    /// Storage Sense frees space the same way. The platform only records the
    /// request: the provider downloads (hydrates) or drops (dehydrates) the
    /// local copy. Both are idempotent, so the watcher events our own
    /// hydrate/dehydrate raise end here as no-ops.
    /// </summary>
    private void QueuePinChange(string localPath)
    {
        if (IsSimulated || _populating || IsStateFile(localPath))
        {
            return;
        }

        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(localPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        var pinned = (attributes & PinnedAttribute) != 0;
        var unpinned = (attributes & UnpinnedAttribute) != 0;
        if (pinned == unpinned)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                var files = (attributes & FileAttributes.Directory) != 0
                    ? Directory.EnumerateFiles(localPath, "*", SearchOption.AllDirectories)
                    : [localPath];

                foreach (var file in files)
                {
                    ApplyPinState(file, keepLocal: pinned);
                }
            }
            catch (Exception ex)
            {
                ReportProblem($"Pin/unpin handling failed for '{localPath}': {ex.Message}");
            }
        });
    }

    /// <summary>
    /// One pin or unpin at a time per file: the second of two requests (the
    /// watcher's, and the one an upload makes once a file waiting to be freed
    /// is sent) then finds the work done. Two at once would open a file the
    /// other just freed with write access, which downloads it again.
    /// </summary>
    private readonly ConcurrentDictionary<string, object> _pinLocks = new(StringComparer.OrdinalIgnoreCase);

    private void ApplyPinState(string localPath, bool keepLocal)
    {
        lock (_pinLocks.GetOrAdd(localPath, _ => new object()))
        {
            ApplyPinStateNow(localPath, keepLocal);
        }
    }

    private void ApplyPinStateNow(string localPath, bool keepLocal)
    {
        RequireHealthyScope();
        var attributes = File.GetAttributes(localPath);
        var isLocal = (attributes & RecallOnDataAccessAttribute) == 0;
        var relative = RelativeOf(localPath);

        // A file inside a pinned folder can be unpinned on its own, and the
        // other way round; the file's own attribute wins.
        if ((attributes & (keepLocal ? UnpinnedAttribute : PinnedAttribute)) != 0)
        {
            return;
        }

        if ((attributes & (keepLocal ? PinnedAttribute : UnpinnedAttribute)) != 0)
            _store.ObservePin(relative, _placeholders.QueryState(localPath).FileId, keepLocal);

        if (keepLocal && !isLocal)
        {
            _providerWrites[localPath] = DateTimeOffset.UtcNow;
            var hr = _placeholders.Hydrate(localPath);
            _log?.Invoke(CfApi.Succeeded(hr)
                ? $"Always keep on this device: downloaded '{relative}'."
                : $"Always keep on this device: could not download '{relative}': {HResult.Describe(hr)}.");
        }
        else if (!keepLocal && isLocal)
        {
            // Never the only copy of a change: a file with local changes the
            // server does not have yet is uploaded first and freed after
            // (OneDrive does the same). The platform's own refusal covers
            // only what in-sync tells, which is not every edit.
            if (HasUnsyncedLocalChanges(localPath))
            {
                _log?.Invoke($"Free up space: '{relative}' has changes that are not on the server yet; it is freed once they are uploaded.");
                _changes.Changed(localPath);
                return;
            }

            _providerWrites[localPath] = DateTimeOffset.UtcNow;
            if (_store.GetByLocalPath(localPath) is not { InSync: true } synced ||
                !MatchesLastSync(localPath, synced) || !RootCurrent()) return;
            var before = CloudPlaceholderService.GetOnDiskSize(localPath);
            if (_placeholders.Dehydrate(localPath, new FileInfo(localPath).Length))
            {
                var after = CloudPlaceholderService.GetOnDiskSize(localPath);
                var verified = synced.FileId != 0 && _placeholders.QueryState(localPath).FileId == synced.FileId &&
                    (File.GetAttributes(localPath) & RecallOnDataAccessAttribute) != 0;
                _store.CommitDehydration(relative, synced.FileId,
                    verified && before > after && after >= 0 ? before - after : null);
                _log?.Invoke($"Free up space: removed the local copy of '{relative}'.");
            }
            else
            {
                _log?.Invoke($"Free up space: kept '{relative}' (in use, or local changes not uploaded yet).");
            }
        }
    }

    /// <summary>A file written or made, or a folder made: for the next run to look at.</summary>
    private void RecordChanged(string localPath)
    {
        // Namespace population writes local files; never echo those back.
        // Its state is set by the run that plans it (see SendLocalChangesAsync):
        // many events are the client's own writes, which carry no state.
        if (!_populating && !IsStateFile(localPath))
        {
            _changes.Changed(localPath);
        }
    }

    private void RecordWatcherDelete(string localPath)
    {
        if (IsStateFile(localPath))
        {
            return;
        }

        // Directory rows carry a trailing '/', so a folder is handled as one.
        var record = _store.GetByLocalPath(localPath);

        // Cloud Files reports every delete of a placeholder (NOTIFY_DELETE),
        // and reports a move to another folder as a rename. The watcher sees
        // that same move as delete-old + create-new. It only matters for
        // files that are not placeholders yet, and in mock mode; there the
        // run tells a move by the size and write time the file had when last
        // in sync (a move keeps both; the time is exact to 100 ns).
        if (!IsSimulated && record is { IsPlaceholder: true })
        {
            return;
        }

        var remotePath = record?.RemotePath ?? RelativeOf(localPath);
        if (!IsServerDelete(remotePath))
        {
            var synced = _lastSyncedState.TryGetValue(localPath, out var state) ? state : ((long, DateTime)?)null;
            _changes.Deleted(localPath, remotePath, 0, record?.IsDirectory == true, synced);
            ClearState(localPath);
        }
    }

    private void RecordWatcherRename(string oldLocalPath, string newLocalPath)
    {
        if (IsStateFile(oldLocalPath) || IsStateFile(newLocalPath))
        {
            return;
        }

        // Cloud Files reports every rename of a placeholder (NOTIFY_RENAME,
        // with its state from before the rename). Files that are not
        // placeholders yet, and mock mode, are the watcher's.
        if (!IsSimulated && _placeholders.QueryState(newLocalPath).IsPlaceholder)
        {
            return;
        }

        var record = _store.GetByLocalPath(oldLocalPath);
        _changes.Renamed(oldLocalPath, newLocalPath, record?.RemotePath ?? RelativeOf(oldLocalPath), null);
    }



    /// <summary>
    /// True while the user's own delete, move or rename of the item at
    /// <paramref name="localPath"/> (or of a folder above it) waits for the
    /// server or is being sent: either its old path or, for a rename, its new
    /// one. A listing must not hand such an item out again: the server still
    /// has it, but only because it has not been told yet.
    /// </summary>
    private bool IsLocalChangePending(string localPath) => _changes.IsPending(localPath);

    /// <summary>
    /// Mirrors a local rename/move on the server, as one step of a run's plan.
    /// Moving out of the drive is a delete. False when the server never had
    /// the item (a file or folder made here, renamed before it was sent):
    /// the run then sends it under its new name.
    /// </summary>
    private async Task<bool> RenameRemoteAsync(
        string oldRemoteRelative,
        string newLocalPath,
        SyncRootConnection.RenameSource? source,
        IReadOnlyList<LocalChange> from)
    {
        var oldRelative = oldRemoteRelative.TrimEnd('/');
        var newRelative = RelativeOf(newLocalPath);
        var record = _store.GetByRemotePath(oldRemoteRelative) ?? _store.GetByRemotePath(oldRelative);
        var isTrackedDirectory = oldRemoteRelative.EndsWith('/') ||
                                 record?.IsDirectory == true ||
                                 _store.GetTree(oldRelative).Count > 0;

        if (OutsideRoot(newRelative))
        {
            await PropagateDeletionAsync(isTrackedDirectory ? oldRelative + "/" : oldRelative, from, moveOut: true).ConfigureAwait(false);
            return true;
        }

        if (string.Equals(newRelative, oldRelative, StringComparison.Ordinal))
        {
            return true;
        }

        // A folder the server does not have yet (Explorer's "New folder",
        // renamed before it was created there): made under the new name.
        if (Directory.Exists(newLocalPath) && !isTrackedDirectory)
        {
            return false;
        }

        return await RenameTrackedAsync(oldRelative, newRelative, newLocalPath, record, isTrackedDirectory, source, from).ConfigureAwait(false);
    }

    private async Task<bool> RenameTrackedAsync(
        string oldRelative,
        string newRelative,
        string newLocalPath,
        FileRecord? record,
        bool isTrackedDirectory,
        SyncRootConnection.RenameSource? source,
        IReadOnlyList<LocalChange> from)
    {
        if (isTrackedDirectory)
        {
            await RenameRemoteDirectoryAsync(oldRelative, newRelative, newLocalPath, source, from).ConfigureAwait(false);
            return true;
        }

        // Never sent: whether there is anything to send under the new name
        // is the upload's call.
        if (record is null)
        {
            return false;
        }

        var (fs, oldRemote) = ResolveRemoteFile(oldRelative);
        var (_, newRemote) = ResolveRemoteFile(newRelative);

        _rc ??= new RcloneRcClient(_rclone);

        // A download of it meanwhile waits, and one starting is waited for
        // (see PrepareDownload). The placeholder is updated after: marking
        // it in sync waits for a download of it.
        await _moveGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await CheckMoveDestinationAsync(oldRelative, newRelative).ConfigureAwait(false);
            await RecordMoveAsync([record], new(oldRelative, newRelative, newLocalPath), from,
                () => MoveOrPreserveAsync(fs, oldRemote, newRemote, record, newRelative, newLocalPath)).ConfigureAwait(false);
            _localChangeAt[newRelative] = DateTimeOffset.UtcNow;
            if (_lastSyncedState.TryRemove(Path.Combine(_syncRootPath, oldRelative.Replace('/', Path.DirectorySeparatorChar)), out var state))
            {
                _lastSyncedState[newLocalPath] = state;
            }
        }
        finally
        {
            _moveGate.Release();
        }

        _log?.Invoke($"Renamed remote '{fs}{oldRemote}' -> '{newRemote}'.");

        ClearState(newLocalPath);

        if (!IsSimulated)
        {
            UpdateRenamedPlaceholder(newLocalPath, newRelative, source);
        }

        return true;
    }

    /// <summary>
    /// After a rename has reached the server: gives the placeholder its new
    /// identity, and marks it in sync again if it was unchanged just before
    /// the rename (in sync and as it was synced, see MatchesLastSync) and has
    /// not been written since (the platform clears in-sync on every rename,
    /// which would otherwise make it look edited and get it downloaded and
    /// uploaded again). An item that had local changes keeps waiting for its
    /// upload.
    /// </summary>
    private void UpdateRenamedPlaceholder(string localPath, string identityPath, SyncRootConnection.RenameSource? source)
    {
        var identity = CloudPlaceholderService.BuildFileIdentity(identityPath);
        var record = _store.GetByRemotePath(identityPath);

        // A rename sent later (it was kept while offline) has no state from
        // before it; the file's size and write time against its last sync
        // tell instead. A folder has no content to compare.
        var unchanged = source is null
            ? Directory.Exists(localPath) || (record?.SyncedLocalState is not null && MatchesLastSync(localPath, record))
            : source.InSync &&
              File.GetLastWriteTimeUtc(localPath) == source.LastWriteUtc &&
              (!File.Exists(localPath) || new FileInfo(localPath).Length == source.Length) &&
              (!File.Exists(localPath) || MatchesLastSync(localPath, record));

        if (unchanged)
        {
            _placeholders.MarkInSync(localPath, identity);
        }
        else
        {
            _placeholders.UpdateFileIdentity(localPath, identity);
        }
    }

    /// <summary>
    /// A folder renamed/moved locally: moves it on the server, then re-keys
    /// every row below it and gives every placeholder below it its new
    /// identity, so opening a file there still downloads from the right path.
    /// A first listing of the folder or a download in it meanwhile waits (see
    /// <see cref="ListFolderForWindowsAsync"/> and <see cref="PrepareDownload"/>),
    /// and one under way is waited for. The placeholders are updated after
    /// they may go: marking one in sync waits for a download of it.
    /// </summary>
    private async Task RenameRemoteDirectoryAsync(
        string oldRelative,
        string newRelative,
        string newLocalPath,
        SyncRootConnection.RenameSource? source,
        IReadOnlyList<LocalChange> from)
    {
        // Cloud Files reports the rename before it happens; the run that
        // carries it out comes after it did.
        var (fs, oldRemote) = ResolveRemoteFile(oldRelative);
        var (_, newRemote) = ResolveRemoteFile(newRelative);
        _rc ??= new RcloneRcClient(_rclone);
        var oldLocalPath = Path.Combine(_syncRootPath, oldRelative.Replace('/', Path.DirectorySeparatorChar));

        await _moveGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await CheckMoveDestinationAsync(oldRelative, newRelative).ConfigureAwait(false);
            var mapping = new MoveMapping(oldRelative, newRelative, newLocalPath, oldLocalPath);
            await RecordMoveAsync(_store.GetTree(oldRelative), mapping, from, async () =>
            {
                await _rc.MoveDirectoryAsync(fs + oldRemote, fs + newRemote).ConfigureAwait(false);
                if (!RootCurrent()) throw new SyncHeldException();
                if (_remoteKeepsEmptyFolders)
                    await _rc.TryRemoveOneDirectoryAsync(fs, oldRemote).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        finally
        {
            _moveGate.Release();
        }

        var now = DateTimeOffset.UtcNow;
        foreach (var row in _store.GetTree(newRelative))
        {
            _localChangeAt[row.RemotePath] = now;
            if (IsSimulated || !(File.Exists(row.LocalPath) || Directory.Exists(row.LocalPath)))
            {
                continue;
            }

            // Only the folder itself was renamed; what is inside keeps its
            // in-sync state and just needs the new identity.
            if (string.Equals(row.RemotePath, newRelative + "/", StringComparison.Ordinal))
            {
                UpdateRenamedPlaceholder(row.LocalPath, row.RemotePath, source);
            }
            else
            {
                _placeholders.UpdateFileIdentity(row.LocalPath, CloudPlaceholderService.BuildFileIdentity(row.RemotePath));
            }
        }

        foreach (var key in _lastSyncedState.Keys.Where(k => k.StartsWith(oldLocalPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            if (_lastSyncedState.TryRemove(key, out var state))
            {
                _lastSyncedState[newLocalPath + key[oldLocalPath.Length..]] = state;
            }
        }

        _log?.Invoke($"Renamed remote folder '{fs}{oldRemote}' -> '{newRemote}'.");
        ClearState(newLocalPath);
    }

    private string RelativeOf(string localPath) =>
        Path.GetRelativePath(_syncRootPath, localPath).Replace('\\', '/');

    /// <summary>
    /// Maps a sync-root-relative path to the real rclone target. The DB stores
    /// paths relative to the configured remote, which is not a valid rclone
    /// spec on its own: uploadfile/deletefile would treat it as a local path.
    /// </summary>
    private (string Fs, string RemoteFile) ResolveRemoteFile(string relative)
    {
        var (fs, baseRemote) = RcloneRcClient.SplitRemote(_remote);
        var remoteFile = string.IsNullOrEmpty(baseRemote) ? relative : $"{baseRemote}/{relative}";
        return (fs, remoteFile);
    }

    /// <summary>
    /// A folder made here is made on the server too, as Nextcloud and OneDrive
    /// do (uploading a file creates the folders above it, but an empty folder
    /// has nothing to upload). Returns what is in a folder it made: a folder
    /// moved or copied in is reported alone, without what it holds.
    /// </summary>
    private async Task<IReadOnlyList<string>> CreateRemoteFolderAsync(string localPath)
    {
        if (!Directory.Exists(localPath))
        {
            return []; // renamed or deleted meanwhile
        }

        var relative = RelativeOf(localPath);
        var remotePath = relative + "/";
        if (_store.GetByRemotePath(remotePath) is not null && (IsSimulated || _placeholders.QueryState(localPath).IsPlaceholder))
        {
            return []; // a folder the server already has
        }

        var (fs, remoteDirectory) = ResolveRemoteFile(relative);
        _rc ??= new RcloneRcClient(_rclone);
        await _rc.MakeDirectoryAsync(fs, remoteDirectory).ConfigureAwait(false);
        _store.UpsertFile(
            remotePath: remotePath,
            localPath: localPath,
            fileIdentity: remotePath,
            fileId: 0,
            isPlaceholder: !IsSimulated,
            isDirectory: true,
            size: 0,
            modifiedUtc: null,
            inSync: true);
        _localChangeAt[remotePath] = DateTimeOffset.UtcNow;

        // Everything in it is here, so it is fully populated: listed, and
        // kept current by the background sync from now on.
        if (!IsSimulated && !_placeholders.QueryState(localPath).IsPlaceholder)
        {
            _placeholders.ConvertToPlaceholder(localPath, CloudPlaceholderService.BuildFileIdentity(remotePath), markInSync: true);
        }

        _log?.Invoke($"Created folder '{relative}' on {fs}.");
        return Directory.EnumerateFileSystemEntries(localPath).ToList();
    }

    /// <summary>
    /// Changes made here while the service was not running, found when it
    /// starts (Nextcloud's local discovery does the same): edited or new
    /// files are uploaded, new folders created on the server, with the first
    /// run. Deletes are not taken from it: unregistering the drive removes
    /// every online-only file, and that must never delete them on the server.
    /// What is missing comes back from the server instead; the deletes made
    /// before the service stopped are in the journal.
    /// </summary>
    private void DiscoverLocalChanges()
    {
        int files = 0, folders = 0;
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 };
        foreach (var folder in Directory.EnumerateDirectories(_syncRootPath, "*", options))
        {
            if (_store.GetByRemotePath(RelativeOf(folder) + "/") is null && !_placeholders.QueryState(folder).IsPlaceholder)
            {
                _changes.Changed(folder);
                _itemStates.WaitingToUpload(folder);
                folders++;
            }
        }

        foreach (var file in Directory.EnumerateFiles(_syncRootPath, "*", options))
        {
            if (!IsStateFile(file) && HasUnsyncedLocalChanges(file))
            {
                _changes.Changed(file);
                _itemStates.WaitingToUpload(file);
                files++;
            }
        }

        // What was not sent before, and need not be now.
        _transfers.RemoveNotSent(path => LocalPathOf(path) is var local && !(File.Exists(local) && HasUnsyncedLocalChanges(local)));

        if (files + folders > 0)
        {
            _log?.Invoke($"Changes made while OpenCfDrive was not running: {files} file(s) and {folders} folder(s) are sent to the server.");
        }
    }

    // A lost overwrite reply remains unresolved even if another version is
    // visible. Preserve the edit under a distinct name without reissuing the
    // original request or allowing an overwrite of an observed copy.
    private async Task PreserveDivergenceAsync(string path, FileRecord original, CloudItem other,
        (long Length, DateTime WriteUtc) sent, CancellationToken token)
    {
        if (original.LocalWriteUtc == null || !original.InSync || !RootCurrent() ||
            ConflictCopies.IsConflictCopy(Path.GetFileName(path)) || !HasUnsyncedLocalChanges(path) ||
            !SameRow(original, _store.GetByRemotePath(original.RemotePath)) ||
            CloudPlaceholderService.LocalVersion(path) != sent || _placeholders.QueryState(path).Partial) return;
        var copy = KeepConflictCopy(path, original.RemotePath);
        if (copy == null || _store.GetByLocalPath(copy) != null ||
            File.GetAttributes(copy).HasFlag(FileAttributes.ReparsePoint)) return;
        using var saved = File.Open(copy, FileMode.Open, FileAccess.Read, FileShare.Read);
        using (var source = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (source.Length != sent.Length || saved.Length != sent.Length ||
                !System.Security.Cryptography.SHA256.HashData(source).AsSpan().SequenceEqual(
                    System.Security.Cryptography.SHA256.HashData(saved))) return;
        }

        var latest = await _rc!.StatAsync(_remote, original.RemotePath, Listing(), token).ConfigureAwait(false);
        if (latest is not { IsDirectory: false } || latest.Path != original.RemotePath ||
            latest.Size != other.Size || latest.Hash != other.Hash || latest.ModifiedTime != other.ModifiedTime ||
            !RootCurrent() || !SameRow(original, _store.GetByRemotePath(original.RemotePath))) return;
        if (await ApplyServerVersionAsync(path, original.RemotePath, latest.Size, latest.ModifiedTime,
                latest.Hash, compareContent: false, expected: sent).ConfigureAwait(false))
            await UploadCoreAsync(copy, token, newCopyOnly: true).ConfigureAwait(false);
    }

    public Task<bool> UploadAsync(string localPath, CancellationToken cancellationToken = default) =>
        UploadCoreAsync(localPath, cancellationToken, newCopyOnly: false);

    private async Task<bool> UploadCoreAsync(string localPath, CancellationToken cancellationToken, bool newCopyOnly)
    {
        if (!KnownPath(localPath, directory: false))
        {
            ClearState(localPath);
            return false;
        }

        // Never read while a download is still writing it: the change waits
        // for the run that the download's end asks for.
        if (_connection?.IsHydrating(localPath) == true)
        {
            _changes.Changed(localPath);
            _itemStates.WaitingToUpload(localPath);
            return false;
        }

        var info = new FileInfo(localPath);
        var sent = (Length: info.Length, WriteUtc: info.LastWriteTimeUtc);
        var relative = Path.GetRelativePath(_syncRootPath, localPath).Replace('\\', '/');
        var record = _store.GetByLocalPath(localPath);

        // Nothing new to send? Size alone cannot tell (a same-size edit is
        // still an edit).
        var state = _placeholders.QueryState(localPath);
        if (!IsSimulated)
        {
            // Unchanged means in sync and still as it was synced (see
            // MatchesLastSync): downloading, freeing space and server updates
            // keep both, and a rename is marked in sync again once it reaches
            // the server. A dehydrated placeholder is unchanged, so its empty
            // local copy is never sent over good server data.
            if (state is { IsPlaceholder: true, InSync: true } && MatchesLastSync(localPath, record))
            {
                ClearState(localPath);
                return false;
            }

            // A plain file still as it was last synced (unregistering leaves
            // downloaded files so): made a placeholder again, not sent again.
            if (!state.IsPlaceholder && record is { IsDirectory: false, InSync: true, SyncedLocalState: not null } && MatchesLastSync(localPath, record))
            {
                _placeholders.ConvertToPlaceholder(localPath, CloudPlaceholderService.BuildFileIdentity(record.RemotePath), markInSync: true);
                ClearState(localPath);
                return false;
            }
        }
        else if (_lastSyncedState.TryGetValue(localPath, out var synced) &&
                 synced == (info.Length, info.LastWriteTimeUtc))
        {
            ClearState(localPath);
            return false;
        }

        // A local change is only sent over the version this client last saw.
        // If the server has moved on since, nothing is lost, as in Nextcloud:
        // a file it changed, or one it got from elsewhere at this path, takes
        // the server's version and the local one is kept as a conflict copy;
        // a file it deleted is uploaded again.
        _rc ??= new RcloneRcClient(_rclone);
        var server = await _rc.StatAsync(_remote, relative, Listing(), cancellationToken).ConfigureAwait(false);
        if (newCopyOnly && (server != null || record != null || !ConflictCopies.IsConflictCopy(info.Name)))
            throw new SyncHeldException();
        string? restoredParent = null;
        if (ServerMovedOn(record, server))
        {
            if (server is null)
            {
                var slash = relative.LastIndexOf('/');
                if (slash > 0 && _store.GetChildren(relative[..slash]).Count is > 1 and <= MaxTimeLookups)
                    restoredParent = relative[..slash];
                _log?.Invoke($"Server deleted '{relative}', which has local changes: they are kept and uploaded again.");
                record = null;
            }
            else if (server.IsDirectory)
            {
                // A folder took the name on the server: the file is kept
                // under its conflict name, and the folder comes with the
                // next listing.
                if (KeepConflictCopy(localPath, relative) is not null)
                {
                    File.Delete(localPath);
                    ClearState(localPath);
                    if (record is not null)
                    {
                        _store.DeleteByRemotePath(record.RemotePath);
                    }
                }

                return false;
            }
            else if (record is null && (SameAsServer(info, server) || await IsServerContentAsync(localPath, server.Hash).ConfigureAwait(false)))
            {
                // Added on both sides, the same file (Nextcloud takes equal
                // size and time for equal, or the content hash): nothing to send.
                _store.UpsertFile(
                    remotePath: relative,
                    localPath: localPath,
                    fileIdentity: relative,
                    fileId: state.FileId,
                    isPlaceholder: true,
                    isDirectory: false,
                    size: server.Size,
                    modifiedUtc: server.ModifiedTime,
                    inSync: true,
                    localSize: sent.Length,
                    localWriteUtc: sent.WriteUtc,
                    hash: server.Hash);
                if (!IsSimulated)
                {
                    _placeholders.ConvertToPlaceholder(localPath, CloudPlaceholderService.BuildFileIdentity(relative), markInSync: true);
                }

                RememberSyncedState(localPath);
                ClearState(localPath);
                return false;
            }
            else
            {
                // A file this client never saw needs a row to take its version.
                if (record is null)
                {
                    _store.UpsertFile(
                        remotePath: relative,
                        localPath: localPath,
                        fileIdentity: relative,
                        fileId: state.FileId,
                        isPlaceholder: state.IsPlaceholder,
                        isDirectory: false,
                        size: server.Size,
                        modifiedUtc: server.ModifiedTime,
                        inSync: false);
                }

                // A file new on both sides was compared just above.
                await ApplyServerVersionAsync(localPath, relative, server.Size, server.ModifiedTime, server.Hash, compareContent: record is not null).ConfigureAwait(false);
                return false;
            }
        }

        var (fs, remoteFile) = ResolveRemoteFile(relative);
        var remoteDirectory = remoteFile.Contains('/')
            ? remoteFile[..remoteFile.LastIndexOf('/')]
            : string.Empty;

        // What the server has then is its metadata for the store, which is
        // what later listings are compared against, and it must be what was
        // sent. If it is not, nothing is taken from the server: the file only
        // counts as not sent, and goes again later.
        CloudItem? arrived;
        long? intent = null;
        var transfer = _transfers.Begin(TransferKind.Upload, relative, info.Length);
        try
        {
            RequireHealthyScope();
            // Open before recording a possibly sent mutation. A concurrent rename
            // during Stat must leave the durable rename free to run.
            await using (var input = File.OpenRead(localPath))
            {
                if (input.Length != sent.Length || File.GetLastWriteTimeUtc(input.SafeFileHandle) != sent.WriteUtc ||
                    state.FileId != 0 && _placeholders.QueryState(localPath).FileId != state.FileId)
                    throw new IOException("Upload source changed during verification.");
                cancellationToken.ThrowIfCancellationRequested();
                RequireHealthyScope();
                if (server != null)
                {
                    if (record == null || !SameRow(record, _store.GetByRemotePath(relative))) throw new SyncHeldException();
                    var charge = _store.ReserveImpact(GuardDirection.Outgoing, GuardSource.Sync,
                        new Impact(0, 1, 0, 0, server.Size), _store.TrackedCount(), RiskReason.None,
                        ReviewPolicy, DateTimeOffset.UtcNow, plan: new([record], []),
                        mutation: new(relative, SqliteMetadataStore.Evidence(new
                        {
                            server, state.FileId, sent.Length, sent.WriteUtc
                        })));
                    if (charge.State != GuardState.Executing) throw new SyncHeldException();
                    intent = charge.Id;
                    _transfers.BindOperation(transfer, $"mutation/{charge.Id}");
                }
                await _rc.UploadOpenedAsync(fs, remoteDirectory, input, cancellationToken, UploadGroup(transfer)).ConfigureAwait(false);
            }
            try
            {
                arrived = await GetServerMetadataAsync(relative, restoredParent, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException error) when (restoredParent == null && intent == null)
            {
                // A successful transfer and an unverified version are distinct.
                // Keep the local bytes. Do not mark in sync or dehydrate.
                ReportProblem($"Could not read server metadata for '{relative}': {error.Message}");
                RememberOwnUpload(localPath, relative, record, state, new CloudItem { Size = sent.Length });
                _transfers.SentUnverified(transfer);
                _log?.Invoke($"Uploaded '{relative}' but server metadata remains unverified.");
                return true;
            }
            if (await FindWhatArrivedWrongAsync(localPath, sent, arrived).ConfigureAwait(false) is { } wrong)
            {
                if (arrived is not null && await IsOwnUploadAsync(localPath, relative, sent, arrived, cancellationToken).ConfigureAwait(false))
                {
                    RememberOwnUpload(localPath, relative, record, state, arrived);
                }

                if (intent is long mismatch && arrived != null && RootCurrent())
                {
                    _store.SettleMutation(mismatch, MutationResult.Replan, SqliteMetadataStore.Evidence(arrived));
                    intent = null;
                }
                throw new InvalidOperationException(wrong);
            }
            // Most remotes stamp their own modification time on upload, so the
            // local one would read as a server-side change. The file's own size
            // and time as sent are kept beside the server's: what an edit is told
            // by from now on. Taken before the upload, so a write during it still
            // counts as an edit.
            var uploaded = new FileRow(
                RemotePath: relative,
                LocalPath: localPath,
                FileIdentity: relative,
                FileId: state.FileId != 0 ? state.FileId : record?.FileId ?? 0,
                IsPlaceholder: true,
                IsDirectory: false,
                Size: arrived?.Size ?? sent.Length,
                ModifiedUtc: arrived?.ModifiedTime ?? new DateTimeOffset(sent.WriteUtc, TimeSpan.Zero),
                InSync: true,
                LocalSize: sent.Length,
                LocalWriteUtc: sent.WriteUtc,
                Hash: arrived?.Hash);
            if (intent is long sentId)
            {
                if (!RootCurrent() || arrived == null) throw new SyncHeldException();
                _store.SettleMutation(sentId, MutationResult.Accepted, SqliteMetadataStore.Evidence(arrived), uploaded);
                intent = null;
            }
            else _store.UpsertFiles([uploaded]);
        }
        catch (Exception error)
        {
            _transfers.Drop(transfer);
            if (intent is not long pending) throw;
            try
            {
                // A different version alone cannot rule out a delayed write.
                if (error is UploadFailedException && RootCurrent())
                {
                    var current = await _rc.StatAsync(_remote, relative, Listing(), cancellationToken).ConfigureAwait(false);
                    if (RootCurrent() && error is UploadFailedException { Answered: true } &&
                        (error.Message.Contains("413 Request Entity Too Large", StringComparison.Ordinal) ||
                         error.Message.Contains("413 Payload Too Large", StringComparison.Ordinal)))
                    {
                        _store.SettleMutation(pending, MutationResult.Replan, SqliteMetadataStore.Evidence(current));
                        intent = null;
                    }
                    else if (current is { IsDirectory: false } && current.Size != sent.Length &&
                        current.Size >= 0 && DiffersFromServer(record!, current))
                    {
                        await PreserveDivergenceAsync(localPath, record!, current, sent, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception probe) { throw new SyncHeldException(probe); }
            finally { _store.HoldMutation(pending); }
            if (intent != null) throw new SyncHeldException(error);
            throw;
        }

        _transfers.Done(transfer);
        _localChangeAt[relative] = DateTimeOffset.UtcNow;
        RememberSyncedState(localPath);
        ClearState(localPath);

        _log?.Invoke($"Uploaded '{relative}' ({info.Length} bytes) to {fs}{remoteDirectory}.");

        if (!IsSimulated)
        {
            // Decided by the file, not the store: a plain file can take a
            // known placeholder's place (an editor saving through a temp file).
            var identity = CloudPlaceholderService.BuildFileIdentity(relative);
            if (state.IsPlaceholder)
            {
                // With the file's size: the platform's own record of it is
                // what Free up space later downloads back, and an edit in
                // place does not change it (EditedPlaceholderContractTest).
                // The size it has now, not as sent: a write since then is
                // uploaded next, and must not be given a size it no longer has.
                _placeholders.MarkInSync(localPath, identity, new FileInfo(localPath).Length);
            }
            else
            {
                _placeholders.ConvertToPlaceholder(localPath, identity, markInSync: true);
            }

            // Free up space was asked for while this was still to be sent.
            if ((File.GetAttributes(localPath) & UnpinnedAttribute) != 0)
            {
                ApplyPinState(localPath, keepLocal: false);
            }
        }

        return true;
    }

    /// <summary>
    /// The same file on both sides, by Nextcloud's test: equal size and
    /// modification time, to within the remote's precision. Never on a
    /// remote that keeps no file times: its times are its own upload times.
    /// </summary>
    private bool SameAsServer(FileInfo local, CloudItem server) =>
        _capabilities.KeepsFileTimes &&
        local.Length == server.Size &&
        server.ModifiedTime is { } serverTime &&
        (serverTime.UtcDateTime - local.LastWriteTimeUtc).Duration() < _capabilities.TimeTolerance;


    public async ValueTask DisposeAsync()
    {
        if (_scheduler is { } scheduler) await scheduler.DisposeAsync().ConfigureAwait(false);
        _scheduler = null;

        _watcher?.Dispose();
        _watcher = null;

        _connection?.Dispose();
        _connection = null;

        _server?.Dispose();
        _server = null;

        _serve?.Dispose();
        _serve = null;

        _rc?.Dispose();
        _rc = null;

        _itemStates.Dispose();
        _adoptionLease?.Dispose();
        _adoptionLease = null;
        _rootOwner?.Dispose();
        _rootOwner = null;

        // The drive stays registered: stopping the service (the app's Stop,
        // a restart to apply settings) is not removing the drive. Until the
        // service is back, Explorer still lists it and downloaded files open;
        // online-only ones wait for it. Unregistering is the uninstaller's
        // and --unregister's job, and the app's when the drive moves.
        await Task.CompletedTask;
    }
}

using OpenCfDrive.Core.Backends;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Migration;
using OpenCfDrive.Core.Storage;
using PreflightPreview;

namespace OpenCfDrive.App;

// Child process protocol on inherited streams only. No network listener,
// credentials, endpoint, settings, root or command-line filenames.
internal sealed class NativeWorker : IAsyncDisposable
#if NATIVE_DESKTOP
    , OpenCfDrive.Service.INativeDesktopSession
#endif
{
    private readonly SqliteMetadataStore _store;
    private readonly SyncScheduler _scheduler;
    private readonly NativeSample _inventory = new();
    private readonly SyntheticPair _pair;
    private volatile ContinuousSync? _sync;
    private volatile bool _paused;
#if PORTABLE_CFAPI
    private readonly LabRoot _lab;
    private static LabRoot.Resume? _resume;
    private static LabSession? _session;
    private bool _ending;
    internal static string DirectoryPath { get; private set; } = "";
    internal static void Attach(string key)
    {
        if (!Guid.TryParseExact(key, "N", out var id)) throw new IOException();
        DirectoryPath = Path.Combine(
#if LIBRARY_LAB
            Direct ? Path.Combine(AppContext.BaseDirectory, "Management") :
#endif
            Path.GetTempPath(), "ocfd-native20-" + id.ToString("N"));
    }
#else
    private AdoptionSession? _session;
#endif
    private bool _reviewed;
    private bool _scanned;
    private volatile bool _healthy;
    private const string Replaced = "Paused • Placeholder replaced. Keep both copies and review history.";
    private volatile bool _replaced;
    private readonly SemaphoreSlim _gate = new(1);
    private string Scope => _inventory.Binding;
    private const string Label = "Koofr Native Lab";

#if !PORTABLE_CFAPI
    internal static string DirectoryPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenCfDrive.Native.Synthetic.19");
#endif
#if LIBRARY_LAB
    internal static readonly string Selection = Environment.GetEnvironmentVariable("OCFD_ALPHA_LOCAL") ?? "";
    internal static bool Direct => Selection.Length > 0;
    private static string Selected()
    {
        if (LabLocation.Resolve() is { } registered) return registered.Local;
        if (!MigrationPreflight.ValidName(Selection) || Selection.Length > 80 || Selection.Contains('/') ||
            Selection.Contains('\\') || LiveLibrary.Prefix == "") throw new IOException();
        return Path.Combine(AppContext.BaseDirectory, "Existing", Selection);
    }
#endif
    internal static string LocalPath =>
#if LIBRARY_LAB
        Direct ? Selected() :
#endif
        Path.Combine(DirectoryPath, "LabLocal");
    internal static string RemotePath => Path.Combine(DirectoryPath, "LabRemote");
    internal static string SamplesPath => Path.Combine(DirectoryPath, "Samples");
    internal static string History => Path.Combine(DirectoryPath, "activity.db");

    internal NativeWorker(string history)
    {
#if PORTABLE_CFAPI
        if (_resume != null)
            _store = SqliteMetadataStore.ReopenAdoptedLab(history, _resume.Generation);
        else
#endif
        _store = SqliteMetadataStore.OpenPrimary(history, history + ".fallback",
            () => !Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(history)!).Any());
        if (!_store.BindScope(Scope)) throw new IOException();
        _pair = new SyntheticPair(_store, _inventory.Backend);
#if PORTABLE_CFAPI
        if (_session != null) _session.Verify(_store);
        else LabSession.RequireEphemeral(_store);
        _lab = new LabRoot(_store, _inventory);
#if LIBRARY_LAB
        if (Direct)
        {
            _lab.Session = _session ?? throw new IOException();
            var selection = SqliteMetadataStore.Evidence(new { LocalPath, LiveLibrary.Prefix });
            if (_resume == null ? !_store.BindEvidence("AlphaSelection", selection) :
                _store.GetConfig("AlphaSelection") != selection) throw new IOException();
        }
#endif
#if LIVE_LAB
        NativeSample.Download = _lab.Live.Content;
#endif
#endif
        _scheduler = new SyncScheduler(Poll, TimeSpan.FromSeconds(15));
    }

    private async Task Poll(bool full, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            _healthy = false;
#if PORTABLE_CFAPI
            if (_ending) return;
            _session?.Verify(_store);
#endif
            if (!_store.StillCurrent(_store.ExpectedGeneration) || _store.PendingHold() != null) return;
            _paused = _pair.Paused;
            if (_paused) return;
#if PORTABLE_CFAPI
            if (_store.GetConfig(NativeRevision.Pending) != "") return;
            if (_reviewed) _lab.Verify();
#if LIVE_LAB
            if (_reviewed) await _lab.Live.Refresh(_lab, token);
#endif
#endif
            var backend = _inventory.Backend;
            if (await backend.CheckAsync(token) != ConnectionState.Ready) throw new IOException();
#if LIBRARY_LAB
            // Before Scan there is no remote selection. The flat offline
            // fixture cannot stand in for a recursive broker inventory.
            if (!_reviewed && !_scanned)
            {
                _healthy = true;
                return;
            }
#endif
            if (!(await _inventory.ListAsync("", token)).Complete) throw new IOException();
            _healthy = true;
            if (_reviewed && _sync != null) await _sync.Run(token);
            _replaced = false;
        }
        catch (ContinuousFiles.PlaceholderReplacedException)
        {
            _healthy = false;
#if LIBRARY_LAB
            if (Direct && _sync != null)
            {
                try
                {
                    if (await _sync.AutoSave(_lab.Live.RevalidateSelection, token))
                    {
                        _replaced = false;
                        _scheduler.RequestLocalRun();
                        return;
                    }
                }
                catch (IOException) { /* Keep the independent review path. */ }
            }
#endif
            if (!_replaced)
                _store.RecordActivity(Guid.NewGuid().ToString("N"), Label, Scope, ActivityKind.Pause,
                    ActivityState.Blocked, "catalog", reason: Replaced);
            _replaced = true;
            throw;
        }
        catch
        {
            _replaced = false;
            _healthy = false;
            _store.RecordActivity(Guid.NewGuid().ToString("N"), Label, Scope, ActivityKind.Pause,
                ActivityState.Blocked, "catalog", reason: "Native verification stopped");
            throw;
        }
        finally { _gate.Release(); }
    }

    public async Task<string> Command(string command, CancellationToken token)
    {
#if PORTABLE_CFAPI
        if (_ending) throw new IOException();
        if (command == "fetches" && _reviewed) return _lab.Fetches();
        if (_reviewed && command != "progress") _session?.Verify(_store);
        if (command == "session" && _session != null) return _session.Saved ? "Restore" : "New";
        if (command == "workspace") return Path.GetFileName(DirectoryPath)["ocfd-native20-".Length..];
        if (_store.GetConfig(NativeRevision.Pending) != ""
#if LIBRARY_LAB
            && !(Direct && command == "reconnect" && _session?.Saved == true &&
                _resume != null && !_reviewed && _store.GetConfig("AlphaPhase") == "Attached")
#endif
            )
        {
            const string hold = "Paused • Interrupted version update. Preserve both copies for review.";
            return command == "progress"
                ? System.Text.Json.JsonSerializer.Serialize(new DesktopProgress(hold, Blocked: true)) : hold;
        }
        if (_resume != null && !_reviewed)
        {
#if LIBRARY_LAB
            if (Direct && command == "reconnect" && _store.PendingHold() is
                { Direction: GuardDirection.Outgoing, State: GuardState.Uncertain, Completed: 0 })
                return "Review upload";
            if (command is "retain-denied" or "review-receipt" && _session?.Saved == true)
            {
                _session.Verify(_store);
                if (Direct && command == "retain-denied") throw new IOException();
                await _lab.Live.Resolve(_resume, command == "retain-denied", token);
                if (command == "retain-denied")
                {
                    _lab.PrepareArchive(_resume);
                    _session.Revoke(_store);
                    _ending = true;
                    return "Retained • Isolated for review";
                }
                return "Reviewed • Independently confirmed";
            }
#elif LIVE_LAB
            if (command is "review-unsent" or "review-created" or "review-saved" && _session?.Saved == true)
            {
                _session.Verify(_store);
                var step = command switch { "review-saved" => 6, "review-created" => 5, _ => 4 };
                await _lab.Live.ReviewNote(_resume, step, token);
                return step == 4 ? "Reviewed • Broker proved no dispatch" : "Reviewed • Independent readback verified";
            }
#endif
            if (command != "reconnect") throw new IOException();
            _session?.Verify(_store);
#if LIVE_LAB
#if LIBRARY_LAB
            if (Direct && _resume.Directory != LocalPath) throw new IOException();
            var phase = _store.GetConfig("AlphaPhase");
            if (Direct)
            {
                var owned = SyncRootRegistrar.RegistrationMatches(LocalPath, _resume.Root, _resume.Provider);
                if (!owned) LabRoot.Outside(LocalPath);
                var action = NativeLifecycle.Decide(phase, owned, !owned,
                    _store.GetConfig("AdoptionActivated") != "", _store.StillCurrent(_resume.Generation) &&
                    CloudPlaceholderService.RootIdentity(LocalPath) == _resume.Plan.RootId, _store.PendingHold() != null);
                if (action == NativeRecovery.Hold) throw new IOException();
                if (action == NativeRecovery.Attach && phase == "Convert")
                {
                    phase = "Attached";
                    _store.SetConfig("AlphaPhase", phase);
                }
            }
            if (Direct && phase is ("Retire" or "Unregister"))
            {
                _lab.ResumeRetirement(_resume);
                _ending = true;
                return "Disconnecting";
            }
            await _lab.Live.Bind(Direct && _store.GetConfig("AlphaPhase") is ("Register" or "Convert"), token);
#else
            await _lab.Live.Bind(false, token);
#endif
#endif
            _sync = await _lab.Reconnect(_resume, _scheduler.RequestLocalRun, token);
#if LIBRARY_LAB
            if (Direct && phase == "Recall")
            {
                _ending = true;
                return "Disconnecting";
            }
#endif
            _reviewed = _scanned = true;
            await _scheduler.SyncNowAsync();
            return "Reconnected";
        }
        if (_reviewed && _session != null && command is "persist" or "revoke")
        {
            await _gate.WaitAsync(token);
            try
            {
                var ticket = _lab.Ticket(false);
                if (command == "persist")
                {
                    _session.Save(_store, ticket);
                    return "Saved • Reopen this lab after exit";
                }
                if (_pair.Pending || _store.GetPendingChanges().Count != 0 ||
                    _store.Continuous(_store.GetConfig("desktop-roots"), false).Queue.Count != 0)
                    return "Blocked • Resolve pending work before ending the session";
#if LIBRARY_LAB
                if (Direct)
                {
                    if (!_healthy || _paused) return "Blocked • Resume and review before disconnecting";
                    _store.SetConfig("AlphaPhase", "Recall");
                }
                else
#endif
                _session.Revoke(_store);
                _ending = true;
                return "Revoked";
            }
            finally { _gate.Release(); }
        }
        if (_reviewed && _session?.Saved != true && command is "ticket" or "detach")
        {
            await _gate.WaitAsync(token);
            try { return _lab.Ticket(command == "detach"); }
            finally { _gate.Release(); }
        }
#endif
        // A running copy owns the scheduler gate. Progress and the interrupt
        // signal must not wait behind that copy. Only the command loop changes
        // the pause bit, and only after dispatch has stopped or settled.
#if LIBRARY_LAB
        if (command == "network" && _reviewed)
            return _lab.Live.Report(Direct && _store.GetConfig("AlphaPhase") == "Attached" &&
                _store.StillCurrent(_store.ExpectedGeneration), _store.PendingHold() != null ||
                _store.GetPendingChanges().Count != 0 || _store.Continuous(_store.GetConfig("desktop-roots"), false).Queue.Count != 0);
#endif
        if (command == "progress")
        {
            var snapshot = _paused ? new DesktopProgress("Paused by you", Paused: true)
                : _replaced ? new DesktopProgress(Replaced, Blocked: true)
#if LIVE_LAB
                : _lab.Live.Transfer is { } live ? live
#endif
                : !_healthy ? new DesktopProgress("Checking • Review required if this persists", Blocked: true)
                : _sync?.Progress ?? new DesktopProgress("Ready • Review samples first");
#if LIVE_LAB
            if (snapshot.Status == "Watching both lab folders")
                snapshot = snapshot with { Status = "Watching • Dedicated Koofr lab" };
#if LIBRARY_LAB
            if (_lab.Live.Hold is { } reason)
                snapshot = new DesktopProgress(reason, Blocked: true);
            else if (!snapshot.Blocked && !snapshot.Active && !_paused && _lab.Live.ReviewCount > 0)
                snapshot = snapshot with { Status = $"{_lab.Live.ReviewCount} remote changes held • Review activity. Other items continue." };
            else if (!snapshot.Blocked && !snapshot.Active && !_paused && _lab.Live.Allowance.Length > 0)
                snapshot = snapshot with { Status = _lab.Live.Allowance };
#endif
#endif
            return System.Text.Json.JsonSerializer.Serialize(snapshot);
        }
#if LIBRARY_LAB
        if (Direct && _reviewed && _replaced && _sync != null && !_paused &&
            command is "inspect-save" or "accept-save")
        {
            await _gate.WaitAsync(token);
            try
            {
                _lab.Verify();
                var accept = command == "accept-save";
                if (accept) await _lab.Live.RevalidateSelection(token);
                var result = await _sync.ReviewReplacement(accept, token);
                if (accept) _scheduler.RequestLocalRun();
                return result;
            }
            finally { _gate.Release(); }
        }
#endif
        if (command is "pause" or "cancel") _sync?.Cancel();
        if (command == "resume")
        {
            await _gate.WaitAsync(token);
            try
            {
                if (!_store.StillCurrent(_store.ExpectedGeneration) || _store.PendingHold() != null || !_pair.Paused)
                    return "Blocked • Cannot resume without independent review";
                _pair.SetPaused(false);
                _paused = false;
                _sync?.Resume();
                _healthy = false;
            }
            finally { _gate.Release(); }
            command = "start";
        }
#if LIVE_LAB
        if (command == "remote" && _reviewed)
        {
            _lab.Live.Invalidate();
            command = "start";
        }
#endif
        if (command == "start")
        {
            try { await _scheduler.SyncNowAsync(); }
            catch (ContinuousFiles.PlaceholderReplacedException) { return Replaced; }
        }
        await _gate.WaitAsync(token);
        try
        {
            if (!_store.StillCurrent(_store.ExpectedGeneration) || _store.PendingHold() != null)
                return "Paused • Independent review required";
            if (_pair.Paused) return "Paused by you • History and queued files retained";
            if (!_healthy) return _replaced ? Replaced : "Paused • Independent review required";
            switch (command)
            {
                case "pause":
                case "cancel":
                    _pair.SetPaused(true);
                    _paused = true;
                    _healthy = false;
                    return "Paused by you • History and queued files retained";
                case "local" when _reviewed && _sync?.CanOpen() == true:
                    return "Open local";
#if !LIVE_LAB
                case "remote" when _reviewed && _sync?.CanOpen() == true:
                    return "Open remote";
#endif
                case "folder" when _pair.CanOpen():
                    return "Open samples";
                case "queue" when _reviewed:
                    return await _pair.QueueAsync(token);
                case "sync" when _reviewed:
                    return await _pair.SyncAsync(token);
                case "start": case "status":
#if PORTABLE_CFAPI
#if LIVE_LAB
                    return _reviewed ? "Watching • Scoped cloud" : "Ready • Dedicated test account";
#else
                    return _reviewed ? "Watching • Temporary CFAPI root" : "Ready • Synthetic catalog only";
#endif
                case "scan" when !_scanned:
#if LIVE_LAB
                    await _lab.Live.Bind(true, token);
#endif
                    var summary = await _lab.Scan(token);
                    _scanned = summary.StartsWith("Matched ", StringComparison.Ordinal);
                    return summary;
                case "approve" when _scanned && !_reviewed:
#if LIVE_LAB
                    await _lab.Live.Bind(true, token);
#endif
                    _sync = await _lab.Start(_scheduler.RequestLocalRun, token);
                    _reviewed = true;
                    _scheduler.RequestLocalRun();
                    return $"Verified {NativeSample.Payloads().Length} • Watching temporary CFAPI root";
#if !LIVE_LAB
                case "cached-recall" when _reviewed:
                    return await _lab.Recall(token, cached: true);
#endif
                case "recall" when _reviewed:
                    return await _lab.Recall(token);
                case "release" when _reviewed:
                    return await _lab.Release(token);
                case "free-samples" when _reviewed:
                    return await _lab.ReleaseSamples(token);
                case "partial" when _reviewed:
                    return await _lab.Partial(token);
#if !LIVE_LAB
                case "revision" when _reviewed:
                    var updated = await _lab.ReviewRemote(token);
                    _scheduler.RequestLocalRun();
                    return updated;
#endif
#else
                    if (_pair.Pending)
                        return _reviewed ? "Protected • 1 pending • Sync pair to verify" : "Ready • 1 pending • Review samples first";
                    return _reviewed ? "Protected • Rehearsal checked • Sync blocked" : "Ready • Synthetic catalog only";
                case "scan":
                    _scanned = _reviewed = false;
                    _sync?.Dispose();
                    _sync = null;
                    _session?.Dispose();
                    _session = new(Library.WorkingCopy, Folder.Native);
                    using (var report = new ReportStore())
                    {
                        var result = await _session.ScanAsync(report, new Progress<ScanProgress>(), token);
                        report.Finish(result);
                        _scanned = _session.Excluded == 0 && result.LocalComplete && result.RemoteComplete &&
                            _session.Count == 3 && result.MatchedFiles == 3;
                        return $"Matched {result.MatchedFiles} • Excluded {_session.Excluded} • {result.ReusableBytes:N0} bytes";
                    }
                case "approve" when _session != null && _scanned && !_reviewed:
                    var check = await _session.RehearseAsync(_ => { }, token);
                    if (check.Cancelled || check.Failed != 0 || check.Verified != 3) throw new IOException();
                    _sync = CloudSyncEngine.OpenNativeLab(_store, _inventory.Backend, _scheduler.RequestLocalRun);
                    _store.RecordActivity(Guid.NewGuid().ToString("N"), Label, Scope, ActivityKind.Review,
                        ActivityState.Succeeded, "catalog", size: check.VerifiedBytes,
                        source: ActivitySource.User, reason: "Rehearsal only. Files unchanged.");
                    _reviewed = true;
                    _scheduler.RequestLocalRun();
                    return "Verified 3 • Watching lab folders only";
#endif
                case "range" when _reviewed:
                    var id = Guid.NewGuid().ToString("N");
                    _store.RecordActivity(id, Label, Scope, ActivityKind.Download, ActivityState.Running, "original", size: 4096);
                    try { await _inventory.CheckRangeAsync(token); }
                    catch
                    {
                        _store.RecordActivity(id, Label, Scope, ActivityKind.Download, ActivityState.Failed, "original");
                        throw;
                    }
                    _store.RecordActivity(id, Label, Scope, ActivityKind.Download, ActivityState.Succeeded,
                        "original", size: 4096, transferred: 4096, reason: "Verified synthetic range");
                    return "Read 4,096 bytes • Offset 123";
#if HOSTED_NATIVE
                case "cfapi" when _reviewed:
                    try { await HostedCycle.Run(_store, token); }
                    catch (Exception ex)
                    {
                        _healthy = false;
                        var frames = new System.Diagnostics.StackTrace(ex, true).GetFrames()
                            .Where(f => f.GetFileLineNumber() > 0).Take(8);
                        return "Blocked " + string.Join("-", frames.Select(f => f.GetFileLineNumber()));
                    }
                    return "Resident • Handoff verified";
#endif
                case "exercise" when _reviewed:
                    await new SyntheticWriter().ExerciseAsync(_store, _inventory.Backend, null, token);
                    return "Scratch cycle verified • Catalog unchanged";
                default: return "Blocked • Review the sample first";
            }
        }
        catch { _healthy = false; throw; }
        finally { _gate.Release(); }
    }

#if NATIVE_DESKTOP
    internal static async Task<int> Run(bool reconnect = false, bool persistent = false)
    {
        if (!Console.IsInputRedirected || !Console.IsOutputRedirected) return 2;
#if PORTABLE_CFAPI
        using var session = persistent ? new LabSession() : null;
        _session = session;
        _resume = reconnect ? LabRoot.Decode(await Console.In.ReadLineAsync()) : session?.Resume;
        // A parent-held ticket may reopen only a temporary session. A saved
        // one always requires startup from its independent durable grant.
        if (reconnect && session?.Saved == true) throw new IOException();
        Attach(_resume?.Workspace ?? Guid.NewGuid().ToString("N"));
#endif
        if (!Path.IsPathFullyQualified(DirectoryPath)) return 2;
#if LIBRARY_LAB
        if (LabLocation.Locations.Length > 0 && !Direct) throw new IOException();
        if (Direct && (!persistent || reconnect)) throw new IOException();
        using var anchor = Direct ? new LocalInventory(Path.GetDirectoryName(LocalPath)!, null) : null;
        if (Direct)
        {
            LabRoot.Outside(Path.GetDirectoryName(LocalPath)!);
            if (_resume == null)
            {
                using var existing = new LocalInventory(LocalPath, null);
                LabRoot.Outside(LocalPath);
            }
        }
#endif
        using var parent = new LocalInventory(Path.GetDirectoryName(DirectoryPath)!, null);
#if PORTABLE_CFAPI
        LabRoot.Outside(Path.GetDirectoryName(DirectoryPath)!);
        if (_resume == null) ContinuousFiles.NewFolder(DirectoryPath);
        else if (CloudSyncEngineRootChanged()) throw new IOException();

        static bool CloudSyncEngineRootChanged()
        {
            using var lab = new LocalInventory(DirectoryPath, null);
            var ticket = _resume!;
            return CloudPlaceholderService.RootIdentity(LocalPath) != ticket.Plan.RootId ||
#if LIBRARY_LAB
                !Direct &&
#endif
                !SyncRootRegistrar.RegistrationMatches(LocalPath, ticket.Root, ticket.Provider) ||
                lab.Children("", default).Any(x => x.Path != "LabLocal" && x.Snapshot == null);
        }
#else
        Directory.CreateDirectory(DirectoryPath);
#endif
        using var root = new LocalInventory(DirectoryPath, null);
        return await OpenCfDrive.Service.SyncWorker.RunDesktopAsync(() =>
        {
            if (root.Children("", default).Any(entry => entry.Snapshot == null
#if PORTABLE_CFAPI
                && !(_resume != null && entry.Path == "LabLocal")
#endif
                ))
                throw new IOException();
            return new NativeWorker(History);
        });
    }
#endif
    public async ValueTask DisposeAsync()
    {
        _sync?.Cancel();
        await _scheduler.DisposeAsync();
        _sync?.Dispose();
#if PORTABLE_CFAPI
        _lab.Close(retain: _session?.Saved == true && !_ending);
#if LIBRARY_LAB
        if (_ending && Direct) _session!.Revoke(_store);
#endif
        if (_ending) _session!.Closed();
#else
        _session?.Dispose();
#endif
        _inventory.Dispose();
        _gate.Dispose();
    }
}

#if LIBRARY_LAB
// Independent enrollment. The picker can select a registered location,
// never grant itself a new scope. Profiles contain no account credential.
internal sealed record LabLocation(string Local, string Remote, string Identity, string Proof)
{
    internal static readonly LabLocation[] Locations = Read();
    private static LabLocation[] Read()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "Management", "locations.dat");
        if (!File.Exists(file)) return [];
        using var parent = new OpenCfDrive.Core.Migration.LocalInventory(Path.GetDirectoryName(file)!, null);
        using var pin = OpenCfDrive.Core.Migration.LocalInventory.Open(file, false);
        if (OpenCfDrive.Core.Migration.LocalInventory.Inspect(pin, false).Size > 65536) throw new IOException();
        var bytes = System.Security.Cryptography.ProtectedData.Unprotect(File.ReadAllBytes(file),
            "NativeDirectory26"u8.ToArray(), System.Security.Cryptography.DataProtectionScope.CurrentUser);
        var rows = System.Text.Json.JsonSerializer.Deserialize<LabLocation[]>(bytes) ?? throw new IOException();
        if (rows.Length is 0 or > 32 || !parent.Unchanged()) throw new IOException();
        foreach (var row in rows)
        {
            static bool Safe(string path) => Path.IsPathFullyQualified(path) &&
                Path.GetFullPath(path) == path && path.Length > 3 && path[1] == ':' &&
                !path.EndsWith('\\') && new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Fixed;
            if (!Safe(row.Local) || !Safe(row.Proof) || row.Identity.Length != 40 ||
                row.Remote.Length == 0 || !row.Remote.Split('/').All(OpenCfDrive.Core.Migration.MigrationPreflight.ValidName))
                throw new IOException();
            foreach (var other in new[] { row.Proof, Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory) })
                if ((row.Local + "\\").StartsWith(other + "\\", StringComparison.OrdinalIgnoreCase) ||
                    (other + "\\").StartsWith(row.Local + "\\", StringComparison.OrdinalIgnoreCase)) throw new IOException();
        }
        return rows;
    }
    internal static LabLocation? Resolve()
    {
        if (Locations.Length == 0) return null;
        var row = Locations.Single(p => p.Local == Environment.GetEnvironmentVariable("OCFD_ALPHA_LOCAL") &&
            p.Remote == Environment.GetEnvironmentVariable("OCFD_TEST_SUBTREE"));
        if (OpenCfDrive.Core.CloudFiles.CloudPlaceholderService.RootIdentity(row.Local) != row.Identity)
            throw new IOException();
        return row;
    }
}
#endif

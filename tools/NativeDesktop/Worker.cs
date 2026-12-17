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
{
    private readonly SqliteMetadataStore _store;
    private readonly SyncScheduler _scheduler;
    private readonly NativeSample _inventory = new();
    private AdoptionSession? _session;
    private bool _reviewed;
    private bool _scanned;
    private volatile bool _healthy;
    private readonly SemaphoreSlim _gate = new(1);
    private string Scope => _inventory.Binding;
    private const string Label = "Koofr Native Lab";

    internal static string DirectoryPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenCfDrive.Native.Synthetic.16");
    internal static string History => Path.Combine(DirectoryPath, "activity.db");

    internal NativeWorker(string history)
    {
        _store = SqliteMetadataStore.OpenPrimary(history, history + ".fallback",
            () => !File.Exists(history + ".generation"));
        if (!_store.BindScope(Scope)) throw new IOException();
        _scheduler = new SyncScheduler(Poll, SyncScheduler.DefaultInterval);
    }

    private async Task Poll(bool full, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            _healthy = false;
            if (!_store.StillCurrent(_store.ExpectedGeneration) || _store.PendingHold() != null) return;
            var backend = _inventory.Backend;
            if (await backend.CheckAsync(token) != ConnectionState.Ready ||
                !(await _inventory.ListAsync("", token)).Complete) throw new IOException();
            _healthy = true;
        }
        catch
        {
            _store.RecordActivity(Guid.NewGuid().ToString("N"), Label, Scope, ActivityKind.Pause,
                ActivityState.Blocked, "catalog", reason: "Native verification stopped");
            throw;
        }
        finally { _gate.Release(); }
    }

    internal async Task<string> Command(string command, CancellationToken token)
    {
        if (command == "start") await _scheduler.SyncNowAsync();
        await _gate.WaitAsync(token);
        try
        {
            if (!_healthy || !_store.StillCurrent(_store.ExpectedGeneration) || _store.PendingHold() != null) return "Paused • Independent review required";
            switch (command)
            {
                case "start": case "status":
                    return _reviewed ? "Protected • Rehearsal checked • Sync blocked" : "Ready • Synthetic catalog only";
                case "scan":
                    _scanned = _reviewed = false;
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
                    _store.RecordActivity(Guid.NewGuid().ToString("N"), Label, Scope, ActivityKind.Review,
                        ActivityState.Succeeded, "catalog", size: check.VerifiedBytes,
                        source: ActivitySource.User, reason: "Rehearsal only. Files unchanged.");
                    _reviewed = true;
                    return "Verified 3 • No conversion • Sync blocked";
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
                    await HostedCycle.Run(_store, token);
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

    internal static async Task<int> Run()
    {
        if (!Console.IsInputRedirected || !Console.IsOutputRedirected) return 2;
        using var owner = new EventWaitHandle(false, EventResetMode.ManualReset,
            @"Local\OpenCfDrive-Native-Synthetic-Worker-16", out var first);
        if (!first) return 3;
        var directory = Directory.CreateDirectory(DirectoryPath);
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            directory.EnumerateFileSystemInfos().Any(f => f.Attributes.HasFlag(FileAttributes.ReparsePoint))) return 4;
        await using var worker = new NativeWorker(History);
        Console.OutputEncoding = new System.Text.UTF8Encoding(false);
        while (await Console.In.ReadLineAsync() is { } command && command != "stop")
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            try { Console.WriteLine(await worker.Command(command, deadline.Token)); }
#if HOSTED_NATIVE
            catch (Exception error)
            {
                // No response strings, local names, paths or stack traces in hosted logs.
                var line = new System.Diagnostics.StackTrace(error, true).GetFrames()
                    .FirstOrDefault(f => f.GetMethod()?.DeclaringType == typeof(HostedCycle))?.GetFileLineNumber();
                Console.Error.WriteLine($"Native check stopped ({error.GetType().Name}, checkpoint {line})");
                Console.WriteLine("Paused • Verification incomplete");
            }
#else
            catch { Console.WriteLine("Paused • Verification incomplete"); }
#endif
        }
        return 0;
    }

    public async ValueTask DisposeAsync()
    {
        await _scheduler.DisposeAsync();
        _session?.Dispose();
        _inventory.Dispose();
        _gate.Dispose();
    }
}

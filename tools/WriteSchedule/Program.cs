using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using OpenCfDrive.Core.Backends;
using Mutation = OpenCfDrive.Core.Backends.Mutation;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Control;
using ActivityKind = OpenCfDrive.Core.Control.ActivityKind;
using OpenCfDrive.Core.Storage;

// A single, generated local edit. No account, credential, remote name,
// destination or caller-selected input file crosses this interface.
internal sealed class Program : ICloudWriter
{
    private Process? _gate;
    private string _challenge = "";
    private int _calls;
    private bool _lost, _bad;
    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(s)));
    private static string Content(string s) => "sha256:" + Hash(s).ToLowerInvariant();
    private static void Check(bool ok)
    {
        if (!ok) throw new IOException();
    }

    private static async Task<int> Main(string[] args)
    {
        try
        {
            if (args is ["--check"])
            {
                await new Program().Run();
                await new Program { _lost = true }.Run();
                await new Program { _bad = true }.Run();
                return 0;
            }
            if (args is not ["--bound-edit", var hash] || Environment.GetEnvironmentVariable("CI") != null ||
                Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != null) return 2;
            var file = Path.Join(AppContext.BaseDirectory, "gate.exe");
            using var pin = File.OpenRead(file);
            Check(Convert.ToHexString(SHA256.HashData(pin)) == hash);
            var start = new ProcessStartInfo(file, "scheduled")
            {
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory
            };
            start.Environment.Clear();
            foreach (var key in new[] { "SystemRoot", "WINDIR", "LOCALAPPDATA", "USERPROFILE", "APPDATA", "TEMP", "TMP" })
                start.Environment[key] = Environment.GetEnvironmentVariable(key);
            using var child = Process.Start(start) ?? throw new IOException();
            try { await new Program { _gate = child }.Run(); }
            finally
            {
                child.StandardInput.Close();
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(6));
            }
            return 0;
        }
        catch
        {
            Console.WriteLine("Stopped. Review both journals and the local guard before further action.");
            return 1;
        }
    }

    private async Task Run()
    {
        using var expired = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token = expired.Token;
        var root = Directory.CreateTempSubdirectory("scheduled-lab-");
        string db = Path.Combine(root.FullName, "queue.db");
        var store = SqliteMetadataStore.OpenPrimary(db, db + ".unused", () => !root.EnumerateFileSystemInfos().Any());
        if (_gate != null)
        {
            string ready = await _gate.StandardOutput.ReadLineAsync(token) ?? "";
            Check(ready.StartsWith("verified-b ", StringComparison.Ordinal) && ready.Length == 75);
            _challenge = ready[11..];
            Check(_challenge.All(char.IsAsciiHexDigitLower));
        }
        else _challenge = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        string scope = Hash(_challenge);
        Check(store.BindScope(scope));
        string local = Path.Join(root.FullName, "LabLocal", "original");
        string cache = Path.Join(root.FullName, "LabRemote", "original");
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ContinuousSync? current = null;
        var watching = false;
        await using (var scheduler = new SyncScheduler(async (_, stop) =>
        {
            await current!.Run(stop);
            if (_calls != 0 || current.Progress.Blocked) finished.TrySetResult();
        }, SyncScheduler.DefaultInterval))
        {
            using var sync = current = new ContinuousSync(store, scope, () =>
            {
                if (Volatile.Read(ref watching)) scheduler.RequestLocalRun();
            }) { EditWriter = this };
            // Mirror just the verified fixed first observation. No claim
            // about other objects or the completeness of a drive.
            File.WriteAllText(local, "fixture-b");
            File.WriteAllText(cache, "fixture-b");
            await sync.Run(token);
            Check(!sync.Progress.Blocked && _calls == 0 && store.PendingHold() == null);
            Volatile.Write(ref watching, true);
            File.WriteAllText(local, "fixture-c");
            await finished.Task.WaitAsync(token);
            await scheduler.SyncNowAsync().WaitAsync(token);
            Volatile.Write(ref watching, false);
            Check(_calls == 1);
        }
        var reopened = SqliteMetadataStore.OpenPrimary(db, db + ".unused", () => false);
        Check(reopened.ExpectedGeneration == store.ExpectedGeneration && reopened.BindScope(scope));
        using var again = new ContinuousSync(reopened, scope, () => { }) { EditWriter = this };
        await again.Run(token);
        var events = reopened.Activities(kind: ActivityKind.Upload);
        bool review = _lost || _bad;
        Check(_calls == 1 && events.Select(e => e.OperationId).Distinct().Count() == 1 &&
            events.Any(e => e.State == ActivityState.Queued) &&
            events.Count(e => e.State == ActivityState.Succeeded) == (review ? 0 : 1) &&
            (reopened.PendingHold() != null) == review && File.ReadAllText(local) == "fixture-c" &&
            File.ReadAllText(cache) == (review ? "fixture-b" : "fixture-c"));
        Console.WriteLine($"broker={(_gate == null ? "synthetic" : "bound")} watched_edits=1 proposals=1 confirmed={(review ? 0 : 1)} review={review} repeat=0");
    }

    public async Task<MutationReceipt> ExecuteAsync(Mutation plan, Stream? body, IProgress<long>? progress, CancellationToken token)
    {
        Check(Interlocked.Increment(ref _calls) == 1 && plan is
            { Kind: MutationKind.ReplaceFile, Source: "original", Target: "original", BodyLength: 9,
              Identity.Provider: Provider.KoofrNative, Expected: { Size: 9, Path: "original", IsDirectory: false } } &&
            Guid.TryParseExact(plan.Permit, "N", out _) && plan.Expected.Hash == Content("fixture-b") &&
            plan.BodySha256 == Content("fixture-c") && body?.Length == 9);
        byte[] data = new byte[9];
        await body!.ReadExactlyAsync(data, token);
        Check(data.AsSpan().SequenceEqual("fixture-c"u8));
        if (_gate != null)
        {
            var pipe = _gate.StandardInput.BaseStream;
            await pipe.WriteAsync(Encoding.ASCII.GetBytes(_challenge + " "), token);
            await pipe.WriteAsync(data, token);
            await pipe.FlushAsync(token);
            _gate.StandardInput.Close();
            Check(await _gate.StandardOutput.ReadLineAsync(token) == "probe=4 response_status=200");
            Check(await _gate.StandardOutput.ReadLineAsync(token) == "verified-c " + _challenge);
            var summary = await _gate.StandardOutput.ReadLineAsync(token);
            await _gate.WaitForExitAsync(token);
            Check(_gate.ExitCode == 0 && summary != null && System.Text.RegularExpressions.Regex.IsMatch(summary,
                @"\Aresponse_slots=\d+ received_bytes=\d+ incomplete=false\z"));
            Console.WriteLine(summary);
        }
        if (_lost) return new(DispatchState.PossiblySent, Disposition.Unknown, RemoteFault.Timeout, null);
        return new(DispatchState.Answered, Disposition.Confirmed, RemoteFault.None,
            new() { Name = "original", Path = "original", Size = 9, Hash = Content(_bad ? "fixture-b" : "fixture-c") });
    }
}

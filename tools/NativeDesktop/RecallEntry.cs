using System.Diagnostics;
using System.Text.RegularExpressions;

namespace OpenCfDrive.App;

// Compiled only into the separate acceptance executable. No endpoint,
// path, secret or client-selected request is accepted on this interface.
internal static class RecallEntry
{
    internal static int Run(string[] args)
    {
        if (args is not (["--fixture"] or ["--fixture-provider"] or ["--bound-provider"])) return 2;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(115));
        var dispatched = 0;
        async Task<byte[]> Fetch(CancellationToken token)
        {
            if (Interlocked.Exchange(ref dispatched, 1) != 0) throw new IOException();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, token);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            var ct = timeout.Token;
            var folder = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "provider"));
            var file = Path.Combine(folder, "MetadataVault.exe");
            using var safe = new Core.Migration.LocalInventory(folder, null);
            if (safe.Children("", ct).Any(x => x.Directory || x.Snapshot == null)) throw new IOException();
            using var held = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            var start = new ProcessStartInfo(file)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = folder,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                ArgumentList = { args[0] == "--fixture-provider" ? "--provide-fixture" : "--provide" }
            };
            start.Environment.Clear();
            foreach (var name in new[] { "SystemRoot", "USERPROFILE", "LOCALAPPDATA", "ProgramFiles",
                         "TEMP", "TMP", "DOTNET_ROOT" })
                if (Environment.GetEnvironmentVariable(name) is { } value) start.Environment[name] = value;
            ct.ThrowIfCancellationRequested();
            using var child = Process.Start(start) ?? throw new IOException();
            try
            {
                await child.StandardInput.BaseStream.WriteAsync("FETCH original/9\n"u8.ToArray(), ct);
                child.StandardInput.Close();
                var body = new byte[10];
                var audit = new byte[128];
                var count = child.StandardOutput.BaseStream.ReadAtLeastAsync(body, body.Length, false, ct).AsTask();
                var length = child.StandardError.BaseStream.ReadAtLeastAsync(audit, audit.Length, false, ct).AsTask();
                await Task.WhenAll(count, length, child.WaitForExitAsync(ct));
                var status = System.Text.Encoding.ASCII.GetString(audit, 0, length.Result).TrimEnd('\r', '\n');
                if (child.ExitCode != 0 || count.Result != 9 || !body.AsSpan(0, 9).SequenceEqual("fixture-a"u8)
                    || !Regex.IsMatch(status, @"\Aresult=ok metadata=6 bytes=[0-9]{1,7} content=1 received=9 status=200\z"))
                    throw new IOException();
                Console.WriteLine(status);
                return body[..9];
            }
            finally
            {
                if (!child.HasExited) child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync();
            }
        }
        try
        {
            var code = ScopedRecall.RunAsync(args[0] == "--fixture" ? null : Fetch, deadline.Token)
                .GetAwaiter().GetResult();
            return code != 0 ? code : dispatched == (args[0] == "--fixture" ? 0 : 1) ? 0 : 3;
        }
        catch { Console.Error.WriteLine("Recall verification stopped."); return 1; }
    }
}

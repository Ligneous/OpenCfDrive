#if INSPECTION_CI
using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Principal;
using OpenCfDrive.Core.Migration;

namespace OpenCfDrive.App;

// Compiled only in the disposable Windows job. The account transport is
// replaced with synthetic metadata. The pipe and scan are the product code.
internal static class InspectionCheck
{
    private static async Task<int> Probe()
    {
        using var socket = new TcpClient(AddressFamily.InterNetwork);
        try
        {
            await socket.ConnectAsync("api.github.com", 443).WaitAsync(TimeSpan.FromSeconds(10));
            return 0;
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.AccessDenied) { return 27; }
    }

    internal static async Task<int> Run(string mode, string endpoint)
    {
        if (!Guid.TryParseExact(endpoint, "N", out _)) return 10;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(55));
        var token = timeout.Token;
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
        var canary = Path.Combine(root, "synthetic.dat");
        var marker = Path.Combine(root, endpoint + ".ready");
        var peer = new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null);
        using var identity = WindowsIdentity.GetCurrent();
        if (mode == "server")
        {
            if (identity.User == peer || File.ReadAllBytes(canary).Length != 32) return 11;
            int requests = 0;
            var serving = InspectionChannel.Serve(endpoint, peer, pid =>
            {
                using var p = Process.GetProcessById(pid);
                var expected = Path.Combine(root, "reader", Path.GetFileName(Environment.ProcessPath)!);
                return string.Equals(expected, p.MainModule?.FileName, StringComparison.OrdinalIgnoreCase);
            }, () =>
            {
                if (++requests > 2) throw new IOException();
                var row = new InspectionChannel.Item("fixture.txt", false, 4, 1700000000000,
                    Convert.ToHexString(MD5.HashData("demo"u8)), Convert.ToHexString(SHA256.HashData("demo"u8)));
                return Task.FromResult(new InspectionChannel.Frame([row], 2 - requests, 4102444800, 1));
            }, token);
            File.WriteAllText(marker, Environment.ProcessId.ToString());
            await serving;
            return requests == 2 ? 0 : 12;
        }
        if (identity.User != peer) return 13;
        if (mode == "control") return await Probe();
        try { File.ReadAllBytes(canary); return 14; }
        catch (UnauthorizedAccessException) { }
        if (await Probe() != 27) return 15;
        var broker = int.Parse(File.ReadAllText(marker));
        await using var stream = await InspectionChannel.Connect(endpoint, broker, token);
        var before = await stream.Observe(token);
        using var report = new ReportStore();
        var preview = await MigrationPreflight.ScanAsync(Path.Combine(root, "fixture"),
            new InspectionChannel.Inventory(before), report.Append, cancellationToken: token);
        var after = await stream.Observe(token);
        await stream.Finish(token);
        report.Finish(preview);
        if (preview.MatchedFiles != 1 || preview.ReusableBytes != 0 ||
            !before.Items.SequenceEqual(after.Items)) return 16;
        try { await stream.Observe(token); return 17; }
        catch (IOException) { return 0; }
    }
}
#endif

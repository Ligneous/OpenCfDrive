using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using OpenCfDrive.Core.Migration;
using OpenCfDrive.Core.Models;

namespace OpenCfDrive.App;

// The reader can ask for one before/after pair. No paths, addresses, verbs,
// arbitrary arguments or credentials cross the request side of this pipe.
internal sealed class InspectionChannel(NamedPipeClientStream pipe, int expected) : IAsyncDisposable
{
    internal sealed record Item(string Path, bool Dir, long Size, long Modified, string MD5, string SHA256,
        bool Restricted = false);
    internal sealed record Frame(Item[] Items, int Remaining, long Expires, int Requests, bool WriteHold = false);
    private sealed record Reply(string State, string ID, Dictionary<string, Item> Members, byte[]? Data,
        int Remaining, string[]? Restricted, long Expires, Metrics Stats, bool WriteHold);
    private sealed record Metrics(int Requests, long ContentBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int id);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out int id);

    private static void Check(bool ok)
    {
        if (!ok) throw new IOException("Inspection evidence unavailable.");
    }

    internal static async Task<InspectionChannel> Connect(string name, int pid, CancellationToken token)
    {
        var stream = new NamedPipeClientStream(".", "OCFD-Inspect-" + name, PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        try
        {
            await stream.ConnectAsync(15000, token);
            Check(GetNamedPipeServerProcessId(stream.SafePipeHandle, out int id) && pid == id);
            return new(stream, pid);
        }
        catch { stream.Dispose(); throw; }
    }

    private int _sequence;
    internal async Task<Frame> Observe(CancellationToken token)
    {
        Check(++_sequence <= 2 && GetNamedPipeServerProcessId(pipe.SafePipeHandle, out int id) && id == expected);
        await pipe.WriteAsync(new byte[] { (byte)_sequence }, token);
        var prefix = new byte[4];
        await pipe.ReadExactlyAsync(prefix, token);
        var length = BitConverter.ToInt32(prefix);
        Check(length is > 0 and <= 131072);
        var bytes = new byte[length];
        await pipe.ReadExactlyAsync(bytes, token);
        var frame = JsonSerializer.Deserialize<Frame>(bytes) ?? throw new IOException();
        Check(frame.Expires > DateTimeOffset.UtcNow.ToUnixTimeSeconds() && frame.Items.Length <= 100 &&
            frame.Requests > 0 && frame.Remaining >= 0);
        return frame;
    }

    internal static async Task Serve(string name, SecurityIdentifier peer, Func<int, bool> permitted,
        Func<Task<Frame>> read, CancellationToken token)
    {
        Check(Guid.TryParseExact(name, "N", out _));
        var policy = new PipeSecurity();
        policy.SetAccessRuleProtection(true, false);
        policy.AddAccessRule(new PipeAccessRule(peer, PipeAccessRights.ReadWrite, System.Security.AccessControl.AccessControlType.Allow));
        using var user = WindowsIdentity.GetCurrent();
        policy.AddAccessRule(new PipeAccessRule(user.User!, PipeAccessRights.FullControl, System.Security.AccessControl.AccessControlType.Allow));
        using var server = NamedPipeServerStreamAcl.Create("OCFD-Inspect-" + name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, policy);
        await server.WaitForConnectionAsync(token);
        var command = new byte[1];
        for (int turn = 1; turn <= 2; turn++)
        {
            await server.ReadExactlyAsync(command, token);
            Check(command[0] == turn && GetNamedPipeClientProcessId(server.SafePipeHandle, out int pid) &&
                permitted(pid) && new NTAccount(server.GetImpersonationUserName()).Translate(typeof(SecurityIdentifier)).Equals(peer));
            var frame = await read();
            var bytes = JsonSerializer.SerializeToUtf8Bytes(frame);
            Check(bytes.Length <= 131072);
            await server.WriteAsync(BitConverter.GetBytes(bytes.Length), token);
            await server.WriteAsync(bytes, token);
        }
        // Keep the last response alive until the peer acknowledges receipt.
        await server.ReadExactlyAsync(command, token);
        Check(command[0] == 0);
    }

    internal static ProcessStartInfo StartInfo(string exe, string args)
    {
        var info = new ProcessStartInfo(exe, args)
        {
            WorkingDirectory = Path.GetDirectoryName(exe)!, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
        };
        info.Environment.Clear();
        foreach (var k in new[] { "SystemRoot", "USERPROFILE", "LOCALAPPDATA", "ProgramFiles", "TEMP", "TMP",
                     "WINDIR", "APPDATA", "SystemDrive", "DOTNET_ROOT" })
            if (Environment.GetEnvironmentVariable(k) is string value) info.Environment[k] = value;
        return info;
    }

    // The portable package contains no broker, policies or enrollment.
    internal static string BrokerFolder()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        var location = Path.Combine(folder.Parent!.FullName, "NativeGate-" + LiveLibrary.Gate[..12]);
        using var anchor = new LocalInventory(location, null);
        var config = Path.Combine(location, "desktop.name");
        using var pin = LocalInventory.Open(config, false);
        Check(LocalInventory.Inspect(pin, false).Size <= 48 && File.ReadAllText(config) == folder.Name &&
            anchor.Unchanged());
        return location;
    }

    internal static async Task<int> Host(string name, int parent)
    {
        using var owner = Process.GetProcessById(parent);
        Check(owner.MainModule?.FileName == Environment.ProcessPath && !owner.HasExited);
        var location = LabLocation.Resolve() ?? throw new IOException();
        using var root = new LocalInventory(location.Local, null);
        var folder = BrokerFolder();
        using var pin = new LocalInventory(folder, null);
        var exe = Path.Combine(folder, "gate.exe");
        using var file = File.Open(exe, FileMode.Open, FileAccess.Read, FileShare.Read);
        Check(Convert.ToHexString(SHA256.HashData(file)) == LiveLibrary.Gate);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        using var self = WindowsIdentity.GetCurrent();
        Process? gate = null;
        try
        {
            await Serve(name, self.User!, pid => pid == owner.Id && !owner.HasExited, async () =>
            {
                Check(LabLocation.Resolve() == location && root.Unchanged() && pin.Unchanged());
                gate ??= Process.Start(StartInfo(exe, "stream24")) ?? throw new IOException();
                // Never forward a frame. Construct only this single reviewed verb.
                await gate.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { Kind = "inspect", Path = location.Remote }));
                await gate.StandardInput.FlushAsync();
                var result = await gate.StandardOutput.ReadLineAsync(deadline.Token);
                Check(result is { Length: > 0 and <= 131072 } &&
                    await gate.StandardError.ReadLineAsync(deadline.Token) == "end");
                var r = JsonSerializer.Deserialize<Reply>(result!) ?? throw new IOException();
                var prefix = location.Remote + "/";
                Check(r.State == "observed" && r.ID == "" && r.Data == null && r.Stats.ContentBytes == 0 &&
                    r.Members.Count <= 100 && r.Members.TryGetValue(location.Remote, out var anchor) &&
                    anchor.Path == location.Remote && anchor.Dir && root.Unchanged() && pin.Unchanged() &&
                    (r.Restricted ?? []).All(s => r.Members.TryGetValue(s, out var entry) && !entry.Dir && entry.Path == s));
                var members = r.Members.Where(p => p.Key.StartsWith(prefix, StringComparison.Ordinal))
                    .Select(p => p.Key != p.Value.Path ? throw new IOException() :
                        p.Value with { Path = p.Key[prefix.Length..],
                            Restricted = r.Restricted?.Contains(p.Key) == true })
                    .OrderBy(i => i.Path, StringComparer.Ordinal).ToArray();
                return new Frame(members, r.Remaining, r.Expires, r.Stats.Requests, r.WriteHold);
            }, deadline.Token);
            return 0;
        }
        finally
        {
            if (gate != null)
            {
                using (gate)
                {
                    gate.StandardInput.Close();
                    await gate.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(130));
                }
            }
        }
    }

    internal async Task Finish(CancellationToken token) => await pipe.WriteAsync(new byte[] { 0 }, token);
    public ValueTask DisposeAsync() => pipe.DisposeAsync();

    // Observed metadata cannot turn an omission into an absence assertion.
    internal sealed class Inventory : IRemoteInventory
    {
        private readonly Dictionary<string, List<CloudItem>> _children = new(StringComparer.Ordinal);
        internal Inventory(Frame snapshot)
        {
            var entries = snapshot.Items.ToDictionary(i => i.Path, StringComparer.Ordinal);
            foreach (var i in snapshot.Items)
            {
                var parts = i.Path.Split('/');
                var parent = string.Join('/', parts.SkipLast(1));
                Check(parts.Length <= 5 && parts.All(MigrationPreflight.ValidName) &&
                    (parent == "" || entries.TryGetValue(parent, out var folder) && folder.Dir));
                if (!i.Dir) Check(i.Modified > 0 && i.Size is >= 0 and <= 32 << 20 &&
                    i.MD5.Length == 32 && i.MD5.All(char.IsAsciiHexDigit) &&
                    i.SHA256.Length == 64 && i.SHA256.All(char.IsAsciiHexDigit));
                if (!_children.TryGetValue(parent, out var list)) _children[parent] = list = [];
                list.Add(new CloudItem { Path = i.Path, Name = parts[^1], Size = i.Size, IsDirectory = i.Dir,
                    ModifiedTime = i.Dir ? null : DateTimeOffset.FromUnixTimeMilliseconds(i.Modified),
                    Hash = i.Dir || i.Restricted ? null : "md5:" + i.MD5 });
            }
        }

        public Task<InventoryListing> ListAsync(string directory, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(new InventoryListing(_children.GetValueOrDefault(directory) ?? [], false,
                ObservationOnly: true, TrustedObservations: true));
        }
    }
}

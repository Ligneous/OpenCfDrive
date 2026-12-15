using System.Security.Cryptography;
using System.Runtime.InteropServices;
using OpenCfDrive.Core.Interop;
using OpenCfDrive.Core.CloudFiles;

namespace AdoptionProbe;

public static class Probe
{
    public const string Name = "crash.bin";
    public static byte[] Payload => Enumerable.Range(0, 65536).Select(i => (byte)(i * 17)).ToArray();
    public static string Folder(Guid id) => Path.Combine(Path.GetTempPath(), "adoption-" + id.ToString("N"));
    public static bool Hosted => Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
        Environment.GetEnvironmentVariable("ADOPTION_RUNNER") == "github-hosted";

    // Reject all fetches except the explicit lifecycle read against a test backend.
    public sealed class Connection : IDisposable
    {
        private readonly CF_CALLBACK _callback;
        private readonly CF_CONNECTION_KEY _key;
        private int _fetches;

        public Connection(string root, Func<byte[]>? download = null)
        {
            _callback = new CF_CALLBACK((i, p) =>
            {
                Interlocked.Increment(ref _fetches);
                var info = Marshal.PtrToStructure<CF_CALLBACK_INFO>(i);
                var data = Marshal.PtrToStructure<CF_CALLBACK_PARAMETERS>(p).FetchData;
                var op = new CF_OPERATION_INFO
                {
                    StructSize = 48, Type = CF_OPERATION_TYPE.CF_OPERATION_TYPE_TRANSFER_DATA,
                    ConnectionKey = info.ConnectionKey, TransferKey = info.TransferKey
                };
                var args = new CF_OPERATION_PARAMETERS
                {
                    ParamSize = 40, TransferData = new() { Offset = data.RequiredFileOffset, Length = data.RequiredLength,
                        CompletionStatus = unchecked((int)0xC0000001) }
                };
                var buffer = IntPtr.Zero;
                try
                {
                    if (download != null)
                    {
                        var bytes = download();
                        var length = checked((int)data.RequiredLength);
                        if (length <= 0 || length > bytes.Length) throw new IOException();
                        buffer = Marshal.AllocHGlobal(length);
                        Marshal.Copy(bytes, checked((int)data.RequiredFileOffset), buffer, length);
                        args.TransferData.Buffer = buffer;
                        args.TransferData.CompletionStatus = 0;
                    }
                }
                catch { args.TransferData.CompletionStatus = unchecked((int)0xC0000001); }
                try { CfApi.CfExecute(ref op, ref args); }
                finally { Marshal.FreeHGlobal(buffer); }
            });
            CF_CALLBACK_REGISTRATION[] callbacks =
            [
                new() { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_FETCH_DATA, Callback = Marshal.GetFunctionPointerForDelegate(_callback) },
                new() { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NONE }
            ];
            Marshal.ThrowExceptionForHR(CfApi.CfConnectSyncRoot(root, callbacks, IntPtr.Zero,
                CF_CONNECT_FLAGS.CF_CONNECT_FLAG_NONE, out _key));
        }

        public int Requests => Volatile.Read(ref _fetches);

        private bool _closed;
        public void Dispose()
        {
            if (_closed) return;
            _closed = true;
            Marshal.ThrowExceptionForHR(CfApi.CfDisconnectSyncRoot(_key));
            GC.KeepAlive(_callback);
        }
    }

    public static int Main()
    {
        try { return ConvertOne(); }
        catch (Exception ex)
        {
            Console.WriteLine($"probe-error {ex.GetType().Name} {ex.HResult:X8}");
            return 6;
        }
    }

#if ADOPTION_LAB
    private static async Task<int> Reopen(string root, string db, int port, string approval)
    {
        const string remote = "handoff:";
        string endpoint = $"http://127.0.0.1:{port}";
        async Task<bool> Check(CancellationToken token)
        {
            using var rc = new OpenCfDrive.Core.Services.RcloneRcClient(endpoint);
            var list = await rc.ListDirectoryAsync(remote, "", token);
            return list.Count == 2 && list.All(x => !x.IsDirectory && x.Size == 8) &&
                list.Any(x => x.Name == "first.txt") && list.Any(x => x.Name == "second.txt");
        }
        await using var engine = new CloudSyncEngine(root, remote, endpoint, db)
        {
            ActivatedAdoption = new(approval, "synthetic", Check)
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var status = await engine.InitializeAsync(timeout.Token);
        if (!status.Registered || !status.Connected) return 10;
        engine.StartWatcher();
        engine.StartBackgroundSync();
        await engine.SyncNowAsync().WaitAsync(timeout.Token);
        return 0;
    }
#endif

    private static int ConvertOne()
    {
        if (!Hosted || !Console.IsInputRedirected ||
            !Guid.TryParseExact(Console.ReadLine(), "N", out var id) ||
            !long.TryParse(Console.ReadLine(), out var expected) || expected == 0) return 1;

        var folder = Folder(id);
#if ADOPTION_LAB
        if (expected == long.MinValue + 1)
        {
            var root = Path.Combine(folder, "drive");
            if (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint) ||
                !long.TryParse(Console.ReadLine(), out var rootId) || rootId == 0 ||
                new CloudPlaceholderService().QueryState(root).FileId != rootId ||
                !int.TryParse(Console.ReadLine(), out var port) || port is <= 1024 or > 65535 ||
                Console.ReadLine() is not { Length: 64 } approval) return 9;
            return Reopen(root, Path.Combine(folder, "state.db"), port, approval).GetAwaiter().GetResult();
        }
#endif
        if (expected == long.MinValue)
        {
            var root = Path.Combine(folder, "drive");
            if (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint) ||
                !long.TryParse(Console.ReadLine(), out var rootId) || rootId == 0 ||
                new CloudPlaceholderService().QueryState(root).FileId != rootId) return 2;
            return Directory.GetFiles(root).Length == 2 ? 0 : 8;
        }
        var path = Path.Combine(folder, "drive", Name);
        if (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint) ||
            File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return 2;
        var service = new CloudPlaceholderService();
        using var connection = new Connection(Path.Combine(folder, "drive"));
        using var input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (service.QueryState(path).FileId != expected || input.Length != Payload.Length ||
            !SHA256.HashData(input).SequenceEqual(SHA256.HashData(Payload))) return 3;
        if (!service.ConvertToPlaceholder(path, CloudPlaceholderService.BuildFileIdentity(Name), true)) return 4;
        if (connection.Requests != 0) return 7;
        Console.WriteLine("converted");
        Console.Out.Flush();
        Console.ReadLine();
        return 5;
    }
}

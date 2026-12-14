using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using AdoptionProbe;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Interop;
using OpenCfDrive.Core.Storage;
using OpenCfDrive.Tests.TestSupport;

namespace OpenCfDrive.Tests;

// Test-only single-writer experiment. No sync engine, production settings or live remote.
public sealed class AdoptionContractTests
{
    private readonly CloudPlaceholderService _cloud = new();
    private readonly Guid _id = Guid.NewGuid();
    private string Folder => Probe.Folder(_id);
    private string Root => Path.Combine(Folder, "drive");
    private string Db => Path.Combine(Folder, "state.db");
    private int _fetches, _contentRequests, _metadataRequests, _conversions;

    private sealed record Evidence(string Name, long Size, string Hash);
    private static readonly string Digest = Convert.ToHexString(SHA256.HashData(Probe.Payload));
    private static readonly string[] Cases = ["first", "second", Probe.Name, "db", "changed", "short",
        "different", "busy", "replaced", "refused", "foreign"];

    private async Task Serve(HttpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await listener.GetContextAsync().WaitAsync(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            using var response = ctx.Response;
            if (ctx.Request.HttpMethod != "GET" || ctx.Request.RawUrl != "/inventory" ||
                ctx.Request.HasEntityBody || ctx.Request.Headers["Range"] != null)
            {
                Interlocked.Increment(ref _contentRequests);
                response.StatusCode = 403;
                continue;
            }
            Interlocked.Increment(ref _metadataRequests);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(Cases.Select(n => new Evidence(n, Probe.Payload.Length, Digest)));
            response.ContentType = "application/json";
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes, token);
        }
    }

    [DllImport("cldapi.dll", ExactSpelling = true)]
    private static extern int CfGetPlaceholderRangeInfo(SafeFileHandle file, int infoClass, long offset,
        long length, [Out] long[] ranges, uint bytes, out uint returned);

    [DllImport("cldapi.dll", ExactSpelling = true)]
    private static extern int CfGetPlaceholderInfo(SafeFileHandle file, int infoClass,
        [Out] byte[] buffer, uint bytes, out uint returned);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
        FileMode mode, uint flags, IntPtr template);

    private static void Check(int hr) => Assert.True(CfApi.Succeeded(hr), $"CFAPI returned 0x{hr:X8}");

    private bool Resident(string path, byte[] identity, long id, long length)
    {
        using var file = CreateFileW(path, 0x40080, FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero, FileMode.Open, 0, IntPtr.Zero);
        var info = new byte[8192];
        Check(CfGetPlaceholderInfo(file, 0, info, (uint)info.Length, out var count));
        if (count < 28 + identity.Length || BitConverter.ToInt32(info, 24) != identity.Length ||
            !identity.AsSpan().SequenceEqual(info.AsSpan(28, identity.Length)) ||
            BitConverter.ToInt64(info, 8) != id || BitConverter.ToInt32(info, 4) != 1 ||
            BitConverter.ToInt32(info, 0) != 0) return false;
        long[] ranges = new long[128];
        Check(CfGetPlaceholderRangeInfo(file, 1, 0, length, ranges, 1024, out var returned));
        return returned == 16 && ranges[0] == 0 && ranges[1] == length;
    }

    private SqliteConnection Connect()
    {
        var connection = new SqliteConnection($"Data Source={Db};Pooling=False");
        connection.Open();
        return connection;
    }

    private void Sql(string sql)
    {
        using var db = Connect();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private long Prepare(Evidence evidence)
    {
        Assert.Contains(evidence.Name, Cases);
        var path = Path.Combine(Root, evidence.Name);
        var state = _cloud.QueryState(path);
        Assert.False(state.IsPlaceholder);
        Assert.NotEqual(0, state.FileId);
        Assert.Equal(0u, state.RawAttributes & 0x180000u);
        using var db = Connect();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT INTO Intent VALUES ($name,$id,$size,$digest,0)";
        cmd.Parameters.AddWithValue("$name", evidence.Name);
        cmd.Parameters.AddWithValue("$id", state.FileId);
        cmd.Parameters.AddWithValue("$size", evidence.Size);
        cmd.Parameters.AddWithValue("$digest", evidence.Hash);
        Assert.Equal(1, cmd.ExecuteNonQuery());
        return state.FileId;
    }

    private bool Apply(string name, bool refuse = false)
    {
        using var db = Connect();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT FileId,Size,Digest,Done FROM Intent WHERE Name=$name";
        cmd.Parameters.AddWithValue("$name", name);
        using var row = cmd.ExecuteReader();
        Assert.True(row.Read());
        var id = row.GetInt64(0);
        var length = row.GetInt64(1);
        var hash = row.GetString(2);
        var done = row.GetBoolean(3);
        row.Close();

        var path = Path.Combine(Root, name);
        var identity = CloudPlaceholderService.BuildFileIdentity(name);
        var state = _cloud.QueryState(path);
        if (!state.Exists || state.FileId != id || state.Partial ||
            (state.IsPlaceholder ? !Resident(path, identity, id, length) :
                done || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))) return false;

        using var input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        bool Matches()
        {
            input.Position = 0;
            return input.Length == length && _cloud.QueryState(path).FileId == id &&
                Convert.ToHexString(SHA256.HashData(input)) == hash;
        }
        if (!Matches()) return false;
        if (!state.IsPlaceholder)
        {
            _conversions++;
            if (!_cloud.ConvertToPlaceholder(path, refuse ? new byte[8192] : identity, true)) return false;
        }
        state = _cloud.QueryState(path);
        if (!state.IsPlaceholder || state.Partial || !state.InSync || (state.RawAttributes & 0x180000u) != 0 ||
            !Resident(path, identity, id, length) || !Matches()) return false;
        var store = new SqliteMetadataStore(Db);
        if (!done)
        {
            var write = File.GetLastWriteTimeUtc(path);
            store.UpsertFile(name, path, name, id, true, false, length, write, true, length, write, "sha256:" + hash);
        }
        var saved = store.GetByRemotePath(name);
        return saved is { IsHydrated: true, InSync: true, IsPlaceholder: true, IsDirectory: false } &&
            saved.FileIdentity == name && saved.LocalPath == path && saved.FileId == id &&
            saved.Size == length && saved.LocalSize == length && saved.Hash == "sha256:" + hash;
    }

    private async Task Interrupt(long id)
    {
        var assembly = typeof(AdoptionContractTests).Assembly.Location;
        using var child = Process.Start(new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            ArgumentList = { "exec", "--runtimeconfig", Path.ChangeExtension(assembly, "runtimeconfig.json"),
                "--depsfile", Path.ChangeExtension(assembly, "deps.json"), typeof(Probe).Assembly.Location }
        })!;
        try
        {
            child.StandardInput.WriteLine(_id.ToString("N"));
            child.StandardInput.WriteLine(id);
            Assert.Equal("converted", await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)));
        }
        finally
        {
            if (!child.HasExited) child.Kill();
            await child.WaitForExitAsync();
        }
    }

    private async Task Exercise(Uri address)
    {
        var store = new SqliteMetadataStore(Db);
        store.Initialize();
        Sql("""
            CREATE TABLE Intent(Name TEXT PRIMARY KEY,FileId INTEGER,Size INTEGER,Digest TEXT,Done INTEGER);
            CREATE TRIGGER receipt AFTER INSERT ON Files BEGIN
              UPDATE Intent SET Done=1 WHERE Name=NEW.RemotePath AND FileId=NEW.FileId
                AND Size=NEW.Size AND 'sha256:'||Digest=NEW.Hash AND Done=0;
              SELECT CASE WHEN changes()!=1 THEN RAISE(ABORT,'intent mismatch') END;
              UPDATE Files SET IsHydrated=1 WHERE Id=NEW.Id;
            END;
            """);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
        var inventory = await client.GetFromJsonAsync<Evidence[]>(new Uri(address, "inventory"));
        Assert.NotNull(inventory);
        Assert.Equal(Cases, inventory.Select(item => item.Name));
        string Local(string name) => Path.Combine(Root, name);
        foreach (var name in Cases) File.WriteAllBytes(Local(name), Probe.Payload);
        void Change(string name)
        {
            var bytes = Probe.Payload;
            bytes[0]++;
            File.WriteAllBytes(Local(name), bytes);
        }
        Change("different");
        var ids = inventory.ToDictionary(e => e.Name, Prepare);
        Change("changed");
        File.WriteAllBytes(Local("short"), Probe.Payload[..100]);
        File.Move(Local("replaced"), Local("original"));
        File.WriteAllBytes(Local("replaced"), Probe.Payload);
        Assert.NotEqual(ids["replaced"], _cloud.QueryState(Local("replaced")).FileId);
        foreach (var name in new[] { "changed", "short", "different", "replaced" })
        {
            var before = File.ReadAllBytes(Local(name));
            Assert.False(Apply(name));
            Assert.Equal(before, File.ReadAllBytes(Local(name)));
            Assert.False(_cloud.QueryState(Local(name)).IsPlaceholder);
        }
        using (File.Open(Local("busy"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            try { Assert.False(Apply("busy")); }
            catch (IOException ex) when ((ex.HResult & 65535) == 32) { }
        }
        Assert.True(_cloud.ConvertToPlaceholder(Local("foreign"), "other"u8.ToArray(), true));
        Assert.False(Apply("foreign"));
        Assert.Equal(0, _conversions);
        Assert.False(Apply("refused", true));
        Assert.False(_cloud.QueryState(Local("refused")).IsPlaceholder);
        Assert.Equal(Probe.Payload, File.ReadAllBytes(Local("refused")));
        Assert.All(Cases, name => Assert.Null(store.GetByRemotePath(name)));

        Assert.True(Apply("first"));
        Assert.True(Apply("second"));
        await Interrupt(ids[Probe.Name]);
        Assert.True(_cloud.QueryState(Local(Probe.Name)).IsPlaceholder);
        Assert.Null(store.GetByRemotePath(Probe.Name));
        Assert.True(Apply(Probe.Name));
        Assert.Equal(3, _conversions);

        Sql("CREATE TRIGGER fault BEFORE INSERT ON Files BEGIN SELECT RAISE(ABORT,'injected'); END;");
        var error = Assert.Throws<SqliteException>(() => Apply("db"));
        Assert.Contains("injected", error.Message);
        Assert.True(_cloud.QueryState(Local("db")).IsPlaceholder);
        Assert.Null(store.GetByRemotePath("db"));
        Sql("DROP TRIGGER fault");
        foreach (var name in new[] { "db", "first", "second", Probe.Name })
        {
            Assert.True(Apply(name));
            Assert.True(Apply(name));
            Assert.Equal(Probe.Payload, File.ReadAllBytes(Local(name)));
        }
        Assert.Equal(4, _conversions);
        Assert.Equal(4, store.GetChildren("").Count);
    }

    [Fact]
    public async Task PreserveBytesAcrossNativeConversionCrashRollbackAndReplay()
    {
        Assert.True(Probe.Hosted);
        Assert.False(Path.Exists(Folder));
        Directory.CreateDirectory(Root);
        var registration = new CF_SYNC_REGISTRATION
        {
            StructSize = (uint)Marshal.SizeOf<CF_SYNC_REGISTRATION>(),
            ProviderName = "Adoption fixture", ProviderVersion = "1.0"
        };
        var policy = new CF_SYNC_POLICIES
        {
            StructSize = (uint)Marshal.SizeOf<CF_SYNC_POLICIES>(),
            Hydration = new() { Primary = (ushort)CF_HYDRATION_POLICY_PRIMARY.CF_HYDRATION_POLICY_FULL },
            Population = new() { Primary = (ushort)CF_POPULATION_POLICY_PRIMARY.CF_POPULATION_POLICY_FULL }
        };
        var fetch = new CF_CALLBACK((i, p) =>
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
            CfApi.CfExecute(ref op, ref args);
        });
        CF_CALLBACK_REGISTRATION[] callbacks =
        [
            new() { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_FETCH_DATA, Callback = Marshal.GetFunctionPointerForDelegate(fetch) },
            new() { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NONE }
        ];
        var rootId = _cloud.QueryState(Root).FileId;
        Assert.NotEqual(0, rootId);
        Check(CfApi.CfRegisterSyncRoot(Root, ref registration, ref policy,
            CF_REGISTER_FLAGS.CF_REGISTER_FLAG_DISABLE_ON_DEMAND_POPULATION_ON_ROOT));
        try
        {
            Check(CfApi.CfConnectSyncRoot(Root, callbacks, IntPtr.Zero, CF_CONNECT_FLAGS.CF_CONNECT_FLAG_NONE, out var key));
            try
            {
                using var listener = new HttpListener();
                var address = new Uri($"http://{IPAddress.Loopback}:{RcloneTestEnvironment.GetFreePort()}/");
                listener.Prefixes.Add(address.ToString());
                listener.Start();
                using var stop = new CancellationTokenSource();
                var server = Serve(listener, stop.Token);
                try { await Exercise(address); }
                finally
                {
                    stop.Cancel();
                    await server;
                }
            }
            finally
            {
                Check(CfApi.CfDisconnectSyncRoot(key));
                GC.KeepAlive(fetch);
            }
            Assert.Equal(1, _metadataRequests);
            Assert.Equal(0, _contentRequests);
            Assert.Equal(0, _fetches);
        }
        finally
        {
            Assert.Equal(rootId, _cloud.QueryState(Root).FileId);
            Check(CfApi.CfUnregisterSyncRoot(Root));
            SqliteMetadataStore.Delete(Db);
            Directory.Delete(Folder, true);
        }
    }
}

using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using OpenCfDrive.Core.Backends;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Interop;
using OpenCfDrive.Core.Migration;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.App;

// Compiled only into the scoped acceptance build. No caller-selected path,
// root, URL, method or credential. Only the requested fixture bytes can cross
// the boundary. The local transport presents a synthetic metadata envelope.
internal static class ScopedRecall
{
    private const string Key = "original";
    private static readonly byte[] Fixture = "fixture-a"u8.ToArray();
    private const int OutsideRoot = unchecked((int)0x80070186); // ERROR_CLOUD_FILE_NOT_UNDER_SYNC_ROOT

    private static void Require(bool condition)
    {
        if (!condition) throw new IOException("Scoped recall stopped.");
    }

    private sealed class Transport(Func<CancellationToken, Task<byte[]>>? provider, CancellationToken stop)
        : NativeKoofrBackend.OfflineHandler
    {
        private int _armed;
        internal int Calls;
        internal void Arm() => Volatile.Write(ref _armed, 1);
        internal void Retire() => Volatile.Write(ref _armed, 0);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            const string mount = "/api/v2/mounts/native";
            const string query = "?path=%2Fsample%2Fcatalog%2Foriginal";
            var uri = request.RequestUri ?? throw new IOException();
            Require(uri.GetLeftPart(UriPartial.Authority) == "https://127.0.0.1" && uri.Fragment == "" &&
                request.Method == HttpMethod.Get && request.Content == null);
            stop.ThrowIfCancellationRequested();
            token.ThrowIfCancellationRequested();
            if (uri.PathAndQuery == "/content" + mount + "/files/get" + query)
            {
                Require(request.Headers.Range?.ToString() == "bytes=0-8" &&
                    Interlocked.Exchange(ref _armed, 0) == 1 && Interlocked.Increment(ref Calls) == 1);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop, token);
                deadline.CancelAfter(TimeSpan.FromSeconds(17));
                // The sealed delegate owns and reaps the child process. Wait for
                // its cleanup even on cancellation before releasing the root.
                var data = provider == null ? Fixture.ToArray() :
                    await provider(deadline.Token).ConfigureAwait(false);
                deadline.Token.ThrowIfCancellationRequested();
                Require(data.AsSpan().SequenceEqual(Fixture));
                var block = new ByteArrayContent(data);
                block.Headers.ContentRange = new(0, 8, Fixture.Length);
                return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = block };
            }
            Require(request.Headers.Range == null);
            object envelope = uri.PathAndQuery switch
            {
                "/api/v2/user" => new { id = "sample" },
                mount => new { id = "native", origin = "hosted", type = "device", owner = new { id = "sample" },
                    online = true, isPrimary = true, isShared = false, permissions = new { READ = true } },
                mount + "/files/info" + query => new { name = Key, path = "/sample/catalog/" + Key, type = "file",
                    modified = 1700000000000L, size = Fixture.Length, hash = Convert.ToHexStringLower(MD5.HashData(Fixture)) },
                _ => throw new IOException()
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(envelope), Encoding.UTF8, "application/json")
            };
        }
    }

    // Failure cleanup can only restore the generated original. No second
    // remote attempt, no success receipt and no request to the live provider.
    private sealed class OriginalCopy : IRangeSource
    {
        public Task<Stream> OpenRangeAsync(string path, long offset, long length, CancellationToken token = default)
        {
            Require(path == Key && offset == 0 && length == Fixture.Length);
            return Task.FromResult<Stream>(new MemoryStream(Fixture, writable: false));
        }
    }

    private static void Unregistered(string path) =>
        Require(CfApi.CfGetSyncRootInfoByPath(path, 0, out _, sizeof(long), out _) == OutsideRoot &&
                !SyncRootRegistrar.IsSyncRoot(path));

    private static int Register(string path, Guid id, Guid provider)
    {
        var identity = Encoding.UTF8.GetBytes($"opencfdrive:{provider:D}:{id:D}");
        var held = GCHandle.Alloc(identity, GCHandleType.Pinned);
        try
        {
            var registration = new CF_SYNC_REGISTRATION
            {
                StructSize = (uint)Marshal.SizeOf<CF_SYNC_REGISTRATION>(),
                ProviderName = $"NativeRecall-{provider:N}", ProviderVersion = "1.0",
                SyncRootIdentity = held.AddrOfPinnedObject(), SyncRootIdentityLength = (uint)identity.Length
            };
            var policies = new CF_SYNC_POLICIES
            {
                StructSize = (uint)Marshal.SizeOf<CF_SYNC_POLICIES>(),
                Hydration = new() { Primary = (ushort)CF_HYDRATION_POLICY_PRIMARY.CF_HYDRATION_POLICY_FULL },
                Population = new() { Primary = (ushort)CF_POPULATION_POLICY_PRIMARY.CF_POPULATION_POLICY_FULL }
            };
            return CfApi.CfRegisterSyncRoot(path, ref registration, ref policies,
                CF_REGISTER_FLAGS.CF_REGISTER_FLAG_DISABLE_ON_DEMAND_POPULATION_ON_ROOT);
        }
        finally { held.Free(); }
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, [Out] uint[] info);

    private static void CheckLeaf(SafeFileHandle file, LocalInventory.Stamp stamp)
    {
        var info = new uint[13]; // BY_HANDLE_FILE_INFORMATION
        Require(GetFileInformationByHandle(file, info) && info[10] == 1 && info[7] == stamp.Volume &&
            (((long)info[2] << 32) | info[1]) == stamp.Created &&
            (((ulong)info[11] << 32) | info[12]) == stamp.Id && info[8] == 0 && info[9] == Fixture.Length);
    }

    private static void CheckContents(string path, LocalInventory.Stamp stamp)
    {
        using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        CheckLeaf(file.SafeFileHandle, stamp);
        var bytes = new byte[Fixture.Length];
        file.ReadExactly(bytes);
        Require(file.ReadByte() == -1 && bytes.AsSpan().SequenceEqual(Fixture));
    }

    internal static async Task<int> RunAsync(Func<CancellationToken, Task<byte[]>>? provider, CancellationToken token)
    {
        var stage = 1;
        var registered = false;
        var restored = false;
        var started = 0;
        var failed = 0;
        var verified = 0;
        try
        {
            using var owner = new EventWaitHandle(false, EventResetMode.ManualReset,
                @"Local\OpenCfDrive-Scoped-Recall", out var first);
            Require(first && CloudFilesCapability.Current.IsSupported);
            var temp = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
            Require(Path.IsPathFullyQualified(temp) && new DriveInfo(Path.GetPathRoot(temp)!)
                is { DriveType: DriveType.Fixed, DriveFormat: "NTFS" });
            using var ancestors = new LocalInventory(temp, null);
            Unregistered(temp);
            stage = 2;
            var work = Directory.CreateTempSubdirectory("ocfd-recall-");
            Require(string.Equals(work.Parent?.FullName, temp, StringComparison.OrdinalIgnoreCase));
            using var locked = new LocalInventory(work.FullName, null);
            Require(!work.EnumerateFileSystemInfos().Any());
            var root = work.CreateSubdirectory("drive").FullName;
            using var keep = LocalInventory.Open(root, true);
            _ = LocalInventory.Inspect(keep, true);
            Unregistered(root);
            using var lease = SqliteMetadataStore.OwnRoot(root);
            var identity = CloudPlaceholderService.RootIdentity(root) ?? throw new IOException();
            var id = Guid.NewGuid();
            var providerId = Guid.NewGuid();
            var cloud = new CloudPlaceholderService();
            var path = Path.Combine(root, Key);
            using (var original = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                original.Write(Fixture);
                original.Flush(true);
            }
            LocalInventory.Stamp stamp;
            using (var handle = LocalInventory.Open(path, false)) stamp = LocalInventory.Inspect(handle, false);
            CheckContents(path, stamp);
            var store = new SqliteMetadataStore(Path.Combine(work.FullName, "recall.db"));
            store.Initialize();
            var transport = new Transport(provider, token);
            using var backend = new NativeKoofrBackend(transport, new Uri("https://127.0.0.1/"),
                NativeKoofrBackend.LabScope, () => new("Basic", "bGFiOmxhYg=="));
            var item = await backend.StatAsync(Key, token).ConfigureAwait(false);
            Require(item.Size == Fixture.Length && stamp.Id != 0 && stamp.Size == item.Size);

            void Owned()
            {
                Require(registered && CloudPlaceholderService.RootIdentity(root) == identity &&
                    SyncRootRegistrar.RegistrationMatches(root, id, providerId) &&
                    Directory.EnumerateFileSystemEntries(root).Single() == path);
                using var handle = LocalInventory.Open(path, false);
                CheckLeaf(handle, stamp);
                var state = cloud.QueryState(path);
                if (state.IsPlaceholder) Require((state.ReparseTag & 0xFFFF0FFF) == 0x9000001A);
                else _ = LocalInventory.Inspect(handle, false);
                Require(state.FileId == unchecked((long)stamp.Id));
            }

            stage = 3;
            token.ThrowIfCancellationRequested();
            Unregistered(root);
            Require(CfApi.Succeeded(Register(root, id, providerId)));
            registered = true;
            try
            {
                stage = 4;
                Owned();
                using var connection = new SyncRootConnection(store, backend,
                    prepareDownload: name => name == Key ? new(Key, null) : null);
                connection.DownloadStarted += local =>
                {
                    if (Interlocked.Increment(ref started) != 1 ||
                        !string.Equals(local, path, StringComparison.OrdinalIgnoreCase)) transport.Retire();
                };
                connection.DownloadFailed += (_, _) => Interlocked.Increment(ref failed);
                Require(connection.Connect(root));
                stage = 5;
                using (var ordinary = LocalInventory.Open(path, false))
                {
                    Require(LocalInventory.Inspect(ordinary, false) == stamp);
                    CheckContents(path, stamp);
                    Require(cloud.ConvertToPlaceholder(path, CloudPlaceholderService.BuildFileIdentity(Key), true));
                }
                Owned();
                Require(cloud.QueryState(path) is { IsPlaceholder: true, Partial: false, InSync: true });
                CheckContents(path, stamp);
                store.UpsertFile(Key, path, Key, unchecked((long)stamp.Id), true, false,
                    Fixture.Length, item.ModifiedTime, true, hash: item.Hash);
                stage = 6;
                Require(transport.Calls == 0 && cloud.Dehydrate(path, Fixture.Length));
                Require(cloud.QueryState(path) is { IsPlaceholder: true, Partial: true, InSync: true });
                store.MarkDehydrated(Key);
                Owned();
                stage = 7;
                token.ThrowIfCancellationRequested();
                transport.Arm();
                await Task.Run(() => CheckContents(path, stamp), token).ConfigureAwait(false);
                transport.Retire();
                stage = 8;
                using var receipt = CancellationTokenSource.CreateLinkedTokenSource(token);
                receipt.CancelAfter(TimeSpan.FromSeconds(5));
                while (store.GetByRemotePath(Key)?.IsHydrated != true)
                    await Task.Delay(20, receipt.Token).ConfigureAwait(false);
                Owned();
                Require(cloud.QueryState(path) is { IsPlaceholder: true, Partial: false, InSync: true });
                CheckContents(path, stamp);
                Require(transport.Calls == 1 && started == 1 && failed == 0 &&
                    connection.ActiveDownloads == 0 && backend.BytesReceived == Fixture.Length);
                verified = Fixture.Length;
            }
            finally
            {
                transport.Retire();
                Owned();
                if (cloud.QueryState(path).Partial)
                {
                    using var local = new SyncRootConnection(store, new OriginalCopy());
                    Require(local.Connect(root));
                    CheckContents(path, stamp);
                    restored = true;
                }
                Owned();
                Require(!cloud.QueryState(path).Partial && store.PendingHold() == null &&
                    store.GetPendingChanges().Count == 0);
                CheckContents(path, stamp);
                Owned();
                Require(CfApi.CfUnregisterSyncRoot(root) == 0);
                Unregistered(root);
                registered = false;
                using var file = LocalInventory.Open(path, false);
                _ = LocalInventory.Inspect(file, false);
                CheckContents(path, stamp);
            }
            Require(!restored);
            stage = 0;
            return 0;
        }
        catch { return stage; }
        finally
        {
            Console.WriteLine($"recall_stage={stage} fetches={started} failed={failed} verified={verified} " +
                $"cleanup_restore={restored} registration_held={registered}");
        }
    }
}

using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Interop;
using OpenCfDrive.Core.Migration;
using OpenCfDrive.Core.Models;

namespace OpenCfDrive.Tests;

public sealed class PreflightCloudContractTests
{
    private const int Length = 4 * 1024 * 1024;
    private static readonly string[] Names = ["online", "partial", "full"];

    private sealed class Inventory : IRemoteInventory
    {
        public Task<InventoryListing> ListAsync(string directory, CancellationToken token) =>
            Task.FromResult(new InventoryListing(Names.Select(name => new CloudItem
            {
                Name = name, Path = name, Size = Length, Hash = "sha256:" + new string('a', 64)
            }).ToArray(), true));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
        FileMode mode, uint flags, IntPtr template);

    [DllImport("cldapi.dll", ExactSpelling = true)]
    private static extern int CfGetPlaceholderRangeInfo(SafeFileHandle file, int infoClass, long offset,
        long length, [Out] long[] ranges, uint bytes, out uint returned);

    private static SafeFileHandle Metadata(string path) =>
        CreateFileW(path, 0x40000 | 0x80, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, FileMode.Open, 0, IntPtr.Zero);

    private static long[] Ranges(string path)
    {
        using var handle = Metadata(path);
        var pairs = new long[128];
        Check(CfGetPlaceholderRangeInfo(handle, 1, 0, Length, pairs, (uint)pairs.Length * 8, out var returned));
        Assert.Equal(0u, returned % 16);
        return pairs[..(int)(returned / 8)];
    }

    private static void Check(int hr) => Assert.True(CfApi.Succeeded(hr), $"CFAPI returned 0x{hr:X8}");

    [Fact]
    public async Task NoFetchOrRangeChangeForOnlinePartialAndFullPlaceholders()
    {
        // A private driver-only root avoids Explorer registration. Only fixture setup
        // uses progressive hydration so that a real partially resident file can exist.
        var root = Directory.CreateTempSubdirectory("inventory-cloud-").FullName;
        var registration = new CF_SYNC_REGISTRATION
        {
            StructSize = (uint)Marshal.SizeOf<CF_SYNC_REGISTRATION>(),
            ProviderName = "Inventory fixture", ProviderVersion = "1.0"
        };
        var policies = new CF_SYNC_POLICIES
        {
            StructSize = (uint)Marshal.SizeOf<CF_SYNC_POLICIES>(),
            Hydration = new() { Primary = (ushort)CF_HYDRATION_POLICY_PRIMARY.CF_HYDRATION_POLICY_PROGRESSIVE },
            Population = new() { Primary = (ushort)CF_POPULATION_POLICY_PRIMARY.CF_POPULATION_POLICY_FULL }
        };
        var requests = 0;
        var callback = new CF_CALLBACK((i, p) =>
        {
            Interlocked.Increment(ref requests);
            var info = Marshal.PtrToStructure<CF_CALLBACK_INFO>(i);
            var fetch = Marshal.PtrToStructure<CF_CALLBACK_PARAMETERS>(p).FetchData;
            var data = Marshal.AllocHGlobal(checked((int)fetch.RequiredLength));
            try
            {
                Marshal.Copy(new byte[fetch.RequiredLength], 0, data, (int)fetch.RequiredLength);
                var op = new CF_OPERATION_INFO
                {
                    StructSize = 48, Type = CF_OPERATION_TYPE.CF_OPERATION_TYPE_TRANSFER_DATA,
                    ConnectionKey = info.ConnectionKey, TransferKey = info.TransferKey
                };
                var args = new CF_OPERATION_PARAMETERS
                {
                    ParamSize = 40,
                    TransferData = new() { Buffer = data, Offset = fetch.RequiredFileOffset, Length = fetch.RequiredLength }
                };
                CfApi.CfExecute(ref op, ref args);
            }
            finally { Marshal.FreeHGlobal(data); }
        });
        CF_CALLBACK_REGISTRATION[] table =
        [
            new() { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_FETCH_DATA, Callback = Marshal.GetFunctionPointerForDelegate(callback) },
            new() { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NONE }
        ];
        Check(CfApi.CfRegisterSyncRoot(root, ref registration, ref policies,
            CF_REGISTER_FLAGS.CF_REGISTER_FLAG_DISABLE_ON_DEMAND_POPULATION_ON_ROOT));
        try
        {
            Check(CfApi.CfConnectSyncRoot(root, table, IntPtr.Zero, CF_CONNECT_FLAGS.CF_CONNECT_FLAG_NONE, out var key));
            try
            {
                var service = new CloudPlaceholderService();
                var files = Names.Select(name => Path.Combine(root, name)).ToArray();
                var items = Names.Select(n => new RcloneItemMetadata(n, n, Length, DateTimeOffset.UtcNow, false)).ToArray();
                Assert.Equal(3, service.CreatePlaceholders(root, items).Created);
                using (var partial = Metadata(files[1]))
                    Check(CfApi.CfHydratePlaceholder(partial.DangerousGetHandle(), 0, 65536, CF_HYDRATE_FLAGS.CF_HYDRATE_FLAG_NONE, IntPtr.Zero));
                Check(service.Hydrate(files[2]));
                Assert.All(files, path => Assert.True(service.QueryState(path).IsPlaceholder));
                var before = files.Select(Ranges).ToArray();
                Assert.Empty(before[0]);
                Assert.InRange(before[1].Where((_, j) => j % 2 == 1).Sum(), 1, Length - 1);
                Assert.Equal(Length, before[2].Where((_, j) => j % 2 == 1).Sum());
                var initial = Volatile.Read(ref requests);
                Assert.True(initial >= 2);
                var report = await MigrationPreflight.ScanAsync(root, new Inventory());
                Assert.Equal(0, report.BytesHashed);
                Assert.Equal(0, report.ReusableBytes);
                // A registered root is itself a reparse point. Do not relax the root
                // gate to reach the files. Exercise the scanner's entry check separately.
                Assert.False(report.LocalComplete);
                Assert.Equal(0, report.LocalFiles);
                Assert.Contains(report.Rows, r => r.Reason == "incomplete-list");
                Assert.All(report.Rows, row => Assert.Equal(Finding.Unknown, row.Finding));
                var entries = new DirectoryInfo(root).EnumerateFiles().Select(f => LocalInventory.ReadEntry("", f)).ToArray();
                Assert.Equal(3, entries.Length);
                Assert.All(entries, item =>
                {
                    Assert.Null(item.Snapshot);
                    Assert.Contains(item.Path, Names);
                    Assert.Equal(Length, item.Size);
                });
                for (var i = 0; i < files.Length; i++) Assert.Equal(before[i], Ranges(files[i]));
                Assert.Equal(initial, Volatile.Read(ref requests));
            }
            finally
            {
                CfApi.CfDisconnectSyncRoot(key);
                GC.KeepAlive(callback);
            }
        }
        finally
        {
            Check(CfApi.CfUnregisterSyncRoot(root));
            Directory.Delete(root, true);
        }
    }
}

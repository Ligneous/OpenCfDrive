using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Interop;
using OpenCfDrive.Core.Migration;
using OpenCfDrive.Core.Models;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Lab;

// Only disposable runners and the separately gated, temporary desktop root.
internal class HostedVerifier(string folderRoot, string database, CloudPlaceholderService cloud,
    IRemoteInventory catalog, AdoptionPlan plan, Action converted, string? interruptionName = null) : IAdoptionTarget
{
    internal static bool Hosted => Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
        Environment.GetEnvironmentVariable("ADOPTION_RUNNER") == "github-hosted";
    [DllImport("cldapi.dll", ExactSpelling = true)]
    internal static extern int CfGetPlaceholderRangeInfo(SafeFileHandle file, int infoClass, long offset,
        long length, [Out] long[] ranges, uint bytes, out uint returned);

    [DllImport("cldapi.dll", ExactSpelling = true)]
    private static extern int CfGetPlaceholderInfo(SafeFileHandle file, int infoClass,
        [Out] byte[] buffer, uint bytes, out uint returned);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
        FileMode mode, uint flags, IntPtr template);

    private static void Check(int hr) { if (!CfApi.Succeeded(hr)) throw new IOException("CFAPI validation failed."); }

    internal static bool Resident(string path, byte[] identity, long id, long length)
    {
        using var file = CreateFileW(path, 0x40080, FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero, FileMode.Open, 0, IntPtr.Zero);
        var info = new byte[8192];
        Check(CfGetPlaceholderInfo(file, 0, info, (uint)info.Length, out var count));
        if (count < 28 + identity.Length || BitConverter.ToInt32(info, 24) != identity.Length ||
            !identity.AsSpan().SequenceEqual(info.AsSpan(28, identity.Length)) ||
            BitConverter.ToInt64(info, 8) != id || BitConverter.ToInt32(info, 4) != 1 ||
            BitConverter.ToInt32(info, 0) != 0) return false;
        if (length == 0) return true;
        long[] ranges = new long[128];
        Check(CfGetPlaceholderRangeInfo(file, 1, 0, length, ranges, 1024, out var returned));
        return returned == 16 && ranges[0] == 0 && ranges[1] == length;
    }
    private sealed class Handles : IDisposable
    {
        private readonly Stack<IDisposable> _all = new();
        public T Hold<T>(T handle) where T : IDisposable { _all.Push(handle); return handle; }
        public void Dispose() { while (_all.TryPop(out var h)) h.Dispose(); }
    }

    public string Scope { get; set; } = "synthetic";
    public IRemoteInventory Inventory => catalog;
    public Func<Task>? Interrupt;
    public Action<string>? AfterHash;
    public long BytesRead;
    public TimeSpan HashTime, ConvertTime;
#if PORTABLE_CFAPI
    internal required Action VerifyTemporaryOwner { get; init; }
#endif

    public async Task<IDisposable> VerifyAsync(AdoptionEntry entry, AdoptionPhase phase, Func<Task> arm, CancellationToken token)
    {
#if PORTABLE_CFAPI
        VerifyTemporaryOwner();
#else
        if (!Hosted) throw new InvalidOperationException();
#endif
        var held = new Handles();
        try
        {
            var root = folderRoot;
            held.Hold(LocalInventory.Open(root, true));
            if (CloudPlaceholderService.RootIdentity(root) != plan.RootId) throw new IOException();
            var path = root;
            var relative = "";
            foreach (var part in entry.Path.Split('/'))
            {
                path = Path.Combine(path, part);
                relative = relative == "" ? part : relative + "/" + part;
                if (!entry.Directory && relative == entry.Path) break;
                var folder = new SqliteMetadataStore(database).FolderEvidence(relative);
                var current = LocalInventory.Inspect(held.Hold(LocalInventory.Open(path, true)), true);
                if (current.Id != folder.Stamp.Id || current.Volume != folder.Stamp.Volume ||
                    current.Created != folder.Stamp.Created) throw new IOException();
            }
            if (entry.Directory)
            {
                // Handoff rechecks the pinned directory identity above. It
                // cannot arm or mutate an already committed plan member.
                if (phase != AdoptionPhase.Committed) await arm();
                return held;
            }

            var metadata = held.Hold(LocalInventory.Open(path, false));
            var state = cloud.QueryState(path);
            var id = unchecked((long)entry.Stamp.Id);
            var identity = CloudPlaceholderService.BuildFileIdentity(entry.Path);
            if (!state.Exists || state.FileId != id || state.Partial ||
                (state.RawAttributes & 0x005C1000u) != 0) throw new IOException();
            if (state.IsPlaceholder)
            {
                if (phase == AdoptionPhase.Planned || !state.InSync ||
                    !Resident(path, identity, id, entry.Stamp.Size)) throw new IOException();
            }
            else if (phase == AdoptionPhase.Committed || LocalInventory.Inspect(metadata, false) != entry.Stamp)
                throw new IOException($"Unexpected local state at {phase}, flags {state.RawState:X}, attributes {state.RawAttributes:X}, tag {state.ReparseTag:X}.");

            var input = held.Hold(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read));
            async Task VerifyBytes()
            {
                if (input.Length != entry.Stamp.Size || File.GetLastWriteTimeUtc(input.SafeFileHandle).ToFileTimeUtc() !=
                    entry.Stamp.WriteTime || cloud.QueryState(path).FileId != id) throw new IOException();
                var timer = Stopwatch.StartNew();
                input.Position = 0;
                var algorithm = entry.Digest.Split(':')[0];
                using HashAlgorithm hash = algorithm switch
                {
                    "md5" => MD5.Create(), "sha1" => SHA1.Create(), "sha256" => SHA256.Create(),
                    _ => throw new IOException()
                };
                var bytes = await hash.ComputeHashAsync(input, token);
                BytesRead += input.Position;
                HashTime += timer.Elapsed;
                if (FileVersions.SameHash(entry.Digest, algorithm + ":" + Convert.ToHexStringLower(bytes)) != true)
                    throw new IOException();
            }
            await VerifyBytes();
            if (!state.IsPlaceholder)
            {
                token.ThrowIfCancellationRequested();
                AfterHash?.Invoke(entry.Path);
                await arm();
                if (entry.Path == interruptionName && Interrupt != null)
                {
                    await Interrupt();
                    throw new IOException("Process interrupted");
                }
                var timer = Stopwatch.StartNew();
                if (!cloud.ConvertToPlaceholder(path, identity, true)) throw new IOException();
                ConvertTime += timer.Elapsed;
                converted();
                var after = cloud.QueryState(path);
                if (!after.IsPlaceholder || !after.InSync || after.Partial || after.FileId != id ||
                    !Resident(path, identity, id, entry.Stamp.Size)) throw new IOException();
                await VerifyBytes();
            }
            return held;
        }
        catch { held.Dispose(); throw; }
    }
}

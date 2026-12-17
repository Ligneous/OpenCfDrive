using System.Security.Cryptography;
using System.Text;
using OpenCfDrive.Core.Backends;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Models;
using OpenCfDrive.Core.Storage;
using Mutation = OpenCfDrive.Core.Backends.Mutation;

namespace OpenCfDrive.App;

// An isolated scratch namespace. No socket, filesystem path or transport
// supplied by the caller. The catalog used for adoption is immutable.
internal sealed class SyntheticWriter : ICloudWriter
{
    private const string FileKey = "draft.txt", Moved = "renamed.txt", Folder = "collection";
    private readonly Dictionary<string, CloudItem> _remote = [];
    private Mutation? _armed;
    internal int Dispatches { get; private set; }
    internal bool LoseReceipt { get; init; }
    internal bool RejectCondition { get; init; }

    private static CloudItem Item(string name, bool directory, long size = 0, string? hash = null) => new()
    {
        Name = name, Path = name, Size = size, Hash = hash, IsDirectory = directory,
        ModifiedTime = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
    };

    // Only this closed sequence can mint a scratch request. No user filenames,
    // external grants or access to the adoption namespace.
    internal async Task ExerciseAsync(SqliteMetadataStore store, ICloudBackend backend,
        IProgress<long>? progress, CancellationToken token)
    {
        if (store.PendingHold() != null || _remote.Count != 0) throw new IOException();
        foreach (var (kind, key, target, payload, activity) in new[]
        {
            (MutationKind.CreateDirectory, Folder, "", "", ActivityKind.RemoteAdd),
            (MutationKind.CreateFile, FileKey, "", "synthetic", ActivityKind.Upload),
            (MutationKind.ReplaceFile, FileKey, "", "revised", ActivityKind.Upload),
            (MutationKind.Move, FileKey, Moved, "", ActivityKind.Rename),
            (MutationKind.DeleteFile, Moved, "", "", ActivityKind.RemoteDelete),
            (MutationKind.RemoveEmptyDirectory, Folder, "", "", ActivityKind.RemoteDelete)
        })
        {
            token.ThrowIfCancellationRequested();
            if (await backend.CheckAsync(token) != ConnectionState.Ready ||
                backend.Identity is not { VerifiedAccount: true, Provider: Provider.KoofrNative } ||
                backend.Identity.ScopeDigest != NativeKoofrBackend.LabScope.Binding) throw new IOException();
            var bytes = Encoding.UTF8.GetBytes(payload);
            var id = Guid.NewGuid().ToString("N");
            var old = _remote.GetValueOrDefault(key);
            var plan = new Mutation(backend.Identity, kind, key, target == "" ? null : target, old,
                bytes.Length, bytes.Length == 0 ? null : Convert.ToHexString(SHA256.HashData(bytes)), id);
            var impact = kind switch
            {
                MutationKind.DeleteFile or MutationKind.RemoveEmptyDirectory => new Impact(1, 0, 0, 0, old!.Size),
                MutationKind.Move => new Impact(0, 0, 1, 0, old!.Size),
                // Account for a scratch write conservatively as a replacement.
                _ => new Impact(0, 1, 0, 0, Math.Max(bytes.Length, old?.Size ?? 0))
            };
            void Record(ActivityState state) => store.RecordActivity(id, "native-scratch", plan.Identity.ScopeDigest,
                activity, state, key, plan.Target, bytes.Length > 0 ? bytes.Length : old?.Size,
                bytes.Length > 0 && state == ActivityState.Succeeded ? bytes.Length : null,
                source: ActivitySource.User, related: SqliteMetadataStore.Evidence(plan));
            Record(ActivityState.Queued);
            var activityPlan = new GuardActivity(id, "native-scratch", plan.Identity.ScopeDigest, activity, key,
                plan.Target, bytes.Length > 0 ? bytes.Length : old?.Size, bytes.Length == 0 ? null : bytes.Length,
                SqliteMetadataStore.Evidence(plan));
            var charge = store.ReserveImpact(GuardDirection.Outgoing, GuardSource.Explicit, impact,
                NativeSampleCount, RiskReason.None, null, DateTimeOffset.UtcNow, operation: activityPlan);
            if (charge.State != GuardState.Executing) { Record(ActivityState.Blocked); throw new IOException(); }
            try
            {
                using var body = bytes.Length == 0 ? null : new MemoryStream(bytes, writable: false);
                if (Interlocked.CompareExchange(ref _armed, plan, null) != null) throw new IOException();
                var result = await ExecuteAsync(plan, body, progress, token);
                var actual = _remote.GetValueOrDefault(plan.Target ?? key);
                if (result.Dispatch != DispatchState.Answered || result.Outcome != Disposition.Confirmed ||
                    result.RequiresReview || actual != result.Actual ||
                    (kind switch
                    {
                        MutationKind.Move => actual?.Hash != old!.Hash || actual?.Size != old.Size || _remote.ContainsKey(key),
                        MutationKind.CreateDirectory => actual?.IsDirectory != true,
                        MutationKind.DeleteFile or MutationKind.RemoveEmptyDirectory => actual != null,
                        _ => actual?.Size != bytes.Length || actual.Hash != Digest(bytes)
                    })) throw new IOException();
            }
            catch
            {
                store.RecordProgress(charge.Id, 0, GuardState.Uncertain, activityPlan);
                throw;
            }
            // Losing the process before settlement leaves a guard hold.
            store.RecordProgress(charge.Id, 1, GuardState.Completed, activityPlan);
        }
    }

    private static int NativeSampleCount => PreflightPreview.NativeSample.Payloads().Length;
    private static string Digest(byte[] data) => "md5:" + Convert.ToHexStringLower(MD5.HashData(data));

    public async Task<MutationReceipt> ExecuteAsync(Mutation plan, Stream? body, IProgress<long>? progress,
        CancellationToken token)
    {
        if (!ReferenceEquals(Interlocked.Exchange(ref _armed, null), plan) || plan == null ||
            plan.Expected != _remote.GetValueOrDefault(plan.Source) || (plan.Target != null && _remote.ContainsKey(plan.Target)))
            return new(DispatchState.NotSent, Disposition.Refused, RemoteFault.Permission, null);
        if (plan.Kind is MutationKind.ReplaceFile or MutationKind.DeleteFile or MutationKind.RemoveEmptyDirectory)
        {
            _ = KoofrConditions.From(plan);
            if (RejectCondition) return new(DispatchState.Answered, Disposition.Refused, RemoteFault.Conflict, null);
        }
        CloudItem? next;
        if (body != null)
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
            var block = new byte[8192];
            long count = 0;
            while (await body.ReadAsync(block.AsMemory(), token) is var read && read != 0)
            {
                if ((count += read) > plan.BodyLength) throw new IOException();
                sha.AppendData(block, 0, read);
                md5.AppendData(block, 0, read);
                progress?.Report(count);
            }
            if (count != plan.BodyLength || Convert.ToHexString(sha.GetHashAndReset()) != plan.BodySha256)
                throw new IOException();
            next = Item(plan.Source, false, count, "md5:" + Convert.ToHexStringLower(md5.GetHashAndReset()));
        }
        else next = plan.Kind switch
        {
            MutationKind.Move => Item(plan.Target!, false, plan.Expected!.Size, plan.Expected.Hash),
            MutationKind.CreateDirectory => Item(plan.Source, true),
            MutationKind.DeleteFile or MutationKind.RemoveEmptyDirectory => null,
            _ => throw new InvalidDataException()
        };
        token.ThrowIfCancellationRequested();
        Dispatches++;
        _remote.Remove(plan.Source);
        if (next != null) _remote.Add(next.Name, next);
        if (LoseReceipt) return new(DispatchState.PossiblySent, Disposition.Unknown, RemoteFault.Timeout, null);
        return new(DispatchState.Answered, Disposition.Confirmed, RemoteFault.None, next);
    }
}

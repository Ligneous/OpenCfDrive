using System.Security.Cryptography;
using System.Text;
using OpenCfDrive.Core.Migration;
using OpenCfDrive.Core.Models;
using OpenCfDrive.Core.Services;

namespace OpenCfDrive.Core.Backends;

// CFAPI only needs a readable window. Existing RC callers keep their original
// path and range behavior. Strict native reads have a stronger contract.
public interface IRangeSource
{
    Task<Stream> OpenRangeAsync(string path, long offset, long length, CancellationToken cancellationToken = default);
}

internal enum Provider { Rclone, KoofrNative }
internal enum ConnectionState { Unchecked, Ready, Unavailable, AccessDenied, EvidenceChanged }
internal enum VersionEvidence { None, ObservedMetadata, DigestAndTime, ImmutableRevision }
internal enum ConditionSupport { Unsupported, RequestOnly, VerifiedAtomic }
internal enum RangeSupport { MaySkipPrefix, ExactPartialResponse }
internal sealed record BackendIdentity(Provider Provider, string ScopeDigest, bool VerifiedAccount);
internal sealed record BackendFeatures(RangeSupport Ranges, VersionEvidence Versions, ConditionSupport Conditions);

internal interface ICloudBackend : IRemoteInventory, IRangeSource
{
    BackendIdentity Identity { get; }
    BackendFeatures Features { get; }
    Task<ConnectionState> CheckAsync(CancellationToken token);
    Task<CloudItem?> StatAsync(string path, CancellationToken token);
}

// A write capability must be explicitly supplied after durable authorization.
// Never translate an exception from one provider into a write on another.
internal enum MutationKind { CreateFile, ReplaceFile, CreateDirectory, Move, DeleteFile, RemoveEmptyDirectory }
internal enum DispatchState { NotSent, PossiblySent, Answered }
internal enum Disposition { Refused, Unknown, Confirmed }
internal enum RemoteFault { None, Permission, Missing, Conflict, Incomplete, Cancelled, Timeout, Unavailable }
internal sealed record Mutation(BackendIdentity Identity, MutationKind Kind, string Source, string? Target,
    CloudItem? Expected, long BodyLength, string? BodySha256, string Permit);
internal sealed record MutationReceipt(DispatchState Dispatch, Disposition Outcome, RemoteFault Fault, CloudItem? Actual)
{
    internal bool RequiresReview => Dispatch == DispatchState.PossiblySent || Outcome == Disposition.Unknown ||
        Fault is RemoteFault.Conflict or RemoteFault.Incomplete;
    internal bool RetryableBeforeAuthorization => !RequiresReview && Dispatch == DispatchState.NotSent &&
        Outcome == Disposition.Refused && Fault is RemoteFault.Timeout or RemoteFault.Unavailable;
}

internal interface ICloudWriter
{
    Task<MutationReceipt> ExecuteAsync(Mutation plan, Stream? body, IProgress<long>? progress, CancellationToken token);
}

// Borrow the engine's clients. Existing guard and recovery code still owns
// RC-specific mutations and connection lifetimes.
internal sealed class RcloneBackend(RcloneRcClient rc, RcloneServeClient content, string remote, ListingOptions options)
    : ICloudBackend
{
    public BackendIdentity Identity { get; } = new(Provider.Rclone, Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes("rclone\0" + remote))), false);
    public BackendFeatures Features { get; } = new(RangeSupport.MaySkipPrefix, VersionEvidence.ObservedMetadata,
        ConditionSupport.Unsupported);
    public async Task<ConnectionState> CheckAsync(CancellationToken token)
    {
        await rc.CheckServerAsync(remote, token).ConfigureAwait(false);
        return ConnectionState.Ready;
    }

    public Task<CloudItem?> StatAsync(string path, CancellationToken token) =>
        rc.StatAsync(remote, path, options, token);

    public async Task<InventoryListing> ListAsync(string directory, CancellationToken token) =>
        new(await rc.ListDirectoryAsync(remote, directory, options, token).ConfigureAwait(false),
            false, ObservationOnly: true);

    public Task<Stream> OpenRangeAsync(string path, long offset, long length, CancellationToken cancellationToken = default) =>
        content.OpenRangeAsync(path, offset, length, cancellationToken);
}

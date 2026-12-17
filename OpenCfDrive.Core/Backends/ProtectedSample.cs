using System.Security.Cryptography;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Migration;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Core.Backends;

// A single closed synthetic object, deliberately without a completeness grant.
// The observation gap is retained in the sealed plan and always blocks handoff.
internal sealed class ProtectedSample : IRemoteInventory
{
    private readonly NativeKoofrBackend backend;

    internal ProtectedSample(NativeKoofrBackend source)
    {
        backend = source;
#if !ADOPTION_FIXTURE
        throw new InvalidOperationException("Protected selection is a synthetic fixture only.");
#endif
    }
    private const string Selected = "original";
    private const int Length = 65536;
    private static readonly string Expected = "md5:" +
        Convert.ToHexStringLower(MD5.HashData(Enumerable.Repeat((byte)'x', Length).ToArray()));
    internal string Scope => "sample-only/" + NativeKoofrBackend.LabScope.Binding;

    public async Task<InventoryListing> ListAsync(string directory, CancellationToken token)
    {
        if (directory != "") throw new InvalidDataException();
        var result = await backend.ProbeAsync("", [Selected], token);
        if (backend.Identity is not { VerifiedAccount: true, Provider: Provider.KoofrNative } ||
            backend.Identity.ScopeDigest != NativeKoofrBackend.LabScope.Binding ||
            result.CheckedPaths.Count != 1 || result.CheckedPaths[0] != Selected ||
            result.Observed is not { Complete: false, ObservationOnly: true, TrustedObservations: true, LimitReached: false })
            throw new InvalidDataException();
        var item = result.Observed.Items.Single(i => i.Path == Selected);
        if (item.IsDirectory || item.Name != Selected || item.Size != Length || item.Hash != Expected ||
            item.ModifiedTime == null) throw new InvalidDataException();
        return result.Observed;
    }

    internal bool Select(PreflightRow row) => row is
    {
        Scope: ScopeEvidence.Observed, Finding: Finding.Unknown, Reason: "path-not-proven",
        Content: ContentEvidence.Match, LocalDirectory: false, RemoteDirectory: false,
        LocalPath: Selected, RemotePath: Selected, LocalBytes: Length, RemoteBytes: Length,
        RemoteModified: not null, LocalStamp.Id: not 0
    } && row.LocalHash == Expected && row.RemoteHash == Expected;

    internal async Task<bool> Recheck(AdoptionEntry entry, CancellationToken token)
    {
        if (entry.Directory || entry.Path != Selected || entry.Stamp.Size != Length ||
            entry.Digest != Expected || entry.Modified == null) return false;
        var list = await ListAsync("", token);
        var current = list.Items.Single(i => i.Path == Selected);
        return current.ModifiedTime == entry.Modified && FileVersions.SameHash(current.Hash, entry.Digest) == true;
    }
}

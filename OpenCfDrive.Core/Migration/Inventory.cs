using OpenCfDrive.Core.Models;

namespace OpenCfDrive.Core.Migration;

/// <summary>Returns immediate children with root-relative paths. Never fetch file contents.
/// Complete requires positive evidence that all pages for the requested scope were read.</summary>
public interface IRemoteInventory
{
    Task<InventoryListing> ListAsync(string directory, CancellationToken cancellationToken);
}

public sealed record InventoryListing(IReadOnlyList<CloudItem> Items, bool Complete,
    bool ObservationOnly = false, bool LimitReached = false, bool TrustedObservations = false);

// A digest describes the observed bytes, never namespace uniqueness or authority to mutate.
public enum ContentEvidence { Unverified, Match, Mismatch }
public enum ScopeEvidence { Incomplete, Observed, Complete }

public enum Finding { Identical, Different, LocalOnly, RemoteOnly, Conflict, Unknown, Directory }

public sealed record PreflightRow(string? LocalPath, string? RemotePath, bool? LocalDirectory,
    bool? RemoteDirectory, long? LocalBytes, long? RemoteBytes, Finding Finding, string Reason,
    string? LocalHash = null, string? RemoteHash = null,
    ContentEvidence Content = ContentEvidence.Unverified, ScopeEvidence Scope = ScopeEvidence.Incomplete)
{
    // In-memory only. Exported reports cannot be replayed as adoption plans.
    internal LocalInventory.Stamp? LocalStamp { get; init; }
    internal DateTimeOffset? RemoteModified { get; init; }
}

public sealed record ScanProgress(string Directory, long Entries, long BytesHashed,
    long LocalFiles, long RemoteFiles, long LocalDirectories, long RemoteDirectories);

/// <summary>A bounded preview. Use the row callback for a complete stream of findings.
/// Totals describe observed entries only. The report never authorizes mutation.</summary>
public sealed class PreflightReport
{
    private readonly List<PreflightRow> _rows = [];
    private readonly Dictionary<Finding, long> _counts = Enum.GetValues<Finding>().ToDictionary(k => k, _ => 0L);
    public IReadOnlyList<PreflightRow> Rows => _rows;
    public IReadOnlyDictionary<Finding, long> Counts => _counts;
    public long Entries { get; private set; }
    public bool PreviewTruncated => Entries > _rows.Count;
    public long LocalFiles { get; internal set; }
    public long RemoteFiles { get; internal set; }
    public long LocalDirectories { get; internal set; }
    public long RemoteDirectories { get; internal set; }
    public long LocalBytes { get; internal set; }
    public long RemoteBytes { get; internal set; }
    public long ReusableBytes { get; private set; }
    public long MatchedBytes { get; private set; }
    public long MatchedFiles { get; private set; }
    public long UncertainLocalBytes => LocalBytes - _resolvedBytes;
    private long _resolvedBytes;
    public long BytesHashed { get; internal set; }
    public bool LocalComplete { get; internal set; } = true;
    public bool RemoteComplete { get; internal set; } = true;
    public bool Cancelled { get; internal set; }
    public long UnscannedDirectories { get; internal set; }
    public long IncompleteScopes { get; internal set; }
    public bool Limited { get; internal set; }
    public bool Partial => Cancelled || Limited || !LocalComplete || !RemoteComplete || UnscannedDirectories != 0;

    internal void Add(PreflightRow row, int limit)
    {
        Entries++;
        _counts[row.Finding]++;
        if (row.Content == ContentEvidence.Match)
        {
            MatchedFiles++;
            MatchedBytes = checked(MatchedBytes + row.LocalBytes!.Value);
        }
        if (row.Finding is Finding.Identical or Finding.Different or Finding.LocalOnly)
            _resolvedBytes = checked(_resolvedBytes + (row.LocalBytes ?? 0));
        if (row.Finding == Finding.Identical)
            ReusableBytes = checked(ReusableBytes + row.LocalBytes!.Value);
        if (_rows.Count < limit)
            _rows.Add(row);
    }
}

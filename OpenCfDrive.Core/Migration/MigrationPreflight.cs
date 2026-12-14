using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenCfDrive.Core.Models;

namespace OpenCfDrive.Core.Migration;

/// <summary>Compare observed metadata and stable local bytes. No synchronization or adoption.</summary>
public static class MigrationPreflight
{
    internal const int DirectoryLimit = 100_000;
    private const int MaxDepth = 128;
    private static readonly char[] Invalid = Path.GetInvalidFileNameChars();
    private sealed record Folder(string Path, LocalInventory.Stamp? Local, bool Remote, int Depth, bool Observe = false);
    private sealed class Group
    {
        public List<LocalInventory.Item> Local { get; } = [];
        public List<CloudItem> Remote { get; } = [];
    }

    internal static bool ValidName(string name)
    {
        if (name.Length is 0 or > 255 || name[^1] is '.' or ' ' || name.IndexOfAny(Invalid) >= 0)
            return false;
        var stem = name.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") &&
            !(stem.Length == 4 && stem[..3] is "COM" or "LPT" && "123456789¹²³".Contains(stem[3]));
    }

    public static Task<PreflightReport> ScanAsync(string localRoot, IRemoteInventory remote,
        Action<PreflightRow>? onRow = null, IProgress<ScanProgress>? progress = null,
        int previewLimit = 1000, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(remote);
        if (previewLimit is < 0 or > DirectoryLimit) throw new ArgumentOutOfRangeException(nameof(previewLimit));
        if (!Path.IsPathFullyQualified(localRoot) || localRoot.Split('/', '\\').Any(n => n is "." or "..") ||
            localRoot.Length < 3 || !char.IsAsciiLetter(localRoot[0]) || localRoot[1] != ':')
            throw new ArgumentException("Expected an absolute local directory.");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(localRoot));
        if (root.Length <= 3 || new DriveInfo(root[..3]).DriveType != DriveType.Fixed ||
            !root[3..].Split(Path.DirectorySeparatorChar).All(ValidName))
            throw new ArgumentException("Expected a directory on a fixed local volume.");
        return Task.Run(() => new Scan(root, remote, onRow, progress, previewLimit, cancellationToken).RunAsync());
    }

    private sealed class Scan(string root, IRemoteInventory source, Action<PreflightRow>? onRow,
        IProgress<ScanProgress>? progress, int previewLimit, CancellationToken token)
    {
        private readonly PreflightReport _report = new();
        private readonly Stack<Folder> _pending = new();
        private long _nextProgress;

        private void Emit(PreflightRow row)
        {
            _report.Add(row, previewLimit);
            onRow?.Invoke(row);
        }

        private void Progress(string directory) =>
            progress?.Report(new(directory, _report.Entries, _report.BytesHashed,
                _report.LocalFiles, _report.RemoteFiles, _report.LocalDirectories, _report.RemoteDirectories));

        public async Task<PreflightReport> RunAsync()
        {
            _pending.Push(new("", null, true, 0));
            try
            {
                while (_pending.TryPop(out var folder))
                {
                    token.ThrowIfCancellationRequested();
                    Progress(folder.Path);
                    await VisitAsync(folder).ConfigureAwait(false);
                }
                token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                _report.Cancelled = true;
                _report.UnscannedDirectories += _pending.Count;
                _report.IncompleteScopes++;
                _report.LocalComplete = _report.RemoteComplete = false;
            }
            Progress("");
            return _report;
        }

        private static bool ReadFailure(Exception ex) => ex is IOException or UnauthorizedAccessException;

        private bool ListingFailure(Exception ex) =>
            ReadFailure(ex) || ex is HttpRequestException or JsonException or InvalidOperationException
                or ArgumentException or OverflowException || ex is OperationCanceledException && !token.IsCancellationRequested;

        // A digest computed against stale metadata is not reusable. Re-list once per
        // directory with definitive findings, never once per file. Keep only this batch.
        private async Task<bool> ConfirmAsync(string path, Dictionary<string, Group> groups, bool observation)
        {
            try
            {
                var listing = await source.ListAsync(path, token).ConfigureAwait(false);
                var valid = observation
                    ? listing.ObservationOnly && listing.TrustedObservations
                    : listing.Complete && !listing.ObservationOnly;
                if (!valid || listing.LimitReached || listing.Items.Count != groups.Values.Sum(g => g.Remote.Count))
                    return false;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in listing.Items)
                {
                    token.ThrowIfCancellationRequested();
                    if (!seen.Add(item.Path) || !groups.TryGetValue(Key(item.Name), out var group) ||
                        group.Remote.Count != 1) return false;
                    var original = group.Remote[0];
                    if (original.Path != item.Path || original.Name != item.Name || original.IsDirectory != item.IsDirectory ||
                        original.Size != item.Size || original.ModifiedTime != item.ModifiedTime ||
                        !string.Equals(original.Hash, item.Hash, StringComparison.OrdinalIgnoreCase))
                        return false;
                }
                return true;
            }
            catch (Exception ex) when (ListingFailure(ex)) { return false; }
        }

        private static string Key(string name) => name.TrimEnd(' ', '.').Normalize(NormalizationForm.FormC);

        private async Task VisitAsync(Folder folder)
        {
            var path = folder.Path;
            var groups = new Dictionary<string, Group>(StringComparer.OrdinalIgnoreCase);
            Group Bucket(string name)
            {
                var key = Key(name);
                if (!groups.TryGetValue(key, out var group)) groups.Add(key, group = new());
                return group;
            }

            LocalInventory? local = null;
            var localComplete = true;
            var remoteComplete = true;
            var overflow = false;
            var observe = folder.Observe;
            var fileEvidence = false;
            var invalidEntries = false;
            try
            {
                if (folder.Depth == 0 || folder.Local.HasValue)
                {
                    try
                    {
                        local = new LocalInventory(Path.Combine(root, path), folder.Local);
                        var count = 0;
                        foreach (var file in local.Children(path, token))
                        {
                            if (++count > DirectoryLimit) { overflow = true; break; }
                            if (count % 512 == 0) Progress(path);
                            Bucket(Path.GetFileName(file.Path)).Local.Add(file);
                            if (file.Directory) _report.LocalDirectories++;
                            else
                            {
                                _report.LocalFiles++;
                                _report.LocalBytes = checked(_report.LocalBytes + (file.Size ?? 0));
                            }
                        }
                    }
                    catch (Exception ex) when (ReadFailure(ex) || ex is ArgumentException)
                    {
                        localComplete = false;
                    }
                }

                if (folder.Remote)
                {
                    try
                    {
                        var listing = await source.ListAsync(path, token).ConfigureAwait(false);
                        overflow |= listing.LimitReached;
                        fileEvidence = listing.ObservationOnly && listing.TrustedObservations;
                        observe |= listing.ObservationOnly;
                        remoteComplete = listing.Complete && !observe;
                        var count = 0;
                        foreach (var item in listing.Items)
                        {
                            token.ThrowIfCancellationRequested();
                            if (++count > DirectoryLimit) { overflow = true; break; }
                            if (count % 512 == 0) Progress(path);
                            if (string.IsNullOrEmpty(item.Name) || item.Path != (path.Length == 0 ? item.Name : path + "/" + item.Name) ||
                                item.Name.IndexOfAny(['/', '\\']) >= 0 || item.Name is "" or "." or "..")
                            {
                                invalidEntries = true;
                                remoteComplete = false;
                                Emit(new(null, item.Path, null, item.IsDirectory, null, null, Finding.Conflict, "invalid-path"));
                                continue;
                            }
                            Bucket(item.Name).Remote.Add(item);
                            if (item.IsDirectory) _report.RemoteDirectories++;
                            else
                            {
                                _report.RemoteFiles++;
                                _report.RemoteBytes = checked(_report.RemoteBytes + Math.Max(0, item.Size));
                            }
                        }
                    }
                    catch (Exception ex) when (ListingFailure(ex))
                    {
                        fileEvidence = false;
                        remoteComplete = false;
                    }
                }

                if (overflow)
                {
                    _report.Limited = true;
                    _report.IncompleteScopes++;
                    _report.UnscannedDirectories++;
                    _report.LocalComplete = _report.RemoteComplete = false;
                    Emit(new(path, path, true, true, null, null, Finding.Unknown, "directory-limit"));
                    return;
                }
                if (local is not null)
                {
                    try { localComplete &= local.Unchanged(); }
                    catch (IOException) { localComplete = false; }
                }
                if (groups.Values.Any(g => g.Remote.Count > 1)) remoteComplete = false;
                // Malformed paths or ambiguous siblings invalidate the observed namespace.
                if (fileEvidence && (groups.Values.Any(g => g.Remote.Count > 1) || invalidEntries))
                    fileEvidence = false;
                if (groups.Values.Any(g => g.Local.Count > 1)) localComplete = false;
                if (!localComplete || !remoteComplete)
                {
                    _report.IncompleteScopes++;
                    _report.LocalComplete &= localComplete;
                    _report.RemoteComplete &= remoteComplete;
                    Emit(new(localComplete ? null : path, remoteComplete ? null : path,
                        localComplete ? null : true, remoteComplete ? null : true, null, null, Finding.Unknown, "incomplete-list"));
                }

                var pending = new List<(LocalInventory.Item? Local, CloudItem? Remote, PreflightRow Row)>(groups.Count);
                foreach (var group in groups.Values)
                {
                    token.ThrowIfCancellationRequested();
                    if ((pending.Count + _report.Entries) % 512 == 0) Progress(path);
                    if (group.Local.Count > 1 || group.Remote.Count > 1)
                    {
                        if (group.Local.Any(x => x.Directory) || group.Remote.Any(x => x.IsDirectory))
                        {
                            _report.UnscannedDirectories++;
                            if (group.Local.Any(x => x.Directory)) _report.LocalComplete = false;
                            if (group.Remote.Any(x => x.IsDirectory)) _report.RemoteComplete = false;
                        }
                        foreach (var item in group.Local) Emit(Row(item, null, Finding.Conflict, "name-collision"));
                        foreach (var item in group.Remote) Emit(Row(null, item, Finding.Conflict, "name-collision"));
                        continue;
                    }
                    var left = group.Local.FirstOrDefault();
                    var right = group.Remote.FirstOrDefault();
                    var row = await CompareAsync(folder, left, right, localComplete, (remoteComplete && !observe) || (fileEvidence && left != null && right != null)).ConfigureAwait(false);
                    pending.Add((left, right, row));
                }

                // Defer absence decisions too. A partial second page or a changed
                // sibling invalidates the directory that supplied this evidence.
                if (localComplete && (remoteComplete || fileEvidence) && folder.Remote &&
                    pending.Any(p => p.Row.LocalHash != null || p.Row.Finding is Finding.LocalOnly or Finding.RemoteOnly or Finding.Directory))
                {
                    var confirmed = await ConfirmAsync(path, groups, fileEvidence).ConfigureAwait(false);
                    remoteComplete &= confirmed;
                    fileEvidence &= confirmed;
                    try { localComplete &= local?.Unchanged() ?? true; }
                    catch (IOException) { localComplete = false; }
                    if (!observe && (!localComplete || !remoteComplete)) _report.IncompleteScopes++;
                    _report.LocalComplete &= localComplete;
                    _report.RemoteComplete &= remoteComplete;
                }
                foreach (var (left, right, candidate) in pending)
                {
                    token.ThrowIfCancellationRequested();
                    var row = candidate;
                    if (row.Finding is not (Finding.Unknown or Finding.Conflict))
                    {
                        if (!localComplete || (!remoteComplete && !fileEvidence))
                            row = row with { Finding = Finding.Unknown, Reason = "changed-or-incomplete-list", Content = ContentEvidence.Unverified };
                        else if (left != null && !LocalInventory.Current(root, left))
                        {
                            _report.LocalComplete = false;
                            row = row with { Finding = Finding.Unknown, Reason = "changed-or-unreadable", Content = ContentEvidence.Unverified };
                        }
                    }
                    if (observe && row.Finding is not (Finding.Unknown or Finding.Conflict))
                        row = row with { Finding = Finding.Unknown, Reason = row.Content == ContentEvidence.Unverified
                            ? "changed-or-incomplete-list" : "path-not-proven" };
                    row = row with { LocalStamp = left?.Snapshot, RemoteModified = right?.ModifiedTime,
                        Scope = !localComplete ? ScopeEvidence.Incomplete :
                        observe ? ScopeEvidence.Observed : remoteComplete ? ScopeEvidence.Complete : ScopeEvidence.Incomplete };
                    if (left?.Directory != true && right?.IsDirectory != true)
                    {
                        Emit(row);
                        continue;
                    }
                    var blocked = row.Finding == Finding.Conflict || row.Finding == Finding.Unknown &&
                        !(observe && localComplete && row.Reason is "incomplete-parent" or "changed-or-incomplete-list");
                    if (blocked || folder.Depth >= MaxDepth || _pending.Count >= DirectoryLimit)
                    {
                        if (left?.Directory == true) _report.LocalComplete = false;
                        if (right?.IsDirectory == true) _report.RemoteComplete = false;
                        _report.UnscannedDirectories++;
                        _report.Limited |= !blocked;
                        Emit(blocked ? row : row with { Finding = Finding.Unknown, Reason = "traversal-limit" });
                        continue;
                    }
                    Emit(row);
                    _pending.Push(new(left?.Path ?? right!.Path, left?.Snapshot, right != null, folder.Depth + 1, observe));
                }
            }
            finally { local?.Dispose(); }
        }

        private static PreflightRow Row(LocalInventory.Item? local, CloudItem? remote, Finding finding, string reason) =>
            new(local?.Path, remote?.Path, local?.Directory, remote?.IsDirectory, local?.Size,
                remote is { IsDirectory: false, Size: >= 0 } ? remote.Size : null, finding, reason);

        private async Task<PreflightRow> CompareAsync(Folder folder, LocalInventory.Item? local, CloudItem? remote,
            bool localComplete, bool remoteComplete)
        {
            PreflightRow Result(Finding finding, string reason) => Row(local, remote, finding, reason);
            var path = local?.Path ?? remote!.Path;
            if (!ValidName(Path.GetFileName(path)) || path.Length + root.Length + 1 >= 32767)
                return Result(Finding.Conflict, "windows-path");
            if (local != null && remote != null)
            {
                if (local.Path != remote.Path) return Result(Finding.Conflict, "spelling-or-normalization");
                if (local.Directory != remote.IsDirectory) return Result(Finding.Conflict, "file-vs-directory");
            }
            if (local is { Snapshot: null }) return Result(Finding.Unknown, "unsafe-or-inaccessible");
            if (localComplete && local is { Directory: true } && remote?.IsDirectory == true)
                return Result(Finding.Directory, "paired-directory");
            if (remote is { IsDirectory: false, Size: < 0 }) return Result(Finding.Unknown, "missing-size");
            if (!localComplete || !remoteComplete)
                return Result(Finding.Unknown, "incomplete-parent");
            if (local == null) return Result(Finding.RemoteOnly, "local-absence");
            if (remote == null) return Result(Finding.LocalOnly, "remote-absence");

            var parts = remote.Hash?.Split(':', 2);
            if (parts is not [var type, var hex]) return Result(Finding.Unknown, "missing-hash");
            var algorithm = type.ToLowerInvariant();
            var length = algorithm switch { "md5" => 32, "sha1" => 40, "sha256" => 64, _ => 0 };
            if (length == 0 || hex.Length != length || !hex.All(char.IsAsciiHexDigit))
                return Result(Finding.Unknown, "invalid-or-unsupported-hash");

            string digest;
            try
            {
                digest = await LocalInventory.HashAsync(root, local, algorithm, bytes =>
                {
                    _report.BytesHashed += bytes;
                    if (_report.BytesHashed >= _nextProgress)
                    {
                        _nextProgress = _report.BytesHashed + 1024 * 1024;
                        Progress(folder.Path);
                    }
                }, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ReadFailure(ex) || ex is CryptographicException)
            {
                return Result(Finding.Unknown, "changed-or-unreadable");
            }
            var row = !digest.Equals(remote.Hash, StringComparison.OrdinalIgnoreCase)
                ? Result(Finding.Different, "hash-mismatch")
                : local.Size != remote.Size
                    ? Result(Finding.Unknown, "inconsistent-size")
                    : Result(Finding.Identical, "matching-hash");
            return row with
            {
                LocalHash = digest, RemoteHash = remote.Hash,
                Content = row.Finding switch
                {
                    Finding.Identical => ContentEvidence.Match,
                    Finding.Different => ContentEvidence.Mismatch,
                    _ => ContentEvidence.Unverified
                }
            };
        }
    }
}

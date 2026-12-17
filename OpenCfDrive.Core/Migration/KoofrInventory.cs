using System.Security.Cryptography;
using System.Text.Json;
using OpenCfDrive.Core.Models;
using OpenCfDrive.Core.Services;

namespace OpenCfDrive.Core.Migration;

// Independently provisioned, non-secret identity. Bind the exact prefix, including
// case and code points. A digest is a journal key, never a bearer credential.
internal sealed record KoofrScope(string Account, string Mount, string Root, string Backend)
{
    internal string Binding => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this)));
}

internal sealed record KoofrIdentity(KoofrScope Scope, string Owner, string Type, string Origin,
    bool Primary, bool Shared, bool Online, bool Read);
internal sealed record NativeMember(string? Parent, string Name, bool Directory, long? Size,
    string? Md5, long? ModifiedMs, string? ObjectHint = null, string? VersionHint = null);
internal sealed record NativeListing(KoofrIdentity Identity, string Parent, IReadOnlyList<NativeMember> Members,
    bool ResponseFinished);
internal sealed record MappedListing(string Binding, string Directory, IReadOnlyList<CloudItem> Items)
{
    // The caller must authenticate the mapping and provide root-relative RC output.
    internal static MappedListing Decode(string binding, string directory, ReadOnlyMemory<byte> json)
    {
        if (json.Length is 0 or > 32 * 1024 * 1024) throw new InvalidDataException();
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
        return new(binding, directory, RcloneRcClient.ParseListing(doc.RootElement, directory, false, new("md5")));
    }
}

// Relative route only. An independent broker must verify the wire target
// against its own scope before using any future live implementation.
internal sealed record InfoQuery(string RelativePath, string RequestTarget);

internal enum PathBasis { Returned, BoundRequestAndParent }
internal sealed record ObjectProbe(InventoryListing Observed, IReadOnlyList<string> CheckedPaths,
    IReadOnlyDictionary<string, PathBasis> PathEvidence, IReadOnlyDictionary<string, NativeMember> Returned);

internal enum ObjectSource { Projection, IndependentInfo }
internal sealed record KoofrObject(KoofrIdentity Identity, ObjectSource Source, NativeMember Member,
    InfoQuery? BoundRequest = null);

// No HTTP client, credential, content method or mutation capability. Implementations
// supply direct metadata. Only compatibility mode requires a separate RC view.
internal interface INativeMetadata
{
    Task<NativeListing> NativeAsync(string directory, CancellationToken token);
    Task<KoofrObject> InfoAsync(InfoQuery query, CancellationToken token);
}

internal interface IKoofrMetadata : INativeMetadata
{
    Task<MappedListing> MappingAsync(string directory, CancellationToken token);
}

internal sealed class KoofrInventory : IRemoteInventory
{
    private readonly INativeMetadata _source;
    private readonly KoofrScope _scope;
    internal string Binding { get; }

    internal KoofrInventory(KoofrScope expected, INativeMetadata source)
    {
        if (expected.Backend != (source is IKoofrMetadata ? "koofr" : "koofr-native") || !Id(expected.Account) || !Id(expected.Mount) ||
            string.IsNullOrEmpty(expected.Root) || !expected.Root.StartsWith('/') || !ValidRelative(expected.Root[1..])) throw Refused();
        _source = source;
        _scope = expected;
        Binding = expected.Binding;
    }

    private static bool Id(string value) => value is { Length: > 0 and <= 128 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    private static bool ValidRelative(string path) => path.Length is > 0 and < 32767 &&
        path.Split('/').All(MigrationPreflight.ValidName);

    private static IOException Refused() => new("Unverified Koofr metadata or scope.");

    private void Check(KoofrIdentity identity)
    {
        if (identity.Scope != _scope || identity.Owner != _scope.Account ||
            identity is not { Type: "device", Origin: "hosted", Primary: true, Shared: false, Online: true, Read: true })
            throw Refused();
    }

    // A complete HTTP response and agreement between two views are not proof
    // that the server returned every member. Never return Complete here.
    public async Task<InventoryListing> ListAsync(string directory, CancellationToken token)
    {
        var rows = await ReadAsync(directory, token).ConfigureAwait(false);
        return new(rows.Values.Select(r => r.Mapped).ToArray(), false,
            ObservationOnly: true, TrustedObservations: true);
    }

    private sealed record Pair(NativeMember Native, CloudItem Mapped);

    private async Task<Dictionary<string, Pair>> ReadAsync(string directory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (directory != "" && !ValidRelative(directory)) throw Refused();
        var parent = directory == "" ? _scope.Root : _scope.Root + "/" + directory;
        var native = await _source.NativeAsync(directory, token).ConfigureAwait(false);
        Check(native.Identity);
        if (!native.ResponseFinished || native.Parent != parent ||
            native.Members.Count > MigrationPreflight.DirectoryLimit) throw Refused();
        var mapped = _source is IKoofrMetadata compatibility
            ? await compatibility.MappingAsync(directory, token).ConfigureAwait(false)
            : new MappedListing(Binding, directory, native.Members.Select(n => ToItem(directory, n)).ToArray());
        if (mapped.Binding != Binding || mapped.Directory != directory ||
            mapped.Items.Count != native.Members.Count) throw Refused();

        var lookup = new Dictionary<string, CloudItem>(StringComparer.Ordinal);
        foreach (var m in mapped.Items)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(m.Name) || !lookup.TryAdd(m.Name, m)) throw Refused();
        }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, Pair>(StringComparer.Ordinal);
        foreach (var n in native.Members)
        {
            token.ThrowIfCancellationRequested();
            if (n.Parent != parent || string.IsNullOrEmpty(n.Name) || !MigrationPreflight.ValidName(n.Name) || !seen.Add(n.Name.Normalize()) ||
                !lookup.Remove(n.Name, out var m) || m.IsDirectory != n.Directory ||
                m.Path != (directory == "" ? n.Name : directory + "/" + n.Name)) throw Refused();
            if (n.Directory && n.ModifiedMs.HasValue &&
                (n.ModifiedMs is not (> 0 and <= 253402300799999) ||
                 m.ModifiedTime != DateTimeOffset.FromUnixTimeMilliseconds(n.ModifiedMs.Value))) throw Refused();
            if (!n.Directory)
            {
                if (n.Size is not >= 0 || n.Size != m.Size || n.Md5 is not { Length: 32 } ||
                    !n.Md5.All(char.IsAsciiHexDigit) || n.ModifiedMs is not (> 0 and <= 253402300799999) ||
                    m.ModifiedTime != DateTimeOffset.FromUnixTimeMilliseconds(n.ModifiedMs.Value) ||
                    !string.Equals(m.Hash, "md5:" + n.Md5, StringComparison.OrdinalIgnoreCase)) throw Refused();
            }
            result.Add(m.Path, new(n, m));
        }
        token.ThrowIfCancellationRequested();
        return result;
    }

    internal static CloudItem ToItem(string directory, NativeMember member)
    {
        if (!MigrationPreflight.ValidName(member.Name) ||
            member.ModifiedMs is not (> 0 and <= 253402300799999) ||
            !member.Directory && (member.Size is not >= 0 || member.Md5 is not { Length: 32 } ||
                !member.Md5.All(char.IsAsciiHexDigit))) throw Refused();
        return new CloudItem
        {
            Name = member.Name, Path = directory.Length == 0 ? member.Name : directory + "/" + member.Name,
            Size = member.Directory ? 0 : member.Size!.Value, IsDirectory = member.Directory,
            ModifiedTime = DateTimeOffset.FromUnixTimeMilliseconds(member.ModifiedMs.Value),
            Hash = member.Directory ? null : "md5:" + member.Md5!.ToLowerInvariant()
        };
    }

    internal static string? Hint(JsonElement obj, string key)
    {
        if (!obj.TryGetProperty(key, out var hint)) return null;
        return hint.ValueKind switch
        {
            JsonValueKind.String when hint.GetString() is { Length: > 0 and <= 256 } => hint.GetRawText(),
            JsonValueKind.Number when hint.TryGetUInt64(out _) => hint.GetRawText(),
            _ => throw Refused()
        };
    }

    internal static bool Aliased(JsonProperty field) =>
        field.Name.ToLowerInvariant() is "path" or "id" or "version" && field.Name != field.Name.ToLowerInvariant();

    internal static NativeMember ParseInfo(ReadOnlyMemory<byte> payload, bool allowAbsentPath = false)
    {
        if (payload.Length is 0 or > 16384) throw Refused();
        using var doc = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 8 });
        var obj = doc.RootElement;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (obj.ValueKind != JsonValueKind.Object || obj.EnumerateObject().Any(p => !names.Add(p.Name) || Aliased(p)))
            throw Refused();
        string Text(string key) => obj.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String
            ? field.GetString()! : throw Refused();
        long Number(string key) => obj.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.Number &&
            field.TryGetInt64(out var value) ? value : throw Refused();
        var path = allowAbsentPath && !obj.TryGetProperty("path", out _) ? null : Text("path");
        var name = Text("name");
        if (Text("type") != "file" || !MigrationPreflight.ValidName(name) ||
            path != null && (!path.StartsWith('/') || !ValidRelative(path[1..]) || !path.EndsWith("/" + name, StringComparison.Ordinal)))
            throw Refused();
        return new(path == null ? null : path[..path.LastIndexOf('/')], name, false, Number("size"), Text("hash"),
            Number("modified"), Hint(obj, "id"), Hint(obj, "version"));
    }

    // Bounded probes only. Bracket independent info requests with parent
    // membership checks. A successful probe still cannot authorize absence.
    internal async Task<ObjectProbe> ProbeAsync(string directory, IReadOnlyList<string> paths,
        CancellationToken token, bool allowBoundObservation = false)
    {
        if (paths.Count is < 1 or > 128) throw Refused();
        var selected = paths.Take(129).ToArray();
        if (selected.Length != paths.Count || selected.Length is < 1 or > 128) throw Refused();
        var before = await ReadAsync(directory, token).ConfigureAwait(false);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var evidence = new Dictionary<string, PathBasis>(StringComparer.Ordinal);
        var returned = new Dictionary<string, NativeMember>(StringComparer.Ordinal);
        foreach (var path in selected)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(path) || !seen.Add(path) || !before.TryGetValue(path, out var entry) || entry.Native.Directory) throw Refused();
            var absolute = _scope.Root + "/" + path;
            if (absolute.Contains('%')) throw Refused();
            var target = "/api/v2/mounts/" + _scope.Mount + "/files/info?path=" +
                Uri.EscapeDataString(absolute).Replace("%20", "+", StringComparison.Ordinal);
            var query = new InfoQuery(path, target);
            var info = await _source.InfoAsync(query, token).ConfigureAwait(false);
            Check(info.Identity);
            var actual = info.Member;
            var expected = entry.Native;
            if (info.Source != ObjectSource.IndependentInfo || info.BoundRequest != null && info.BoundRequest != query ||
                actual.Name != expected.Name || actual.Directory || actual.Size != expected.Size ||
                actual.Md5 != expected.Md5 || actual.ModifiedMs != expected.ModifiedMs ||
                actual.ObjectHint != null && expected.ObjectHint != null && actual.ObjectHint != expected.ObjectHint ||
                actual.VersionHint != null && expected.VersionHint != null && actual.VersionHint != expected.VersionHint)
                throw Refused();
            if (actual.Parent == null)
            {
                // Missing is distinct from null on the wire. This branch is
                // observation-only and never constructs an independent path.
                if (!allowBoundObservation || info.BoundRequest != query || _source is IKoofrMetadata) throw Refused();
                evidence.Add(path, PathBasis.BoundRequestAndParent);
            }
            else if (actual.Parent == expected.Parent) evidence.Add(path, PathBasis.Returned);
            else throw Refused();
            returned.Add(path, actual);
        }
        var after = await ReadAsync(directory, token).ConfigureAwait(false);
        if (before.Count != after.Count || before.Any(p => !after.TryGetValue(p.Key, out var row) ||
            row.Native != p.Value.Native)) throw Refused();
        return new(new(after.Values.Select(r => r.Mapped).ToArray(), false,
            ObservationOnly: true, TrustedObservations: true), Array.AsReadOnly(selected), evidence.AsReadOnly(), returned.AsReadOnly());
    }
}

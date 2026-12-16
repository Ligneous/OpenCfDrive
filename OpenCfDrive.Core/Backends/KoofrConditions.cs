using System.Globalization;
using OpenCfDrive.Core.Migration;

namespace OpenCfDrive.Core.Backends;

// Version predicates only. No sender, bearer capability, fallback or claim of
// server atomicity. A future broker must derive these from its own evidence.
internal static class KoofrConditions
{
    internal static IReadOnlyDictionary<string, string> From(Mutation request)
    {
        if (request.Identity is not { Provider: Provider.KoofrNative, VerifiedAccount: true } ||
            request.Identity.ScopeDigest != NativeKoofrBackend.LabScope.Binding ||
            request.Expected is not { } old || !MigrationPreflight.ValidName(old.Name) ||
            old.Path != request.Source || old.Path != old.Name || request.Target != null ||
            request.BodyLength < 0 || request.BodyLength > 256L << 20)
            throw new InvalidDataException();

        if (request.Kind == MutationKind.RemoveEmptyDirectory && old.IsDirectory &&
            old.Size == 0 && request.BodyLength == 0 && request.BodySha256 == null)
            return new Dictionary<string, string> { ["removeIfEmpty"] = "" };

        if (old.IsDirectory || old.Size < 0 || old.Size > 256L << 20 ||
            old.ModifiedTime is not { } time || time.ToUnixTimeMilliseconds() <= 0 ||
            time.Ticks % TimeSpan.TicksPerMillisecond != 0 ||
            old.Hash is not { Length: 36 } digest || !digest.StartsWith("md5:", StringComparison.Ordinal) ||
            !digest[4..].All(char.IsAsciiHexDigit)) throw new InvalidDataException();

        var prefix = request.Kind switch
        {
            MutationKind.ReplaceFile when request.BodySha256 is { Length: 64 } body &&
                body.All(char.IsAsciiHexDigit) => "overwrite",
            MutationKind.DeleteFile when request.BodyLength == 0 && request.BodySha256 == null => "remove",
            _ => throw new InvalidDataException()
        };
        var result = new Dictionary<string, string>
        {
            [prefix + "IfHash"] = digest[4..].ToLowerInvariant(),
            [prefix + "IfSize"] = old.Size.ToString(CultureInfo.InvariantCulture),
            [prefix + "IfModified"] = time.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)
        };
        if (request.Kind == MutationKind.ReplaceFile) result.Add("autorename", "false");
        return result;
    }
}

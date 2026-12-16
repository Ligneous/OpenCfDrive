using System.Security.Cryptography;
using OpenCfDrive.Core.Backends;
using OpenCfDrive.Core.Models;

namespace OpenCfDrive.Tests;

// Model consumption of a post-reservation ticket. The actual independent
// signature and ledger boundary is tested in the Go broker. No live sender.
public sealed class NativeMutationTests
{
    private static readonly BackendIdentity Lab = new(Provider.KoofrNative, NativeKoofrBackend.LabScope.Binding, true);
    private static readonly byte[] Payload = new byte[131073];
    private static CloudItem FileVersion(string name, byte[] data) => new()
    {
        Name = name, Path = name, ModifiedTime = DateTimeOffset.FromUnixTimeMilliseconds(1700000000123),
        Size = data.Length, Hash = "md5:" + Convert.ToHexStringLower(MD5.HashData(data))
    };
    private static readonly CloudItem Old = FileVersion("original", "old"u8.ToArray());
    private static Mutation Ticket(MutationKind kind) => kind switch
    {
        MutationKind.CreateDirectory => new(Lab, kind, "folder", null, null, 0, null, "sample"),
        MutationKind.RemoveEmptyDirectory => new(Lab, kind, "folder", null,
            new() { Path = "folder", Name = "folder", IsDirectory = true }, 0, null, "sample"),
        MutationKind.Move => new(Lab, kind, "original", "destination", Old, 0, null, "sample"),
        MutationKind.DeleteFile => new(Lab, kind, "original", null, Old, 0, null, "sample"),
        _ => new(Lab, kind, kind == MutationKind.CreateFile ? "new" : "original", null,
            kind == MutationKind.ReplaceFile ? Old : null, Payload.Length,
            Convert.ToHexString(SHA256.HashData(Payload)), "sample")
    };

    private sealed class Fixture(Mutation grant, string fault) : ICloudWriter
    {
        private int _claimed;
        public int Sends;
        public async Task<MutationReceipt> ExecuteAsync(Mutation plan, Stream? body, IProgress<long>? progress, CancellationToken token)
        {
            static MutationReceipt Refuse(RemoteFault reason) => new(DispatchState.NotSent, Disposition.Refused, reason, null);
            if (plan != grant || plan.Identity != Lab || Interlocked.Exchange(ref _claimed, 1) != 0)
                return Refuse(RemoteFault.Permission);
            if (token.IsCancellationRequested) return Refuse(RemoteFault.Cancelled);
            if (plan.Kind is MutationKind.ReplaceFile or MutationKind.CreateFile)
            {
                if (body == null) return Refuse(RemoteFault.Incomplete);
                using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[65536];
                long total = 0;
                while (true)
                {
                    var n = await body.ReadAsync(buffer, token);
                    if (n == 0) break;
                    total += n;
                    if (total > grant.BodyLength) return Refuse(RemoteFault.Incomplete);
                    digest.AppendData(buffer, 0, n);
                    progress?.Report(total);
                    if (token.IsCancellationRequested) return Refuse(RemoteFault.Cancelled);
                }
                if (total != plan.BodyLength || Convert.ToHexString(digest.GetHashAndReset()) != grant.BodySha256)
                    return Refuse(RemoteFault.Incomplete);
            }
            else if (body != null) return Refuse(RemoteFault.Incomplete);

            if (plan.Kind is MutationKind.ReplaceFile or MutationKind.DeleteFile or MutationKind.RemoveEmptyDirectory)
                _ = KoofrConditions.From(plan);
            // Simulate one conditional dispatch and an independent postflight.
            if (token.IsCancellationRequested) return Refuse(RemoteFault.Cancelled);
            Interlocked.Increment(ref Sends);
            if (fault == "lost") return new(DispatchState.PossiblySent, Disposition.Unknown, RemoteFault.Timeout, null);
            if (fault == "changed") return new(DispatchState.Answered, Disposition.Refused, RemoteFault.Conflict, null);
            var current = plan.Kind switch
            {
                MutationKind.CreateDirectory => new CloudItem { Path = "folder", Name = "folder", IsDirectory = true },
                MutationKind.DeleteFile or MutationKind.RemoveEmptyDirectory => null,
                MutationKind.Move => FileVersion("destination", "old"u8.ToArray()),
                _ => FileVersion(fault == "renamed" ? "alternate" : plan.Source, Payload)
            };
            if (current != null && current.Path != (plan.Target ?? plan.Source))
                return new(DispatchState.Answered, Disposition.Unknown, RemoteFault.Conflict, current);
            return new(DispatchState.Answered, Disposition.Confirmed, RemoteFault.None, current);
        }
    }

    private sealed class Observe(Action<long> tick) : IProgress<long>
    {
        public void Report(long value) => tick(value);
    }

    [Fact]
    public async Task OneDispatchAndNoFallbackForEveryModeledOperation()
    {
        foreach (var kind in Enum.GetValues<MutationKind>())
        foreach (var fault in new[] { "", "lost", "changed", "renamed" })
        {
            var grant = Ticket(kind);
            if (fault == "renamed" && grant.BodyLength == 0) continue;
            var fixture = new Fixture(grant, fault);
            long sent = 0;
            var progress = new Observe(n => { Assert.True(n > sent && n - sent <= 65536); sent = n; });
            using var stream = grant.BodyLength == 0 ? null : new MemoryStream(Payload, writable: false);
            var result = await fixture.ExecuteAsync(grant, stream, progress, default);
            Assert.Equal(grant.BodyLength, sent);
            Assert.Equal(fault != "", result.RequiresReview);
            Assert.False(result.RetryableBeforeAuthorization);
            Assert.Equal(fault switch
            {
                "" => Disposition.Confirmed, "changed" => Disposition.Refused, _ => Disposition.Unknown
            }, result.Outcome);
            Assert.Equal(DispatchState.NotSent, (await fixture.ExecuteAsync(grant, stream, null, default)).Dispatch);
            Assert.Equal(1, fixture.Sends);
        }
    }

    [Fact]
    public void RequireBothTheOldVersionAndTheCorrectOperation()
    {
        foreach (var kind in new[] { MutationKind.DeleteFile, MutationKind.ReplaceFile })
        {
            var grant = Ticket(kind);
            var prefix = kind == MutationKind.DeleteFile ? "remove" : "overwrite";
            var fields = KoofrConditions.From(grant);
            Assert.Equal(Old.Hash![4..], fields[prefix + "IfHash"]);
            Assert.Equal("3", fields[prefix + "IfSize"]);
            Assert.Equal("1700000000123", fields[prefix + "IfModified"]);
            Assert.Equal(kind == MutationKind.DeleteFile ? 3 : 4, fields.Count);
            if (kind == MutationKind.ReplaceFile) Assert.Equal("false", fields["autorename"]);
            Assert.Throws<InvalidDataException>(() => KoofrConditions.From(grant with { Expected = null }));
            Assert.Throws<InvalidDataException>(() => KoofrConditions.From(grant with { Source = "other" }));
            Assert.Throws<InvalidDataException>(() => KoofrConditions.From(grant with { Target = "alternate" }));
            Assert.Throws<InvalidDataException>(() => KoofrConditions.From(grant with { Identity = Lab with { VerifiedAccount = false } }));
        }
        Assert.Equal("removeIfEmpty", Assert.Single(KoofrConditions.From(Ticket(MutationKind.RemoveEmptyDirectory))).Key);
        Assert.Throws<InvalidDataException>(() => KoofrConditions.From(Ticket(MutationKind.Move)));
    }

    [Fact]
    public async Task NoSendOnScopeMismatchCancellationOrChangedBody()
    {
        var grant = Ticket(MutationKind.ReplaceFile);
        var fixture = new Fixture(grant, "");
        using var stream = new MemoryStream(Payload, writable: false);
        var wrong = grant with { Identity = Lab with { Provider = Provider.Rclone } };
        Assert.Equal(DispatchState.NotSent, (await fixture.ExecuteAsync(wrong, stream, null, default)).Dispatch);
        using var stop = new CancellationTokenSource();
        var result = await fixture.ExecuteAsync(grant, stream, new Observe(_ => stop.Cancel()), stop.Token);
        Assert.Equal(RemoteFault.Cancelled, result.Fault);
        Assert.Equal(0, fixture.Sends);
        var tampered = new Fixture(grant, "");
        using var replacement = new MemoryStream(Payload.ToArray());
        replacement.WriteByte(1);
        replacement.Position = 0;
        Assert.Equal(RemoteFault.Incomplete, (await tampered.ExecuteAsync(grant, replacement, null, default)).Fault);
        Assert.Equal(0, tampered.Sends);
    }
}

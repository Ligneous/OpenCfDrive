using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using OpenCfDrive.Core.Backends;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Models;
using OpenCfDrive.Core.Storage;
using Mutation = OpenCfDrive.Core.Backends.Mutation;

namespace OpenCfDrive.Tests;

// Separate processes under one test account. No external network or credential access.
public sealed class NativePipeTests
{
    private static readonly byte[] Body = "new"u8.ToArray();
    private static readonly CloudItem Old = new()
    {
        Name = "original", Path = "original", Size = 3,
        Hash = "md5:" + Convert.ToHexStringLower(MD5.HashData("old"u8)),
        ModifiedTime = DateTimeOffset.FromUnixTimeMilliseconds(1700000000123)
    };

    private sealed class Proposal(Process observer, string fault) : ICloudWriter
    {
        private int _sent;
        public async Task<MutationReceipt> ExecuteAsync(Mutation plan, Stream? body, IProgress<long>? progress,
            CancellationToken token)
        {
            if (Interlocked.Exchange(ref _sent, 1) != 0 || body == null || plan.Kind != MutationKind.ReplaceFile)
                return new(DispatchState.NotSent, Disposition.Refused, RemoteFault.Permission, null);
            var conditions = KoofrConditions.From(plan);
            var bytes = new byte[3];
            await body.ReadExactlyAsync(bytes, token);
            if (body.ReadByte() != -1) throw new InvalidDataException();
            var frame = string.Join("|", "v1", plan.Permit, "POST", "replace", plan.Source,
                conditions["overwriteIfHash"], conditions["overwriteIfSize"], conditions["overwriteIfModified"],
                plan.BodySha256!.ToLowerInvariant(), Convert.ToBase64String(bytes));
            // Tamper *after* the client checks. The other process must refuse independently.
            frame = fault switch
            {
                "method" => frame.Replace("POST", "DELETE"),
                "target" => frame.Replace("original", "../original"),
                "reference" => frame.Replace(plan.Permit, new string('0', 64)),
                "version" => frame.Replace("1700000000123", "1700000000124"),
                "size" => frame.Replace("|3|", "|4|"),
                "body" => frame.Replace("bmV3", "b2xk"),
                "budget" => frame + "|budget=1",
                "repeat" => frame + "\n" + frame,
                _ => frame
            };
            await observer.StandardInput.BaseStream.WriteAsync(Encoding.ASCII.GetBytes(frame), token);
            observer.StandardInput.Close();
            var response = await observer.StandardOutput.ReadLineAsync(token);
            await observer.WaitForExitAsync(token);
            Assert.Equal(0, observer.ExitCode);
            return response switch
            {
                "observed 1" => new(DispatchState.Answered, Disposition.Confirmed, RemoteFault.None, null),
                "refused 0" => new(DispatchState.NotSent, Disposition.Refused, RemoteFault.Permission, null),
                _ => new(DispatchState.PossiblySent, Disposition.Unknown, RemoteFault.Unavailable, null)
            };
        }
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("lost")]
    [InlineData("method")]
    [InlineData("target")]
    [InlineData("reference")]
    [InlineData("version")]
    [InlineData("size")]
    [InlineData("body")]
    [InlineData("budget")]
    [InlineData("repeat")]
    public async Task SignedProposalAcrossProcesses(string scenario)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "observer.test.exe"),
            scenario == "lost" ? "-test.run=^TestLostReceipt$" : "-test.run=^TestPropose$")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true,
            CreateNoWindow = true, UseShellExecute = false
        };
        foreach (var key in info.Environment.Keys.Except(["SystemRoot", "TEMP", "TMP"], StringComparer.OrdinalIgnoreCase).ToArray())
            info.Environment.Remove(key);
        using var observer = Process.Start(info) ?? throw new IOException();
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".db");
        try
        {
            var handle = await observer.StandardOutput.ReadLineAsync(token);
            Assert.Matches("^[0-9a-f]{64}$", handle);
            var binding = new BackendIdentity(Provider.KoofrNative, NativeKoofrBackend.LabScope.Binding, true);
            var plan = new Mutation(binding, MutationKind.ReplaceFile, Old.Path, null, Old, Body.Length,
                Convert.ToHexString(SHA256.HashData(Body)), handle!);
            var store = new SqliteMetadataStore(path);
            store.Initialize();
            Assert.True(store.BindScope(binding.ScopeDigest));
            var intent = store.ReserveImpact(GuardDirection.Outgoing, GuardSource.Explicit, new(0, 1, 0, 0, 3),
                1, RiskReason.None, null, DateTimeOffset.UtcNow);
            Assert.Equal(GuardState.Executing, intent.State);
            var writer = new Proposal(observer, scenario);
            using var input = new MemoryStream(Body, writable: false);
            var reply = await writer.ExecuteAsync(plan, input, null, token);
            if (scenario == "lost")
            {
                Assert.Equal(Disposition.Unknown, reply.Outcome);
                Assert.True(reply.RequiresReview);
                store.RecordProgress(intent.Id, 0, GuardState.Uncertain);
                var reopened = new SqliteMetadataStore(path);
                Assert.Equal(GuardState.Uncertain, reopened.PendingHold()?.State);
                Assert.Throws<InvalidOperationException>(() => reopened.ReserveImpact(GuardDirection.Outgoing,
                    GuardSource.Replay, new(0, 1, 0, 0, 3), 1, RiskReason.None, null, DateTimeOffset.UtcNow));
            }
            else if (scenario == "valid")
            {
                Assert.Equal(Disposition.Confirmed, reply.Outcome);
                store.RecordProgress(intent.Id, 1, GuardState.Completed);
            }
            else
            {
                Assert.Equal(DispatchState.NotSent, reply.Dispatch);
                store.RecordRefusal(intent.Id, []);
            }
            Assert.False(reply.RetryableBeforeAuthorization);
            Assert.Equal(DispatchState.NotSent, (await writer.ExecuteAsync(plan, input, null, token)).Dispatch);
        }
        finally
        {
            if (!observer.HasExited) observer.StandardInput.Close();
            SqliteMetadataStore.Delete(path);
        }
    }
}

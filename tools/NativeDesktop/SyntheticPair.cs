using System.Security.Cryptography;
using System.Text;
using OpenCfDrive.Core.Backends;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Migration;
using OpenCfDrive.Core.Storage;
using PreflightPreview;
using static OpenCfDrive.Core.Storage.SqliteMetadataStore;

namespace OpenCfDrive.App;

// The user can only request a generated edit. No path, payload, service URL,
// token or file selected in Explorer can enter the dispatch plan.
internal sealed class SyntheticPair(SqliteMetadataStore store, NativeKoofrBackend backend)
{
    private const string Binding = "desktop-pair-root";
    private const string Incoming = "incoming/";
    private string Scope => backend.Identity.ScopeDigest;
    private string Root => Path.Combine(Path.GetDirectoryName(store.DbPath)!, "Samples");
    private string Ticket => store.GetConfig(PairSlot);
    private static string Name(string id) => $"edit-{id}.txt";
    private static byte[] Payload(string id) => Encoding.UTF8.GetBytes("Synthetic edit " + id);
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    internal bool LoseReceipt { get; init; }
    internal bool Pending => Ticket.Length != 0;
    internal bool Paused => store.GetConfig(PairPause, "no") switch
    {
        "yes" => true, "no" => false, _ => throw new IOException()
    };

    internal void SetPaused(bool pause) => store.SetDesktopPause(pause, Scope);

    private LocalInventory OpenRoot(bool create)
    {
        using var parent = new LocalInventory(Path.GetDirectoryName(Root)!, null);
        var binding = store.GetConfig(Binding);
        if (binding == "")
        {
            if (!create || Pending || Directory.Exists(Root)) throw new IOException();
            Directory.CreateDirectory(Root);
        }
        var root = new LocalInventory(Root, null);
        try
        {
            var id = CloudPlaceholderService.RootIdentity(Root) ?? throw new IOException();
            if (binding == "")
            {
                if (Directory.EnumerateFileSystemEntries(Root).Any()) throw new IOException();
                store.SetConfig(Binding, id);
            }
            else if (id != binding) throw new IOException();
            // A bounded, flat collection of private, ordinary generated files.
            foreach (var entry in root.Children("", default).Take(193))
            {
                if (entry.Directory || entry.Snapshot == null) throw new IOException();
                var fields = entry.Path.Split('-', 2);
                if (fields.Length != 2 || fields[0] is not ("edit" or "sent" or "received") ||
                    !fields[1].EndsWith(".txt", StringComparison.Ordinal) ||
                    !Guid.TryParseExact(fields[1][..^4], "N", out _)) throw new IOException();
            }
            if (Directory.EnumerateFileSystemEntries(Root).Take(193).Count() > (create ? 189 : 192))
                throw new IOException();
            return root;
        }
        catch { root.Dispose(); throw; }
    }

    internal bool CanOpen()
    {
        if (store.GetConfig(Binding) == "") return false;
        using var root = OpenRoot(false);
        return root.Unchanged();
    }

    private async Task CreateOnly(string name, byte[] bytes, CancellationToken token)
    {
        await using var file = new FileStream(Path.Combine(Root, name), FileMode.CreateNew,
            FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough);
        await file.WriteAsync(bytes, token);
        file.Flush(flushToDisk: true);
    }

    private LocalInventory.Item Inspect(string name) =>
        LocalInventory.ReadEntry("", new FileInfo(Path.Combine(Root, name)));

    private async Task Verify(LocalInventory.Item file, byte[] expected, CancellationToken token)
    {
        if (file.Snapshot == null || file.Size != expected.Length ||
            await LocalInventory.HashAsync(Root, file, "sha256", _ => { }, token)
                != "sha256:" + Hash(expected).ToLowerInvariant())
            throw new IOException("Sample changed.");
    }

    private GuardActivity Upload(string id, string ticket) =>
        new(id, PairBackend, Scope, ActivityKind.Upload, Name(id), null, Payload(id).Length,
            Payload(id).Length, ticket);

    internal async Task<string> QueueAsync(CancellationToken token)
    {
        if (Paused || store.PendingHold() != null) throw new IOException();
        if (Pending) return "Waiting • Existing pair retained";
        using var root = OpenRoot(true);
        var id = Guid.NewGuid().ToString("N");
        var bytes = Payload(id);
        await CreateOnly(Name(id), bytes, token);
        var source = Inspect(Name(id));
        await Verify(source, bytes, token);
        store.QueueDesktopPair(Upload(id, id + "/" + Evidence(source)));
        return "Queued • Local copy retained • Sync pair to verify";
    }

    private async Task Guard(GuardDirection direction, GuardActivity operation, Func<Task> send)
    {
        if (!store.StillCurrent(store.ExpectedGeneration) || Paused ||
            Ticket != operation.Evidence || store.PendingHold() != null) throw new IOException();
        var reserved = store.ReserveImpact(direction, GuardSource.Explicit,
            new Impact(0, 1, 0, 0, operation.Size!.Value), 3, RiskReason.None, null,
            DateTimeOffset.UtcNow, operation: operation);
        if (reserved.State != GuardState.Executing) throw new IOException();
        try { await send(); }
        catch
        {
            store.RecordProgress(reserved.Id, 0, GuardState.Uncertain, operation);
            throw;
        }
        store.RecordProgress(reserved.Id, 1, GuardState.Completed, operation);
    }

    internal async Task<string> SyncAsync(CancellationToken token)
    {
        if (Paused || store.PendingHold() != null) throw new IOException();
        var ticket = Ticket;
        if (ticket.Length == 0) return "Ready • No queued edit";
        using var root = OpenRoot(false);
        var uploaded = ticket.StartsWith(Incoming, StringComparison.Ordinal);
        var pair = uploaded ? ticket[Incoming.Length..] : ticket;
        var id = pair.Split('/')[0];
        if (!Guid.TryParseExact(id, "N", out _) || id != id.ToLowerInvariant()) throw new IOException();
        var source = Inspect(Name(id));
        var edit = Payload(id);
        if (pair != id + "/" + Evidence(source)) throw new IOException("Edit changed.");
        await Verify(source, edit, token);
        if (await backend.CheckAsync(token) != ConnectionState.Ready ||
            backend.Identity is not { Provider: Provider.KoofrNative, VerifiedAccount: true } ||
            Scope != NativeKoofrBackend.LabScope.Binding) throw new IOException();

        var sent = $"sent-{id}.txt";
        if (!uploaded)
        {
            await Guard(GuardDirection.Outgoing, Upload(id, ticket), async () =>
            {
                // Only send independently generated bytes, never the content
                // of a local path supplied by a caller or an edited sample.
                if (!LocalInventory.Current(Root, source)) throw new IOException();
                await CreateOnly(sent, edit, token);
                if (LoseReceipt) throw new IOException();
                await Verify(Inspect(sent), edit, token);
                if (!LocalInventory.Current(Root, source)) throw new IOException();
            });
        }
        await Verify(Inspect(sent), edit, token);
        if (Ticket != Incoming + pair) throw new IOException();

        // A new object in the lab namespace. The transferred bytes come from
        // the native range endpoint and never change the adoption catalog.
        var name = $"received-{id}.txt";
        var original = Encoding.UTF8.GetBytes(NativeSample.Payloads().Single(p => p.Name == "original").Text);
        var item = await backend.StatAsync("original", token);
        if (item.Size != original.Length || item.ModifiedTime != KoofrSample.Time ||
            item.Hash != "md5:" + Convert.ToHexStringLower(MD5.HashData(original))) throw new IOException();
        var incoming = new GuardActivity(id + "/receive", PairBackend, Scope, ActivityKind.Download,
            name, null, original.Length, original.Length, Incoming + pair);
        await Guard(GuardDirection.Incoming, incoming, async () =>
        {
            await using var response = await backend.OpenRangeAsync("original", 0, original.Length, token);
            var buffer = new byte[original.Length];
            await response.ReadExactlyAsync(buffer, token);
            if (!buffer.AsSpan().SequenceEqual(original) || response.ReadByte() != -1) throw new IOException();
            await CreateOnly(name, buffer, token);
            await Verify(Inspect(name), original, token);
        });
        return "Protected • Pair verified • Local copy retained";
    }
}

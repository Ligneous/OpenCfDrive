using Microsoft.Win32.SafeHandles;
using OpenCfDrive.Core.Migration;
using OpenCfDrive.Core.Storage;
using System.Security.Cryptography;
using System.Text;

namespace OpenCfDrive.App;

// Opt-in only. The ticket is already protected for this Windows user by
// LabRoot. A second binding in the adopted database prevents an old or
// unrelated ticket from enabling a new workspace. Neither copy alone is
// authority to run. Same-user rollback of both remains out of scope.
internal sealed class LabSession : IDisposable
{
    private const string Key = "NativeLabSession21";
    private readonly string _folder;
    private readonly LocalInventory _pin;
    private SafeFileHandle? _held;
    private string? _ticket, _name;
    internal bool Saved => _ticket != null;
    internal LabRoot.Resume? Resume { get; private set; }

    internal LabSession()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!Path.IsPathFullyQualified(local) || new DriveInfo(local).DriveType != DriveType.Fixed)
            throw new IOException();
        using var parent = new LocalInventory(local, null);
        LabRoot.Outside(local);
#if READ_ONLY_VISIT
        _folder = Path.Combine(local, "OpenCfDrive.Native.View22");
#elif LIBRARY_LAB
        _folder = Path.Combine(local, NativeWorker.Direct ? "OpenCfDrive.Native.Alpha25" : "OpenCfDrive.Native.Library23");
#elif LIVE_LAB
        _folder = Path.Combine(local, "OpenCfDrive.Native.Live22");
#else
        _folder = Path.Combine(local, "OpenCfDrive.Native.CfLab21");
#endif
        Directory.CreateDirectory(_folder);
        _pin = new LocalInventory(_folder, null);
        try
        {
            LabRoot.Outside(_folder);
            var files = _pin.Children("", default).ToDictionary(f => f.Path, StringComparer.Ordinal);
            if (files.Values.Any(f => f.Directory || f.Snapshot == null ||
                !Guid.TryParseExact(Path.GetFileNameWithoutExtension(f.Path), "N", out _) ||
                Path.GetExtension(f.Path) is not (".ticket" or ".closed"))) throw new IOException();
            foreach (var name in files.Keys.Where(n => n.EndsWith(".ticket", StringComparison.Ordinal)))
            {
                var closed = Path.ChangeExtension(name, ".closed");
                if (files.ContainsKey(closed))
                {
                    using var sealedRecord = LocalInventory.Open(Path.Combine(_folder, closed), false);
                    var proof = ReadExact(closed, sealedRecord);
                    if (!CryptographicOperations.FixedTimeEquals(ProtectedData.Unprotect(proof,
                        "NativeLabClosed21"u8.ToArray(), DataProtectionScope.CurrentUser), Encoding.ASCII.GetBytes(name)))
                        throw new IOException();
                    continue;
                }
                if (Saved) throw new IOException();
                Read(name);
            }
            if (!_pin.Unchanged()) throw new IOException();
        }
        catch { Dispose(); throw; }
    }

    private byte[] ReadExact(string name, SafeFileHandle held)
    {
        var stamp = LocalInventory.Inspect(held, false);
        if (stamp.Size is <= 64 or >= 8192) throw new IOException();
        using var input = File.OpenRead(Path.Combine(_folder, name));
        if (LocalInventory.Inspect(input.SafeFileHandle, false) != stamp) throw new IOException();
        var bytes = new byte[(int)stamp.Size];
        input.ReadExactly(bytes);
        return bytes;
    }

    private void Read(string name)
    {
        _held = LocalInventory.Open(Path.Combine(_folder, name), false);
        _ticket = Encoding.ASCII.GetString(ReadExact(name, _held));
        Resume = LabRoot.Decode(_ticket);
        if (Resume.Workspace + ".ticket" != name) throw new IOException();
        _name = name;
    }

    private string Binding => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(_ticket!)));

    internal void Verify(SqliteMetadataStore store)
    {
        if (!store.StillCurrent(store.ExpectedGeneration) || store.GetConfig(Key) != (Saved ? Binding : "") ||
            Saved && store.GetConfig(SqliteMetadataStore.PairPause) is not ("yes" or "no"))
            throw new IOException();
    }

    internal static void RequireEphemeral(SqliteMetadataStore store)
    {
        if (store.GetConfig(Key) != "") throw new IOException();
    }

    internal void Save(SqliteMetadataStore store, string ticket)
    {
        Verify(store);
        if (Saved || !_pin.Unchanged()) throw new IOException();
        var proof = LabRoot.Decode(ticket);
        var name = proof.Workspace + ".ticket";
        if (!Guid.TryParseExact(proof.Workspace, "N", out _) || proof.Generation != store.ExpectedGeneration ||
            Path.GetFileName(NativeWorker.DirectoryPath) != "ocfd-native20-" + proof.Workspace ||
            _pin.Children("", default).Any(f => f.Path == Path.ChangeExtension(name, ".closed"))) throw new IOException();
        var path = Path.Combine(_folder, name);
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            file.Write(Encoding.ASCII.GetBytes(ticket));
            file.Flush(true);
        }
        Read(name);
        if (_ticket != ticket) throw new IOException();
        if (store.GetConfig(SqliteMetadataStore.PairPause) == "")
            store.SetConfig(SqliteMetadataStore.PairPause, "no");
        store.SetConfig(Key, Binding);
        Verify(store);
    }

    internal void Revoke(SqliteMetadataStore store)
    {
        Verify(store);
        if (!Saved || _held == null || _name == null) throw new IOException();
        _ = LocalInventory.Inspect(_held, false);
        store.SetConfig(Key, "Revoked");
        if (store.GetConfig(Key) != "Revoked") throw new IOException();
    }

    // Append a tombstone only after confirming cleanup. A crash after
    // revocation leaves a visible blocked session, never a fresh approval.
    internal void Closed()
    {
        var proof = ProtectedData.Protect(Encoding.ASCII.GetBytes(_name!),
            "NativeLabClosed21"u8.ToArray(), DataProtectionScope.CurrentUser);
        using var tombstone = new FileStream(Path.Combine(_folder, Path.ChangeExtension(_name!, ".closed")),
            FileMode.CreateNew, FileAccess.Write, FileShare.None);
        tombstone.Write(proof);
        tombstone.Flush(true);
    }

    public void Dispose()
    {
        _held?.Dispose();
        _pin.Dispose();
    }
}

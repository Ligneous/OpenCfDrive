using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

internal sealed record Member(string Path, bool Dir, long Size, long Modified, string MD5, bool Restricted);
internal sealed record Receipt(string Binding, int Count, int Requests, int Remaining);
internal sealed record Scope(string Binding, long Until, string Root, string Cloud, string ReaderSid,
    string BrokerSid, bool Portable, string? VolumeId, string? Image, string? Subfolder, string? SubfolderId,
    string? WitnessSid = null, string? ReaderHash = null, string? BrokerHash = null, int Limit = 0,
    string? GrantHash = null, bool Fixture = false, string? ReaderModule = null, string? BrokerModule = null)
{
    internal static string Home => Directory.GetParent(AppContext.BaseDirectory.TrimEnd('\\'))!.FullName;
    internal static string Policy => Path.Combine(Home, "scope.json");
    internal string Pipe => "OCFD-inspect-" + Binding;
    internal static string Sid => WindowsIdentity.GetCurrent().User!.Value;

    internal static Scope Load(bool broker, bool witness = false)
    {
        var s = JsonSerializer.Deserialize<Scope>(File.ReadAllText(Policy))!;
#if OFFLINE_INSPECTION
#if MANAGED
#error An offline sample can never be installed as a managed adapter.
#endif
        if (!s.Portable || !s.Fixture || s.Image != null || s.Until != 0 || s.Limit != 0 ||
            s.Root != Path.Combine(Home,"Sample") || s.Cloud != "Offline inventory" ||
            s.Subfolder != null || s.GrantHash != null || s.WitnessSid != null ||
            !Guid.TryParseExact(s.Binding,"N",out _) || s.ReaderSid != Sid || s.BrokerSid != Sid)
            throw new UnauthorizedAccessException();
#else
        if (!Guid.TryParseExact(s.Binding, "N", out _) || s.Until <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() ||
            s.Until > DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds() ||
            Sid != (witness ? s.WitnessSid : broker ? s.BrokerSid : s.ReaderSid) || s.Portable != (s.ReaderSid == s.BrokerSid) ||
            !Path.IsPathFullyQualified(s.Root) || s.Root != Path.GetFullPath(s.Root) || s.Root[1] != ':' ||
            s.Root.Length <= 3 || string.IsNullOrWhiteSpace(s.Cloud)) throw new UnauthorizedAccessException();
#if MANAGED
        if ((!File.Exists(Path.Combine(Home,"enabled")) && !(broker && !witness && File.Exists(Path.Combine(Home,"initialize")))) || s.Portable || s.Image != null || s.WitnessSid == null || s.WitnessSid == s.BrokerSid ||
            s.WitnessSid == s.ReaderSid || s.ReaderHash?.Length != 64 || s.BrokerHash?.Length != 64 ||
            s.GrantHash?.Length != 64 || s.Limit is < 1 or > 480 || s.VolumeId == null ||
            !string.Equals(Environment.ProcessPath, s.Executable(broker), StringComparison.OrdinalIgnoreCase) ||
            Hash(s.Executable(broker)) != (broker ? s.BrokerHash : s.ReaderHash) ||
            Hash(Path.ChangeExtension(s.Executable(broker),".dll")) != (broker ? s.BrokerModule : s.ReaderModule))
            throw new UnauthorizedAccessException();
#else
        if (s.WitnessSid != null || witness) throw new UnauthorizedAccessException();
#endif
#endif
        return s;
    }

    internal void Check(bool broker)
    {
        if (Load(broker) != this || File.Exists(Path.Combine(Home, "revoked")))
            throw new UnauthorizedAccessException();
    }

    internal static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
    }
    internal string Executable(bool broker) => Path.Combine(Home, broker ? @"Host\InspectionHost.exe" : @"Reader\InspectionReader.exe");

    [DllImport("kernel32.dll")]
    internal static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);

    [DllImport("kernel32.dll")]
    internal static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);

    internal static async Task<byte[]> Receive(Stream source, CancellationToken stop)
    {
        byte[] header = new byte[4];
        await source.ReadExactlyAsync(header, stop);
        int size = BitConverter.ToInt32(header);
        if (size is < 1 or > 65536) throw new InvalidDataException();
        var frame = new byte[size];
        await source.ReadExactlyAsync(frame, stop);
        return frame;
    }

    internal static async Task Send(Stream target, byte[] frame, CancellationToken stop)
    {
        if (frame.Length is < 1 or > 65536) throw new InvalidDataException();
        await target.WriteAsync(BitConverter.GetBytes(frame.Length), stop);
        await target.WriteAsync(frame, stop);
    }
}

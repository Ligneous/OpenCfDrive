using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

internal sealed record Member(string Path, bool Dir, long Size, long Modified, string MD5, bool Restricted);
internal sealed record Receipt(string Binding, int Count, int Requests, int Remaining);
internal sealed record Scope(string Binding, long Until, string Root, string Cloud, string ReaderSid,
    string BrokerSid, bool Portable, string? VolumeId, string? Image, string? Subfolder, string? SubfolderId)
{
    internal static string Home => Directory.GetParent(AppContext.BaseDirectory.TrimEnd('\\'))!.FullName;
    internal static string Policy => Path.Combine(Home, "scope.json");
    internal string Pipe => "OCFD-inspect-" + Binding;
    internal static string Sid => WindowsIdentity.GetCurrent().User!.Value;

    internal static Scope Load(bool broker)
    {
        var s = JsonSerializer.Deserialize<Scope>(File.ReadAllText(Policy))!;
        if (!Guid.TryParseExact(s.Binding, "N", out _) || s.Until <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() ||
            s.Until > DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds() ||
            Sid != (broker ? s.BrokerSid : s.ReaderSid) || s.Portable != (s.ReaderSid == s.BrokerSid) ||
            !Path.IsPathFullyQualified(s.Root) || s.Root != Path.GetFullPath(s.Root) || s.Root[1] != ':' ||
            s.Root.Length <= 3 || string.IsNullOrWhiteSpace(s.Cloud)) throw new UnauthorizedAccessException();
        return s;
    }

    internal void Check(bool broker)
    {
        if (Load(broker) != this || File.Exists(Path.Combine(Home, "revoked")))
            throw new UnauthorizedAccessException();
    }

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

using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

internal static partial class Vault
{
    // Exactly one closed experiment. This is an accidental-use boundary.
    // Another process running as the same Windows user could access DPAPI
    // or roll back both the spent marker and ledger.
    private const string Profile = "provider1";
    private static readonly Plan Whole = new("provide", 6, 1, 9, 200);
    private static readonly byte[] ProviderPurpose = "OpenCfDrive.Koofr.NativeLab/provider/1"u8.ToArray();
    private static string Pin(string key)
    {
        var value = typeof(Vault).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == key).Value;
        return value != null && Regex.IsMatch(value, @"\A[a-f0-9]{64}\z") ? value : throw new InvalidDataException();
    }

    private static string Reader => Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "..", "app", "OpenCfDriveNativeLab.exe"));
    private static string Provider => Path.Combine(AppContext.BaseDirectory, "providerread.exe");
    private static string Marker => Path.Combine(Home, Profile + ".bin");
    private static string Spent => Path.Combine(Home, Profile + "-spent.bin");

    private sealed record Delivery(RangeGrant Grant, string Exe, string Library, string Seal, long Expires)
    {
        public static Delivery Bind(Ledger policy, long expires)
        {
            var image = Pin("ProviderDigest");
            var g = RangeGrant.Bind(policy, image, Hash(File.ReadAllBytes(PasswordPath)));
            var s = policy.Scope;
            var seal = Hash(Encoding.UTF8.GetBytes(string.Join('\n',
                "NativeRange/v1", image, s.email, s.user, s.mount, s.root, Whole.Name)));
            return new(g, Pin("ReaderDigest"), Pin("ReaderLibraryDigest"), seal, expires);
        }

        public Ledger Reserve(Ledger policy, long now)
        {
            if (Expires <= now || Expires - now > 3600 || Grant.Policy != policy.Digest ||
                policy.Audit.Any(s => s.StartsWith(Profile + " ", StringComparison.Ordinal)))
                throw new InvalidOperationException();
            return policy.Reserve(now);
        }

        public void Write(string path)
        {
            using var handle = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            handle.Write(Protect(JsonSerializer.SerializeToUtf8Bytes(this), ProviderPurpose));
            handle.Flush(true);
        }
    }

    private static void PrepareProvider(string pin)
    {
        using var held = Lock();
        var policy = Load();
        if (Stopped() || policy.Image != pin || !Console.IsInputRedirected ||
            JsonSerializer.Deserialize<Scope>(Console.OpenStandardInput(), Json) != policy.Scope)
            throw new InvalidDataException();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var ticket = Delivery.Bind(policy, now + 3600);
        using var image = OpenImage(ticket.Grant.Image, Provider);
        using var exe = OpenImage(ticket.Exe, Reader);
        using var dll = OpenImage(ticket.Library, Path.ChangeExtension(Reader, "dll"));
        _ = ticket.Reserve(policy, now);
        ticket.Write(Marker);
        Console.WriteLine("One sample delivery sealed offline.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo
    {
        public IntPtr ExitStatus, Peb, Affinity, Priority, Id, ParentId;
    }
    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr process, int kind, out BasicInfo info,
        uint length, out uint written);

    private static Process ReaderProcess()
    {
        using var current = Process.GetCurrentProcess();
        uint size = (uint)Marshal.SizeOf<BasicInfo>();
        if (!Console.IsInputRedirected || !Console.IsOutputRedirected || !Console.IsErrorRedirected ||
            NtQueryInformationProcess(current.Handle, 0, out var info, size, out var n) != 0 ||
            n != size || info.Id.ToInt64() != current.Id)
            throw new InvalidOperationException();
        var parent = Process.GetProcessById(info.ParentId.ToInt32());
        if (parent.HasExited || parent.StartTime > current.StartTime || parent.SessionId != current.SessionId ||
            !string.Equals(parent.MainModule?.FileName, Reader, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException();
        return parent;
    }

    private static async Task RequireRequest(Stream source)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var expected = "FETCH original/9\n"u8.ToArray();
        var data = new byte[expected.Length];
        try { await source.ReadExactlyAsync(data, timeout.Token); }
        catch (EndOfStreamException) { throw new InvalidDataException(); }
        if (!data.AsSpan().SequenceEqual(expected) || await source.ReadAsync(data.AsMemory(0, 1), timeout.Token) != 0)
            throw new InvalidDataException();
    }

    private static (string Summary, byte[] Data) Receipt(string frame, int exit)
    {
        var split = frame.IndexOf('\n');
        if (split <= 0 || split > 128 || (exit != 0 ? frame.Length != split + 1 :
            !frame.AsSpan(split + 1).SequenceEqual("fixture-a")))
            throw new InvalidDataException();
        return (frame[..split], Encoding.ASCII.GetBytes(frame[(split + 1)..]));
    }

    // The parent receives only the nine verified bytes on stdout. Metadata,
    // credential material, grants and file names never cross that boundary.
    private static async Task<int> Provide(string? pin)
    {
        using var exe = OpenImage(Pin("ReaderDigest"), Reader);
        using var dll = OpenImage(Pin("ReaderLibraryDigest"), Path.ChangeExtension(Reader, "dll"));
        using var image = OpenImage(Pin("ProviderDigest"), Provider);
        using var parent = ReaderProcess();
        await RequireRequest(Console.OpenStandardInput());
        if (parent.HasExited) throw new InvalidOperationException();

        using var held = pin == null ? null : Lock();
        Delivery? ticket = null;
        Ledger? pending = null;
        if (pin != null)
        {
            var policy = Load();
            if (Stopped() || policy.Image != pin) throw new InvalidOperationException();
            ticket = JsonSerializer.Deserialize<Delivery>(Open(Marker, ProviderPurpose), Json)
                ?? throw new InvalidDataException();
            if (ticket != Delivery.Bind(policy, ticket.Expires)) throw new InvalidDataException();
            pending = ticket.Reserve(policy, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            ticket.Write(Spent);
            Save(pending);
        }

        var (output, exit) = await Exchange(Provider, pin == null ? "--offline-provider" : "--authorized-provide",
            pending?.Scope, ticket?.Seal ?? "", parent, ticket?.Grant.Credential);
        var (summary, data) = Receipt(output, exit);
        try
        {
            if (ticket != null)
            {
                Save(Whole.Settle(pending!, ticket.Grant, summary, exit, Profile));
                if (Stopped() || DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= ticket.Expires)
                    throw new InvalidOperationException();
            }
            else if (exit != 0 || !Regex.IsMatch(summary,
                @"\Aresult=ok metadata=6 bytes=[1-9][0-9]{0,6} content=1 received=9 status=200\z"))
                throw new InvalidDataException();
            if (parent.HasExited) throw new InvalidOperationException();
            Console.Error.WriteLine(summary);
            if (exit == 0) await Console.OpenStandardOutput().WriteAsync(data);
            return exit;
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    private static void CheckProvider(Ledger start, Action<Action> refuse)
    {
        var ticket = new Delivery(RangeGrant.Bind(start, "fixture", "synthetic"), "exe", "dll", "seal", 100);
        var pending = ticket.Reserve(start, 1);
        refuse(() => ticket.Reserve(pending, 2));
        refuse(() => ticket.Reserve(start, 100));
        refuse(() => ticket.Reserve(start with { Digest = "changed" }, 3));
        const string summary = "result=ok metadata=6 bytes=300 content=1 received=9 status=200";
        var frame = summary + "\nfixture-a";
        foreach (var bad in new[] { summary, frame + "!", frame[..^1], summary + "\nfixture-b" })
            refuse(() => Receipt(bad, 0));
        refuse(() => Receipt(frame, 1));
        var result = Receipt(frame, 0);
        var done = Whole.Settle(pending, ticket.Grant, result.Summary, 0, Profile);
        if (done.Audit.Single().Contains("fixture-a") || !result.Data.AsSpan().SequenceEqual("fixture-a"u8))
            throw new InvalidOperationException();
        refuse(() => ticket.Reserve(done, 2));
        void Send(string text) => RequireRequest(new MemoryStream(Encoding.ASCII.GetBytes(text))).GetAwaiter().GetResult();
        Send("FETCH original/9\n");
        foreach (var bad in new[] { "", "GET original/9\n", "FETCH original/0\n", "FETCH original/9\nextra",
            "FETCH ../original/9\n", "FETCH https://example.invalid/9\n" }) refuse(() => Send(bad));
    }
}

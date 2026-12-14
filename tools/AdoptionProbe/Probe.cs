using System.Security.Cryptography;
using OpenCfDrive.Core.CloudFiles;

namespace AdoptionProbe;

public static class Probe
{
    public const string Name = "crash.bin";
    public static byte[] Payload => Enumerable.Range(0, 65536).Select(i => (byte)(i * 17)).ToArray();
    public static string Folder(Guid id) => Path.Combine(Path.GetTempPath(), "adoption-" + id.ToString("N"));
    public static bool Hosted => Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
        Environment.GetEnvironmentVariable("ADOPTION_RUNNER") == "github-hosted";

    // No arbitrary path, client startup, database or provider connection in this process.
    public static int Main()
    {
        if (!Hosted || !Console.IsInputRedirected ||
            !Guid.TryParseExact(Console.ReadLine(), "N", out var id) ||
            !long.TryParse(Console.ReadLine(), out var expected) || expected == 0) return 1;

        var folder = Folder(id);
        var path = Path.Combine(folder, "drive", Name);
        if (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint) ||
            File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return 2;
        var service = new CloudPlaceholderService();
        using var input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (service.QueryState(path).FileId != expected || input.Length != Payload.Length ||
            !SHA256.HashData(input).SequenceEqual(SHA256.HashData(Payload))) return 3;
        if (!service.ConvertToPlaceholder(path, CloudPlaceholderService.BuildFileIdentity(Name), true)) return 4;
        Console.WriteLine("converted");
        Console.Out.Flush();
        Console.ReadLine();
        return 5;
    }
}

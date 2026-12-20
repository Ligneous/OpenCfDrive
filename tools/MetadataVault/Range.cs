using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

internal static partial class Vault
{
    private sealed record RangeGrant(string Policy, string Image, string Credential, string Probe, string Series)
    {
        internal static RangeGrant Bind(Ledger policy, string image, string credential)
        {
            var scope = policy.Scope;
            string Seal(string plan) => Hash(Encoding.UTF8.GetBytes(string.Join('\n',
                "NativeRange/v1", image, scope.email, scope.user, scope.mount, scope.root, plan)));
            return new(policy.Digest, image, credential, Seal("probe"), Seal("series"));
        }
    }

    // An additional, non-renewing grant. Both runs also consume the existing
    // controller's rolling reservations. A stopped or interrupted plan cannot repeat.
    private static readonly byte[] RangePurpose = "OpenCfDrive.Koofr.NativeLab/range/1"u8.ToArray();

    private static void CreateMarker(string file, RangeGrant grant)
    {
        var data = Protect(JsonSerializer.SerializeToUtf8Bytes(grant), RangePurpose);
        using var handle = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        handle.Write(data);
        handle.Flush(true);
    }

    private static RangeGrant ReadMarker(string file) =>
        JsonSerializer.Deserialize<RangeGrant>(Open(file, RangePurpose), Json) ?? throw new InvalidDataException();

    private sealed record Plan(string Name, int Metadata, int Content, int Bytes, int Status)
    {
        public static readonly Plan Probe = new("probe", 6, 1, 2, 206);
        public static readonly Plan Series = new("series", 8, 6, 17, 200);

        internal Ledger Reserve(Ledger ledger, RangeGrant grant, long now)
        {
            var evidence = ledger.Audit.Where(s => s.StartsWith("range1 ", StringComparison.Ordinal)).ToArray();
            if (ledger.Digest != grant.Policy || evidence.Length != (this == Probe ? 0 : 1) ||
                this == Series && !evidence[0].StartsWith($"range1 {grant.Image} probe ok ", StringComparison.Ordinal))
                throw new InvalidOperationException();
            return ledger.Reserve(now);
        }

        internal Ledger Settle(Ledger pending, RangeGrant grant, string output, int exit, string profile = "range1")
        {
            var m = Regex.Match(output, @"\Aresult=(ok|input|network|timeout|auth|scope|protocol|listing|object|changed|status|interval|length|body|headers) metadata=([0-8]) bytes=([0-9]{1,7}) content=([0-6]) received=([0-9]{1,2}) status=([0-9]{1,3})\z");
            if (!m.Success || pending.State != "pending" || pending.Digest != grant.Policy)
                throw new InvalidDataException();
            int N(int i) => int.Parse(m.Groups[i].Value);
            var result = m.Groups[1].Value;
            if (N(2) > Metadata || N(3) > 2097153 || N(4) > Content || N(5) > Bytes + 1 ||
                (exit == 0) != (result == "ok") || exit == 0 &&
                (N(2) != Metadata || N(3) == 0 || N(4) != Content || N(5) != Bytes || N(6) != Status))
                throw new InvalidDataException();
            return pending with
            {
                State = exit == 0 ? "ready" : result,
                Audit = [.. pending.Audit, $"{profile} {grant.Image} {Name} {result} {pending.Reservations[^1]} {output}"]
            };
        }
    }

    private static async Task<int> RangeCommand(string pin, string command)
    {
        using var held = Lock();
        var policy = Load();
        if (Stopped() || policy.State != "ready" || policy.Image != pin) throw new InvalidOperationException();
        var image = typeof(Vault).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "RangeDigest").Value;
        if (image == null || !Regex.IsMatch(image, @"\A[a-f0-9]{64}\z")) throw new InvalidOperationException();
        var file = Path.Combine(AppContext.BaseDirectory, "rangeread.exe");
        using var locked = OpenImage(image, file);
        var grant = RangeGrant.Bind(policy, image, Hash(File.ReadAllBytes(PasswordPath)));
        var approval = Path.Combine(Home, "range1.bin");
        if (command == "--prepare-range")
        {
            var scope = JsonSerializer.Deserialize<Scope>(Console.OpenStandardInput(), Json);
            if (scope != policy.Scope) throw new InvalidDataException();
            CreateMarker(approval, grant);
            Console.WriteLine("Range profile sealed offline.");
            return 0;
        }

        if (ReadMarker(approval) != grant) throw new InvalidOperationException();
        var plan = command == "--probe" ? Plan.Probe : Plan.Series;
        var reservation = plan.Reserve(policy, grant, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        string Marker(Plan p) => Path.Combine(Home, $"range1-{p.Name}.bin");
        if (plan == Plan.Series && ReadMarker(Marker(Plan.Probe)) != grant) throw new InvalidDataException();

        // Reserve the full worst-case plan before the child can receive a secret.
        // Keep the spent marker even on process death, invalid output or an uncertain response.
        CreateMarker(Marker(plan), grant);
        Save(reservation);
        var (output, exit) = await Exchange(file, "--authorized-" + plan.Name, policy.Scope,
            plan == Plan.Probe ? grant.Probe : grant.Series);
        Save(plan.Settle(reservation, grant, output, exit));
        Console.WriteLine(output);
        return exit;
    }

    private static void CheckRange(Ledger start, Action<Action> refuse)
    {
        var grant = RangeGrant.Bind(start, "test-image", "synthetic");
        if (grant.Probe == grant.Series) throw new Exception();
        refuse(() => Plan.Series.Reserve(start, grant, 1));
        var reserved = Plan.Probe.Reserve(start, grant, 1);
        refuse(() => Plan.Probe.Reserve(reserved, grant, 2));
        const string ok = "result=ok metadata=6 bytes=100 content=1 received=2 status=206";
        foreach (var bad in new[] { "unused", ok.Replace("206", "200"), ok.Replace("=2 ", "=3 "),
                     ok.Replace("content=1", "content=2"), ok.Replace("=100", "=2097154") })
            refuse(() => Plan.Probe.Settle(reserved, grant, bad, 0));
        var failed = Plan.Probe.Settle(reserved, grant, ok.Replace("=ok", "=changed"), 1);
        refuse(() => Plan.Series.Reserve(failed with { State = "ready" }, grant, 2));
        var done = Plan.Probe.Settle(reserved, grant, ok, 0);
        refuse(() => Plan.Probe.Reserve(done, grant, 2));
        refuse(() => Plan.Series.Reserve(done, grant with { Image = "other" }, 2));
        var series = Plan.Series.Reserve(done, grant, 2);
        var final = Plan.Series.Settle(series, grant,
            "result=ok metadata=8 bytes=100 content=6 received=17 status=200", 0);
        refuse(() => Plan.Series.Reserve(final, grant, 3));
    }
}

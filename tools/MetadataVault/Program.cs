using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

internal sealed record Scope(string email, string user, string owner, string mount, string root,
    string catalog, string type, string name, string origin, bool primary, bool online, bool shared,
    int files, int bytes)
{
    internal void Validate()
    {
        if (!Guid.TryParseExact(user, "D", out _) || !Guid.TryParseExact(mount, "D", out _) || owner != user ||
            !Regex.IsMatch(root, @"\A/ocfd-lab-[a-f0-9]{32}\z") || catalog != root + "/catalog" ||
            !Regex.IsMatch(email, @"\A[^\s@:]+@[^\s@:]+\z") || email.Length > 254 || email.Any(char.IsControl) ||
            type != "device" || name != "Koofr" || origin != "hosted" || !primary || !online || shared ||
            files != 1003 || bytes != 12021) throw new InvalidDataException();
    }

    internal string Digest(string image) => Vault.Hash(Encoding.UTF8.GetBytes(string.Join('\n',
        "NativeMetadata/v1", image, email, user, mount, root,
        "GET6:identity,mount,listing-before,info-empty,info-original,listing-after")));
}

internal sealed record Ledger(Scope Scope, string Image, string Digest, string State, long[] Reservations,
    string[] Audit)
{
    internal Ledger Reserve(long now)
    {
        Scope.Validate();
        if (State != "ready" || Digest != Scope.Digest(Image) ||
            Reservations.Any(t => t > now) || Reservations.Count(t => now - t < 86400) >= 4 ||
            Reservations.Count(t => now - t < 30 * 86400) >= 24) throw new InvalidOperationException();
        return this with { State = "pending", Reservations = [.. Reservations, now] };
    }

    internal Ledger Settle(string line, int exit)
    {
        var match = Regex.Match(line, @"\Aresult=(ok|input|network|auth|scope|protocol|listing|object|changed|timeout) requests=([0-6]) bytes=([0-9]{1,7}) empty=(none|server|target) original=(none|server|target) field=(none|path|name|type|hash|size|modified|mount-name)\z");
        if (State != "pending" || !match.Success || int.Parse(match.Groups[3].Value) > 2097153)
            throw new InvalidDataException();
        var status = match.Groups[1].Value;
        if ((exit == 0) != (status == "ok") || status == "ok" &&
            (match.Groups[2].Value != "6" || match.Groups[3].Value == "0" || match.Groups[4].Value == "none" ||
                match.Groups[5].Value == "none" || match.Groups[6].Value != "none")) throw new InvalidDataException();
        return this with
        {
            State = status == "ok" ? "ready" : status,
            Audit = [.. Audit, $"{Reservations[^1]} {Image} {line}"]
        };
    }
}

// Standalone local holder. No reference from the product, its service or lab worker.
internal static partial class Vault
{
    private static readonly string Home = Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "OpenCfDrive.Koofr.NativeLab");
    private static readonly string LedgerPath = Path.Combine(Home, "policy.bin");
    private static readonly string PasswordPath = Path.Combine(Home, "credential.bin");
    private static readonly string Halt = Path.Combine(Home, "STOP");
    private static readonly string Collector = Path.Combine(AppContext.BaseDirectory, "metaread.exe");
    private static readonly JsonSerializerOptions Json = new() { AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    private static readonly byte[] Purpose = "OpenCfDrive.Koofr.NativeLab/ledger/1"u8.ToArray();
    internal static string Hash(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));
    private static byte[] Entropy(Scope scope) => SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(scope));
    private static byte[] Protect(byte[] data, byte[] salt) => ProtectedData.Protect(data, salt, DataProtectionScope.CurrentUser);
    private static byte[] Open(string file, byte[] salt) => ProtectedData.Unprotect(File.ReadAllBytes(file), salt, DataProtectionScope.CurrentUser);

    private static void SaveFile(string path, byte[] payload)
    {
        string next = path + "." + Guid.NewGuid().ToString("N");
        using (var file = new FileStream(next, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            file.Write(payload);
            file.Flush(true);
        }
        File.Move(next, path, true);
    }

    private static void Save(Ledger ledger) =>
        SaveFile(LedgerPath, Protect(JsonSerializer.SerializeToUtf8Bytes(ledger), Purpose));

    private static Ledger Load()
    {
        var ledger = JsonSerializer.Deserialize<Ledger>(Open(LedgerPath, Purpose), Json)!;
        ledger.Scope.Validate();
        if (ledger.Digest != ledger.Scope.Digest(ledger.Image)) throw new InvalidDataException();
        return ledger;
    }

    private static FileStream Lock() => new(Path.Combine(Home, "exclusive"), FileMode.OpenOrCreate,
        FileAccess.ReadWrite, FileShare.None);

    private static FileStream OpenImage(string expected, string? path = null)
    {
        var file = new FileStream(path ?? Collector, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (Convert.ToHexStringLower(SHA256.HashData(file)) == expected) return file;
        file.Dispose();
        throw new InvalidDataException();
    }

    private static void Prepare(string expected)
    {
        using var image = OpenImage(expected);
        using var held = Lock();
        var scope = JsonSerializer.Deserialize<Scope>(Console.OpenStandardInput(), Json)!;
        scope.Validate();
        var ledger = File.Exists(LedgerPath) ? Load() :
            !File.Exists(PasswordPath) ? new Ledger(scope, expected, scope.Digest(expected), "empty", [], []) :
                throw new InvalidOperationException();
        if (scope != ledger.Scope || ledger.State == "pending") throw new InvalidOperationException();
        bool fixedBuild = expected != ledger.Image && ledger.State is "protocol" or "listing" or "object";
        Save(ledger with { Image = expected, Digest = scope.Digest(expected),
            State = fixedBuild ? "ready" : ledger.State });
        Console.WriteLine("Scope and image pinned. Offline.");
    }

    private static void Enroll()
    {
        ApplicationConfiguration.Initialize();
        var policy = Load();
        string? StopId() => Stopped() ? Hash(File.ReadAllBytes(Halt)) : null;
        var originalStop = StopId();
        using var image = OpenImage(policy.Image);
        using var form = new Form { Text = "OpenCfDrive  |  Native Lab", StartPosition = FormStartPosition.CenterScreen,
            ClientSize = new Size(536, 276), AutoScaleMode = AutoScaleMode.Dpi, Font = new Font("Segoe UI", 10),
            MaximizeBox = false, FormBorderStyle = FormBorderStyle.FixedDialog };
        var label = new Label { Left = 24, Top = 20, Width = 488, Height = 89, Text =
            "Dedicated Koofr App Password\r\nOnly for the fixed six metadata requests on the existing sample. " +
            "Saved with Windows user encryption. Saving sends no request. Never enter the main account password." };
        var password = new TextBox { UseSystemPasswordChar = true, Left = 24, Top = 119, Width = 485,
            MaxLength = 512, AccessibleName = "Dedicated App Password" };
        var save = new Button { Text = "Save and enable", Left = 24, Top = 173, Width = 150, Height = 40 };
        var remove = new Button { Text = "Stop and forget", Left = 191, Top = 173, Width = 157, Height = 40 };
        var cancel = new Button { Text = "Cancel", Left = 365, Top = 173, Width = 144, Height = 40,
            DialogResult = DialogResult.Cancel };
        var notice = new Label { Left = 24, Top = 228, Width = 488, Text = "Local removal does not revoke the password at Koofr." };
        form.Controls.AddRange([label, password, save, remove, cancel, notice]);
        form.CancelButton = cancel;
        save.Click += (_, _) =>
        {
            try
            {
                using var held = Lock();
                var current = Load();
                if (policy.Digest != current.Digest || originalStop != StopId() ||
                    current.Reservations.Length != policy.Reservations.Length || current.State == "scope" ||
                    (current.State == "pending" && originalStop == null) ||
                    password.TextLength == 0 || password.Text.Any(char.IsControl)) throw new InvalidOperationException();
                var data = Encoding.UTF8.GetBytes(password.Text);
                password.Clear();
                try
                {
                    if (data.Length > 1024) throw new InvalidDataException();
                    SaveFile(PasswordPath, Protect(data, Entropy(current.Scope)));
                }
                finally { CryptographicOperations.ZeroMemory(data); }
                if (current.State == "pending")
                    current = current with { Audit = [.. current.Audit, $"{current.Reservations[^1]} {current.Image} interrupted"] };
                Save(current with { State = "ready" });
                if (originalStop != null && StopId() == originalStop) File.Delete(Halt);
                form.Close();
            }
            catch { password.Clear(); notice.Text = "Not enabled. Check the local policy or busy status."; }
        };
        remove.Click += (_, _) =>
        {
            try { Stop(true); form.Close(); }
            catch { notice.Text = "Check stop status. Retry local removal when idle."; }
        };
        Application.Run(form);
    }

    private static void Stop(bool forget)
    {
        SaveFile(Halt, RandomNumberGenerator.GetBytes(32));
        if (!forget) return;
        using var held = Lock();
        File.Delete(PasswordPath);
        var ledger = Load();
        if (ledger.State is not ("pending" or "scope")) Save(ledger with { State = "empty" });
    }

    private static bool Stopped()
    {
        try { _ = File.GetAttributes(Halt); return true; }
        catch (FileNotFoundException) { return false; }
    }

    private static async Task<int> ReadOnce(string pin)
    {
        using var held = Lock();
        var policy = Load();
        if (Stopped() || policy.Image != pin || !File.Exists(PasswordPath)) throw new InvalidOperationException();
        using var image = OpenImage(pin);
        var bound = policy.Scope;
        var queued = policy.Reserve(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        Save(queued);
        var (line, exit) = await Exchange(Collector, "--authorized-metadata", bound, policy.Digest);
        Save(queued.Settle(line, exit));
        Console.WriteLine(line);
        return exit;
    }

    private static async Task<(string Output, int Exit)> Exchange(string file, string mode, Scope? bound, string digest,
        Process? parent = null, string? credentialPin = null)
    {
        if (bound == null && (mode != "--offline-provider" || parent == null)) throw new InvalidOperationException();
        var start = new ProcessStartInfo(file, mode)
        {
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardError = true, RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false, true),
            StandardOutputEncoding = new UTF8Encoding(false, true)
        };
        start.Environment.Clear();
        start.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        start.Environment["GOTRACEBACK"] = "none";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(70));
        var token = timeout.Token;
        using var child = Process.Start(start) ?? throw new InvalidOperationException();
        try
        {
            if (bound == null) child.StandardInput.Close();
            else
            {
                using var held = credentialPin == null ? null : OpenImage(credentialPin, PasswordPath);
                var password = Open(PasswordPath, Entropy(bound));
                var data = new byte[4096];
                try
                {
                    using var wire = new MemoryStream(data, writable: true);
                    using var json = new Utf8JsonWriter(wire);
                    json.WriteStartObject();
                    json.WriteString("user", bound.user);
                    json.WriteString("mount", bound.mount);
                    json.WriteString("email", bound.email);
                    json.WriteString("root", bound.root);
                    json.WriteString("scope", digest);
                    json.WriteString("password"u8, password.AsSpan());
                    json.WriteEndObject();
                    json.Flush();
                    if (Stopped() || parent?.HasExited == true) throw new InvalidOperationException();
                    await child.StandardInput.BaseStream.WriteAsync(data.AsMemory(0, checked((int)wire.Position)), token);
                    child.StandardInput.Close();
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(password);
                    CryptographicOperations.ZeroMemory(data);
                }
            }
            var errors = child.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            var output = child.StandardOutput.ReadToEndAsync(token);
            while (!child.HasExited)
            {
                if (parent?.HasExited == true || bound != null && Stopped()) throw new InvalidOperationException();
                await Task.Delay(150, token);
            }
            await errors;
            var line = await output;
            return (parent == null ? line.TrimEnd('\n', '\r') : line, child.ExitCode);
        }
        finally
        {
            if (!child.HasExited) { child.Kill(); child.WaitForExit(); }
        }
    }

    private static void Check()
    {
        var id = Guid.NewGuid().ToString();
        var root = "/ocfd-lab-" + new string('b', 32);
        var s = new Scope("lab@example.invalid", id, id, Guid.NewGuid().ToString(), root, root + "/catalog",
            "device", "Koofr", "hosted", true, true, false, 1003, 12021);
        var key = Entropy(s);
        var cipher = Protect("synthetic"u8.ToArray(), key);
        if (!ProtectedData.Unprotect(cipher, key, DataProtectionScope.CurrentUser).AsSpan().SequenceEqual("synthetic"u8))
            throw new InvalidDataException();
        cipher[^1] ^= 1;
        try { ProtectedData.Unprotect(cipher, key, DataProtectionScope.CurrentUser); throw new Exception(); }
        catch (CryptographicException) { }
        var start = new Ledger(s, "image", s.Digest("image"), "ready", [], []);
        void Refuse(Action a)
        {
            try { a(); }
            catch (Exception e) when (e is InvalidOperationException or InvalidDataException) { return; }
            throw new Exception();
        }
        var pending = start.Reserve(10);
        Refuse(() => pending.Reserve(11));
        Refuse(() => (start with { Image = "other" }).Reserve(11));
        Refuse(() => (start with { Scope = s with { shared = true } }).Reserve(11));
        Refuse(() => (start with { Reservations = [1,2,3,4] }).Reserve(11));
        Refuse(() => (start with { Reservations = Enumerable.Repeat(1L,24).ToArray() }).Reserve(99999));
        Refuse(() => pending.Settle("raw output",1));
        const string ok = "result=ok requests=6 bytes=100 empty=target original=server field=none";
        Refuse(() => pending.Settle(ok.Replace("6","5"),0));
        Refuse(() => pending.Settle(ok,1));
        Refuse(() => pending.Settle(ok.Replace("ok","auth"),1).Reserve(11));
        var next = pending.Settle(ok,0).Reserve(11);
        if (next.Audit.Length != 1 || next.Reservations.Length != 2) throw new Exception();
        CheckRange(start, Refuse);
        CheckProvider(start, Refuse);
        Console.WriteLine("Offline protection, state transitions, audit and budgets passed.");
    }

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args is ["--check"]) { Check(); return 0; }
            if (args is ["--provide-fixture"]) return Provide(null).GetAwaiter().GetResult();
            if (args.Length == 0) { Console.WriteLine("Offline. No collector started."); return 0; }
            if (Directory.CreateDirectory(Home).Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                Directory.EnumerateFileSystemEntries(Home).Any(f => File.GetAttributes(f).HasFlag(FileAttributes.ReparsePoint)))
                throw new IOException();
            var pin = typeof(Vault).Assembly.GetCustomAttributesData()
                .Single(x => x.AttributeType == typeof(System.Reflection.AssemblyMetadataAttribute) &&
                    (string?)x.ConstructorArguments[0].Value == "CollectorDigest").ConstructorArguments[1].Value as string;
            if (args is ["--stop"]) { Stop(false); return 0; }
            if (args is ["--forget"]) { Stop(true); return 0; }
            if (pin == null || !Regex.IsMatch(pin, "^[a-f0-9]{64}$")) throw new InvalidOperationException();
            if (args is ["--prepare-provider"]) { PrepareProvider(pin); return 0; }
            if (args is ["--provide"]) return Provide(pin).GetAwaiter().GetResult();
            if (args is ["--prepare-range" or "--probe" or "--series"])
                return RangeCommand(pin, args[0]).GetAwaiter().GetResult();
            if (args is ["--prepare"]) { Prepare(pin); return 0; }
            if (args is ["--manage"] && Load().Image == pin) { Enroll(); return 0; }
            if (args is ["--status"])
            {
                var ledger = Load();
                Console.WriteLine("state={0} reservations={1} audited={2}",
                    Stopped() ? "stopped" : ledger.State, ledger.Reservations.Length, ledger.Audit.Length);
                return 0;
            }
            if (args is ["--metadata"]) return ReadOnce(pin).GetAwaiter().GetResult();
            return 2;
        }
        catch
        {
            if (args is ["--provide" or "--provide-fixture"])
                Console.Error.WriteLine("Local protection stopped. No automatic retry.");
            else Console.WriteLine("Local protection stopped. No automatic retry.");
            return 3;
        }
    }
}

using System.Net.Mail;
using System.Security.Cryptography;
using System.Text.Json;

internal static class Program
{
    private const string Target = "OpenCfDrive.Koofr.NativeWriteLab";
    private static readonly byte[] Purpose = "OpenCfDrive.Koofr.NativeWriteLab/staged/v1"u8.ToArray();
    private sealed record Candidate(string Email, string Secret, string ProposedRoot, bool Authorized)
    {
        public override string ToString() => "Pending enrollment";
    }

    private static byte[] Seal(string email, string password)
    {
        if (!MailAddress.TryCreate(email, out var address) || address.Address != email ||
            email.Length > 254 || email.Any(char.IsControl) || password.Length is < 8 or > 512 ||
            password.Any(char.IsControl)) throw new InvalidDataException();
        var entry = new Candidate(email, password, "/ocfd-lab-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)), false);
        var plain = JsonSerializer.SerializeToUtf8Bytes(entry);
        try
        {
            var cipher = ProtectedData.Protect(plain, Purpose, DataProtectionScope.CurrentUser);
            var decoded = ProtectedData.Unprotect(cipher, Purpose, DataProtectionScope.CurrentUser);
            try
            {
                if (!CryptographicOperations.FixedTimeEquals(decoded, plain)) throw new InvalidDataException();
                return cipher;
            }
            finally { CryptographicOperations.ZeroMemory(decoded); }
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private static void Save(string directory, byte[] sealedBytes)
    {
        Directory.CreateDirectory(directory);
        for (DirectoryInfo? at = new(directory); at != null; at = at.Parent)
            if ((at.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException();
        using var output = new FileStream(Path.Combine(directory, "pending.dpapi"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        output.Write(sealedBytes);
        output.Flush(true);
    }

    private static int Test()
    {
        var cipher = Seal("lab@example.invalid", "fixture-only");
        var decoded = ProtectedData.Unprotect(cipher, Purpose, DataProtectionScope.CurrentUser);
        var entry = JsonSerializer.Deserialize<Candidate>(decoded)!;
        if (entry.Authorized || entry.ProposedRoot.Length != 42 || entry.Secret != "fixture-only") return 1;
        cipher[^1] ^= 1;
        try { ProtectedData.Unprotect(cipher, Purpose, DataProtectionScope.CurrentUser); return 1; }
        catch (CryptographicException) { }
        var dir = Directory.CreateTempSubdirectory("write-enrollment-");
        try
        {
            Save(dir.FullName, Seal("lab@example.invalid", "fixture-only"));
            try { Save(dir.FullName, cipher); return 1; }
            catch (IOException) { }
            return 0;
        }
        finally
        {
            File.Delete(Path.Combine(dir.FullName, "pending.dpapi"));
            dir.Delete();
        }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args is ["--self-test"]) return Test();
            if (args.Length != 0) return 2;
            ApplicationConfiguration.Initialize();
            using var window = new Form { Text = "Write lab · Offline enrollment", AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink, StartPosition = FormStartPosition.CenterScreen,
                MaximizeBox = false, AutoScaleMode = AutoScaleMode.Dpi };
            var panel = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Padding = new Padding(20) };
            var email = new TextBox { Width = 440, MaxLength = 254, PlaceholderText = "New test account email" };
            var password = new TextBox { Width = 440, MaxLength = 512, UseSystemPasswordChar = true,
                PlaceholderText = "Dedicated app password" };
            var confirm = new CheckBox { AutoSize = true, Text = "This is a new empty account without shares or external mounts." };
            var save = new Button { AutoSize = true, Text = "Save pending enrollment", Enabled = false };
            confirm.CheckedChanged += (_, _) => save.Enabled = confirm.Checked;
            save.Click += (_, _) =>
            {
                try
                {
                    var basePath = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    if (!confirm.Checked || !Path.IsPathFullyQualified(basePath)) throw new IOException();
                    Save(Path.Combine(basePath, Target), Seal(email.Text, password.Text));
                    MessageBox.Show(window, "Saved locally. No network access or permission to write.");
                    window.Close();
                }
                catch { MessageBox.Show(window, "Not saved. Check input or an existing enrollment. No overwrite attempted."); }
                finally { password.Clear(); }
            };
            panel.Controls.AddRange([new Label { Text = "Never use your regular account. This step only stores a candidate.", AutoSize = true }, email, password, confirm, save]);
            window.Controls.Add(panel);
            Application.Run(window);
            return 0;
        }
        catch { return 1; }
    }
}

using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args.Length != 0 || !Environment.UserInteractive ||
                !new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator)) return 1;
            string home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"OpenCfDrive.Inspection29");
            if (!string.Equals(Environment.ProcessPath,Path.Combine(home,"Enroll","InspectionEnroll.exe"),StringComparison.OrdinalIgnoreCase))
                return 1;
            var key = Path.Combine(home,"Private","public.der");
            var box = Path.Combine(home,"Vault","secret");
            var scope = Path.Combine(home,"scope.json");
            using var doc = JsonDocument.Parse(File.ReadAllBytes(scope));
            var policy = doc.RootElement;
            if (policy.GetProperty("Fixture").GetBoolean() || File.Exists(box) ||
                File.Exists(Path.Combine(home,"revoked")) || !File.Exists(Path.Combine(home,"initialized"))) return 1;

            using var rsa = RSA.Create();
            var pub = File.ReadAllBytes(key);
            rsa.ImportSubjectPublicKeyInfo(pub,out var n);
            if (pub.Length!=n || rsa.KeySize!=3072) return 1;

            ApplicationConfiguration.Initialize();
            using var window = new Form { Text="Native Inspection • Dedicated test account", AutoSize=true,
                AutoSizeMode=AutoSizeMode.GrowAndShrink, StartPosition=FormStartPosition.CenterScreen,
                MaximizeBox=false, MinimizeBox=false, Font=new Font("Segoe UI",10), Padding=new(20) };
            var layout = new FlowLayoutPanel { AutoSize=true, FlowDirection=FlowDirection.TopDown };
            layout.Controls.Add(new Label { AutoSize=true,Text="Enter a NEW test account app password.\nNever use a primary account or a sign-in password.\nOnly the metadata service can open this envelope." });
            var input = new TextBox { UseSystemPasswordChar=true, MaxLength=256, Width=450, AccessibleName="Dedicated app password" };
            var accept = new Button { Text="Protect for this service", AutoSize=true, Enabled=false, DialogResult=DialogResult.OK };
            var cancel = new Button { Text="Cancel", AutoSize=true, DialogResult=DialogResult.Cancel };
            input.TextChanged+=(_,_)=>accept.Enabled=input.TextLength>=8;
            layout.Controls.Add(input);
            layout.Controls.Add(accept);
            layout.Controls.Add(cancel);
            window.Controls.Add(layout);
            window.CancelButton=cancel;
            if (window.ShowDialog()!=DialogResult.OK) return 2;
            byte[] secret=Encoding.UTF8.GetBytes(input.Text);
            input.Clear();
            try
            {
                if (secret.Length is <8 or >256 || secret.Any(b=>b<32) ||
                    policy.GetProperty("Until").GetInt64()<=DateTimeOffset.UtcNow.ToUnixTimeSeconds() ||
                    !pub.SequenceEqual(File.ReadAllBytes(key))) return 1;
                using var file = new FileStream(box,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                file.Write(rsa.Encrypt(secret,RSAEncryptionPadding.OaepSHA256));
                file.Flush(true);
                return 0;
            }
            finally { CryptographicOperations.ZeroMemory(secret); }
        }
        catch { return 1; }
    }
}

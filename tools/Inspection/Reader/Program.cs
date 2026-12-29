using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Net.Sockets;
using OpenCfDrive.Core.Migration;

internal static class Program
{
    [DllImport("kernel32.dll")]
    private static extern bool SetProcessMitigationPolicy(int kind, ref uint value, int length);

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
#if !MANAGED
            if (args is ["--scale", "100000" or "1000000"])
            {
                Scan.Scale(int.Parse(args[1]));
                return 0;
            }
#endif
            var scope = Scope.Load(false);
            if (!scope.Portable)
            {
                uint block = 1;
                if (!SetProcessMitigationPolicy(13, ref block, 4)) return 6;
            }
#if DEPLOYMENT_CHECK
            if (args is ["--control"] && !scope.Portable && scope.Image == null)
            {
                using var control = new Socket(SocketType.Stream, ProtocolType.Tcp);
                control.Connect("api.github.com",443);
                return 0;
            }
            if (args is ["--exercise"] && !scope.Portable && scope.Image == null)
            {
                using var report = new Report(Scan.NewFile(scope.Binding), default, true);
                Scan.Compare(scope, report, default).GetAwaiter().GetResult();
                if (scope.WitnessSid != null)
                {
                    if (!scope.Fixture || report.Page(1,"",0).Rows.Count != 1 ||
                        report.Page(4,"large",0).Rows.Count != 1) return 8;
                    foreach (var name in new[]{"Vault/grant.json","Vault/secret","Issuer/"+scope.Binding+".permit"})
                    {
                        try { File.ReadAllBytes(Path.Combine(Scope.Home,name)); return 13; }
                        catch (UnauthorizedAccessException) { }
                    }
                }
                else if (report.Page(1, "", 0).Rows.Count != 1 ||
                    report.Page(4, "nested", 99900).Rows.Count != 100 ||
                    report.Page(6, "", 0).Rows.Count != 3 ||
                    report.Page(5, "", 0).Rows.Count != 1) return 8;
                foreach (var path in new[] { Scope.Policy, Path.Combine(Scope.Home,"Host","InspectionHost.exe"),
                    Path.Combine(Scope.Home,"Issuer",scope.Binding+".permit"),
                    Path.Combine(Scope.Home,scope.WitnessSid == null ? "Private" : "Challenges",scope.Binding+".used") })
                {
                    try { using var output = File.OpenWrite(path); return 9; }
                    catch (UnauthorizedAccessException) { }
                }
                try { File.ReadAllBytes(Path.Combine(Scope.Home,scope.WitnessSid == null ? "Private" : "Challenges",scope.Binding+".used")); return 10; }
                catch (UnauthorizedAccessException) { }
                try { Process.Start(new ProcessStartInfo("whoami.exe") {UseShellExecute=false}); return 11; }
                catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode is 5 or 367 or 1260) { }
                using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                try { socket.Connect("api.github.com",443); return 12; }
                catch (SocketException e) when (e.SocketErrorCode == SocketError.AccessDenied) { }
                return 0;
            }
#endif
#if MANAGED
            // Explicit, unattended consumption of a single operator-delegated
            // test-account grant. The issuer and broker still validate every run.
            if (args is ["--observe-approved"] && !scope.Fixture && scope.WitnessSid != null)
            {
                ApplicationConfiguration.Initialize();
                using var once = new InspectionWindow(scope,true);
                Application.Run(once);
                return once.Result;
            }
#endif
            if (args.Length > 0 && args is not ["--capture"]) return 2;
            if (args.Length == 1)
            {
                if (!scope.Portable) return 2;
                var permit = Path.Combine(Scope.Home, "Private", scope.Binding + ".capture");
                File.Move(permit, permit + ".spent");
            }
            ApplicationConfiguration.Initialize();
            using var window = new InspectionWindow(scope, args.Length == 1);
            Application.Run(window);
            return window.Result;
        }
        catch (Exception e)
        {
            if (args.Length == 0)
                MessageBox.Show("Inspection unavailable. Check the approved pair, expiry and deployment.", "Native Inspection");
            else
                File.AppendAllText(Path.Combine(Scan.Reports,"failure.txt"), e.GetBaseException().GetType().Name + " " + e.GetBaseException().HResult.ToString("X8") + " " + e.GetBaseException().TargetSite?.Name + Environment.NewLine);
            return 1;
        }
    }
}

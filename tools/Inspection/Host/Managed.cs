#if MANAGED
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text.Json;

internal sealed class InspectionService : ServiceBase
{
    internal const string Host = "OCFDInspection29";
    internal const string Authority = "OCFDInspectionIssuer29";
    private readonly CancellationTokenSource stopping = new();
    private readonly bool witness;
    private InspectionService(bool issue)
    {
        witness = issue;
        ServiceName = issue ? Authority : Host;
        AutoLog = false;
    }
    static int Main(string[] args)
    {
        if (args is not (["broker"] or ["issuer"])) return 2;
        Run(new InspectionService(args[0] == "issuer"));
        return 0;
    }
    protected override void OnStop() => stopping.Cancel();
    protected override void OnStart(string[] args)
    {
        if (args.Length != 0) throw new UnauthorizedAccessException();
        stopping.CancelAfter(TimeSpan.FromMinutes(20));
        _ = Task.Run(async () =>
        {
            try
            {
                var scope = Scope.Load(true,witness);
                if (witness) Issue(scope);
                else if (File.Exists(Path.Combine(Scope.Home,"initialize"))) Envelope.Initialize();
                else await Serve(scope,stopping.Token);
            }
            catch (Exception e)
            {
                ExitCode = 5;
                try
                {
                    var code = e.GetBaseException();
                    var origin = new System.Diagnostics.StackTrace(code,true).GetFrames().FirstOrDefault(f =>
                        f.GetMethod()?.Module == typeof(InspectionService).Module);
                    File.AppendAllText(Path.Combine(Scope.Home,witness?"Issuer":"Private","failure.txt"),
                        $"{code.GetType().Name} {code.HResult:X8} {origin?.GetMethod()?.Name} {origin?.GetFileLineNumber()}\n");
                }
                catch { /* Fail closed even if the diagnostic sink is unavailable. */ }
            }
            finally { Stop(); }
        });
    }
    private static string Used(Scope s) => Path.Combine(Scope.Home,"Challenges",s.Binding+".used");
    private static string Permit(Scope s) => Path.Combine(Scope.Home,"Issuer",s.Binding+".permit");
    internal static void WriteOnce(string path, byte[] bytes)
    {
        using var file = new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        file.Write(bytes);
        file.Flush(true);
    }
    private static byte[] Proof(Scope s, byte[] nonce) =>
        SHA256.HashData([..nonce,..Convert.FromHexString(Scope.Hash(Scope.Policy)),..Convert.FromHexString(s.GrantHash!)]);
    private static void Issue(Scope s)
    {
        if (File.Exists(Path.Combine(Scope.Home,"revoked")) || File.Exists(Permit(s)) ||
            File.GetAttributes(Used(s)).HasFlag(FileAttributes.ReparsePoint)) throw new UnauthorizedAccessException();
        using var file = File.OpenRead(Used(s));
        var nonce = new byte[32];
        file.ReadExactly(nonce);
        if (file.ReadByte() != -1) throw new InvalidDataException();
        // A crash before publication strands the ID permanently, including
        // across a rollback of all broker-owned data.
        string claim = Permit(s)+".claim";
        var proof = Proof(s,nonce);
        WriteOnce(claim,proof);
        WriteOnce(Permit(s)+".tmp",proof);
        File.Move(Permit(s)+".tmp",Permit(s));
    }

    private static async Task Serve(Scope s,CancellationToken stop)
    {
        s.Check(true);
        Peer.AllowQuery(s.ReaderSid);
        var acl = new PipeSecurity();
        acl.SetAccessRuleProtection(true,false);
        acl.SetOwner(new SecurityIdentifier(s.BrokerSid));
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid,null),
            PipeAccessRights.FullControl,AccessControlType.Deny));
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(s.BrokerSid),PipeAccessRights.FullControl,AccessControlType.Allow));
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(s.ReaderSid),PipeAccessRights.ReadWrite,AccessControlType.Allow));
        using var pipe = NamedPipeServerStreamAcl.Create(s.Pipe,PipeDirection.InOut,1,
            PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.FirstPipeInstance,8192,8192,acl);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        await pipe.WaitForConnectionAsync(timeout.Token);
        long connected = DateTime.UtcNow.ToFileTimeUtc();
        if (!Scope.GetNamedPipeClientProcessId(pipe.SafePipeHandle,out uint id)) throw new UnauthorizedAccessException();
        using var process = Peer.Verify(s,id,false,connected);
        byte[] nonce = RandomNumberGenerator.GetBytes(32);
        await Scope.Send(pipe,nonce,timeout.Token);
        var request = await Scope.Receive(pipe,timeout.Token);
        string? sid = null;
        pipe.RunAsClient(() => sid = Scope.Sid);
        if (sid != s.ReaderSid || !request.SequenceEqual(new byte[]{1}.Concat(nonce))) throw new UnauthorizedAccessException();
        s.Check(true);
        WriteOnce(Used(s),nonce);
        if (File.Exists(Permit(s)) || File.Exists(Permit(s)+".claim")) throw new UnauthorizedAccessException();
        using var control = new ServiceController(Authority);
        control.Start();
        // Wait on issuance completion, not a negative File.Exists probe.
        // Access denied and missing publications must remain distinguishable.
        do
        {
            timeout.Token.ThrowIfCancellationRequested();
            control.Refresh();
            if (control.Status == ServiceControllerStatus.Stopped) break;
            await Task.Delay(100,timeout.Token);
        } while (true);
        timeout.Token.ThrowIfCancellationRequested();
        var proof = Proof(s,nonce);
        void Check()
        {
            stop.ThrowIfCancellationRequested();
            s.Check(true);
            if (!File.ReadAllBytes(Permit(s)).SequenceEqual(proof)) throw new UnauthorizedAccessException();
        }
        Check();
        using var disconnected = CancellationTokenSource.CreateLinkedTokenSource(stop);
        // A second request, EOF, or a transport failure closes the network window.
        var monitor = Monitor();
        async Task Monitor()
        {
            try { await pipe.ReadExactlyAsync(new byte[1],disconnected.Token); }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
            finally { await disconnected.CancelAsync(); }
        }
        try
        {
            var token = disconnected.Token;
            var result = await Metadata.Scan(s,Check,m=>Scope.Send(pipe,JsonSerializer.SerializeToUtf8Bytes(m),token),token);
            Check();
            await Scope.Send(pipe,JsonSerializer.SerializeToUtf8Bytes(result),token);
            await monitor.WaitAsync(TimeSpan.FromSeconds(10),stop);
        }
        finally { disconnected.Cancel(); await monitor; }
    }
}
#endif

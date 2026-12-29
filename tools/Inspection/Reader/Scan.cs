using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;

internal static class Scan
{
    internal static string Reports => Path.Combine(Scope.Home,"Reports");
    internal static string NewFile(string binding,bool nested=false) => Path.Combine(Reports,
        $"scan-{binding}-{(nested ? "child" : "root")}-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.db");
    internal static async Task Compare(Scope scope, Report report, CancellationToken token, bool nested = false)
    {
        scope.Check(false);
        string prefix = "";
        if (nested)
        {
            if (scope.Subfolder == null || scope.SubfolderId == null ||
                !OpenCfDrive.Core.Migration.MigrationPreflight.ValidName(scope.Subfolder)) throw new IOException();
            prefix = scope.Subfolder + "/";
            using var parent = new OpenCfDrive.Core.Migration.LocalInventory(scope.Root,null);
            Report.VerifyRoot(scope);
            report.Scan(scope with { Root=Path.Combine(scope.Root,scope.Subfolder), VolumeId=scope.SubfolderId });
        }
        else report.Scan(scope);
        scope.Check(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(scope.WitnessSid != null ? 20 : 4));
        var stop = timeout.Token;
#if MANAGED
        Peer.AllowQuery(scope.BrokerSid);
        using var control = new System.ServiceProcess.ServiceController("OCFDInspection29");
        control.Start();
#endif
        using var broker = scope.Portable ? Process.Start(new ProcessStartInfo(
            Path.Combine(Scope.Home,"Host","InspectionHost.exe"), Environment.ProcessId.ToString())
            { CreateNoWindow = true, UseShellExecute = false }) : null;
        using var pipe = new NamedPipeClientStream(".", scope.Pipe, PipeDirection.InOut, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification);
        await pipe.ConnectAsync(10000, stop);
        long connected = DateTime.UtcNow.ToFileTimeUtc();
        if (!Scope.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid) || pid == 0 ||
            (broker != null && pid != broker.Id)) throw new IOException();
        if (!scope.Portable && pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier))?.Value != scope.BrokerSid)
            throw new UnauthorizedAccessException();
#if MANAGED
        using var host = Peer.Verify(scope,pid,true,connected);
#endif
        byte[] nonce = await Scope.Receive(pipe,stop);
        if (nonce.Length != 32) throw new IOException();
        await Scope.Send(pipe, [1, ..nonce], stop);
        int count = 0, parents = 0;
        while (true)
        {
            byte[] frame = await Scope.Receive(pipe,stop);
            using var doc = JsonDocument.Parse(frame);
            if (doc.RootElement.TryGetProperty("Binding",out _))
            {
                var receipt = doc.Deserialize<Receipt>()!;
                if (receipt.Binding != scope.Binding || receipt.Count != count || receipt.Requests < 0 || nested && parents != 1 ||
                    (scope.Image != null || scope.WitnessSid != null) && (receipt.Requests == 0 || receipt.Remaining < 500) ||
                    scope.WitnessSid != null && receipt.Requests > scope.Limit) throw new IOException();
                scope.Check(false);
                report.Compare(receipt);
                return;
            }
            if (++count > 2_000_000) throw new InvalidDataException();
            var item = doc.Deserialize<Member>()!;
            if (nested && item.Dir && item.Path == scope.Subfolder && !item.Restricted) parents++;
            if (item.Path.StartsWith(prefix,StringComparison.Ordinal))
                report.Add(item with { Path=item.Path[prefix.Length..] }, true);
        }
    }

    internal static void Scale(int count)
    {
        var timer = Stopwatch.StartNew();
        var data = Path.Combine(Reports, $"scale-{Guid.NewGuid():N}.db");
        using (var report = new Report(data,default,true))
        {
            for (int i=0; i<count; ++i)
            {
                var m = new Member($"Branch-{i/1000:D4}/Subfolder/文档-{i:D7}",false,64L<<20,i,
                    "900150983cd24fb0d6963f7d28e17f72",false);
                report.Add(m,true);
                report.Add(m,false);
            }
            report.Compare(new Receipt("",count,0,0));
        }
        long elapsed = timer.ElapsedMilliseconds;
        using var read = new Report(data,default,false);
        if (read.Page(1,"",count-100).Rows.Count != 100 || read.Page(2,"",0).Rows.Count != 0)
            throw new InvalidDataException();
        long page = timer.ElapsedMilliseconds;
        if (read.Page(1,$"文档-{count-1:D7}",0).Rows.Count != 1) throw new InvalidDataException();
        var total = timer.ElapsedMilliseconds;
        var result = new {count, buildMs=elapsed, pageWithNegativeFilterMs=page-elapsed, searchMs=total-page,
            database=new FileInfo(data).Length, peak=Process.GetCurrentProcess().PeakWorkingSet64};
        File.AppendAllText(Path.Combine(Reports,"scale.ndjson"), JsonSerializer.Serialize(result)+Environment.NewLine);
    }
}

#if !MANAGED
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        try
        {
            Scope s = Scope.Load(true);
            s.Check(true);
            string state = Path.Combine(Scope.Home, "Private");
            using var timer = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            var stop = timer.Token;
            var acl = new PipeSecurity();
            acl.SetAccessRuleProtection(true, false);
            acl.SetOwner(new SecurityIdentifier(s.BrokerSid));
            acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                PipeAccessRights.FullControl, AccessControlType.Deny));
            acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(s.BrokerSid),
                PipeAccessRights.FullControl, AccessControlType.Allow));
            acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(s.ReaderSid),
                PipeAccessRights.ReadWrite, AccessControlType.Allow));
            using var pipe = NamedPipeServerStreamAcl.Create(s.Pipe, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance,
                8192, 8192, acl);
            var nonce = RandomNumberGenerator.GetBytes(32);
            await pipe.WaitForConnectionAsync(stop);
            await Scope.Send(pipe, nonce, stop);
            var request = await Scope.Receive(pipe, stop);
            string? peer = null;
            pipe.RunAsClient(() => peer = Scope.Sid);
            if (peer != s.ReaderSid || !Scope.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid) ||
                pid == 0 || (s.Portable ? args.Length != 1 || args[0] != pid.ToString() : args.Length != 0) ||
                !request.SequenceEqual(new byte[] { 1 }.Concat(nonce))) return 2;
            s.Check(true);

            // Installed grants are single-use, including a crash after consuming one.
            // Portable sessions have a separate sealed cumulative budget in the adapter.
            using var ticket = new FileStream(Path.Combine(state, s.Binding +
                (s.Portable ? Convert.ToHexString(nonce) : "") + ".used"), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            ticket.Write(nonce);
            ticket.Flush(true);
            if (!s.Portable)
            {
                // Independent issuer commits at most one fresh host nonce per grant.
                // An old permit cannot serve a restarted or rolled-back host.
                var permit = Path.Combine(Scope.Home, "Issuer", s.Binding + ".permit");
                using var window = CancellationTokenSource.CreateLinkedTokenSource(stop);
                window.CancelAfter(TimeSpan.FromSeconds(30));
                while (!File.Exists(permit)) await Task.Delay(100, window.Token);
                if (!File.ReadAllBytes(permit).SequenceEqual(nonce)) return 7;
                s.Check(true);
            }
#if OFFLINE_INSPECTION
            // A local manifest only. Neither an adapter image nor a network
            // transport is compiled into this target.
            int sent = 0;
            var sample = Path.Combine(Scope.Home, "inventory.jsonl");
            if ((File.GetAttributes(sample) & FileAttributes.ReparsePoint) != 0) return 3;
            using var input = File.OpenRead(sample);
            if (input.Length > 8 << 20) return 3;
            using var reader = new StreamReader(input);
            while (await reader.ReadLineAsync(stop) is { } line)
            {
                if (++sent > 20000 || line.Length > 16384) return 3;
                if (sent % 256 == 0) s.Check(true);
                var item = JsonSerializer.Deserialize<Member>(line) ?? throw new InvalidDataException();
                await Scope.Send(pipe, JsonSerializer.SerializeToUtf8Bytes(item), stop);
            }
            s.Check(true);
            await Scope.Send(pipe, JsonSerializer.SerializeToUtf8Bytes(new Receipt(s.Binding, sent, 0, 0)), stop);
            return 0;
#else
            if (s.Image == null)
            {
                if (s.Portable) return 3;
                // Disposable installation exercise. No account or network transport.
                var canary = ProtectedData.Protect(RandomNumberGenerator.GetBytes(32), null, DataProtectionScope.CurrentUser);
                File.WriteAllBytes(Path.Combine(state, "canary"), canary);
                const string digest = "900150983cd24fb0d6963f7d28e17f72";
                int sent = 0;
                async Task Emit(Member item)
                {
                    if (sent % 512 == 0) s.Check(true);
                    await Scope.Send(pipe, JsonSerializer.SerializeToUtf8Bytes(item), stop);
                    sent++;
                }
                await Emit(new Member("example.txt", false, 3, 1, digest, false));
                await Emit(new Member("Folder", true, 0, 1, "", false));
                await Emit(new Member("folder", true, 0, 1, "", false));
                await Emit(new Member("Folder/file", false, 3, 1, digest, false));
                await Emit(new Member("cafe\u0301", false, 3, 1, digest, false));
                await Emit(new Member("caf\u00e9", false, 3, 1, digest, false));
                await Emit(new Member("unknown", false, 0, 1, "", false));
                for (int i = 0; i < 100000; i++)
                    await Emit(new Member($"nested/{i/1024:D4}/{i:D8}", false, 64L<<20, 1, digest, false));
                s.Check(true);
                await Scope.Send(pipe, JsonSerializer.SerializeToUtf8Bytes(new Receipt(s.Binding, sent, 0, 0)), stop);
                return 0;
            }

            var exe = s.Portable
                ? Path.Combine(Directory.GetParent(Scope.Home)!.FullName, "InspectionAuthority28", "metadata.exe")
                : Path.Combine(state, "metadata.exe");
            using var image = File.OpenRead(exe);
            if (Convert.ToHexString(SHA256.HashData(image)) != s.Image) return 4;
            using var process = Process.Start(new ProcessStartInfo(exe, "metadata")
            {
                UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(exe)!
            })!;
            // Drain the adapter even if the reader cancels. Its durable HTTP leases
            // must be accounted for before another scan can start.
            int count = 0;
            Receipt? last = null;
            bool disconnected = false;
            while (await process.StandardOutput.ReadLineAsync(stop) is { } line)
            {
                if (line.Length > 65536 || last != null) return 5;
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("Binding", out _))
                {
                    last = doc.Deserialize<Receipt>();
                    continue;
                }
                if (++count > 2_000_000) return 5;
                var member = doc.Deserialize<Member>()!;
                if (disconnected) continue;
                try { await Scope.Send(pipe, JsonSerializer.SerializeToUtf8Bytes(member), stop); }
                catch (IOException) { disconnected = true; }
            }
            await process.WaitForExitAsync(stop);
            s.Check(true);
            if (disconnected || process.ExitCode != 0 || last == null || last.Binding != s.Binding ||
                last.Count != count || last.Requests <= 0 || last.Remaining < 500) return 6;
            await Scope.Send(pipe, JsonSerializer.SerializeToUtf8Bytes(last), stop);
            return 0;
#endif
        }
        catch { return 1; }
    }
}
#endif

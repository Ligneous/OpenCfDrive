using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

// Grant just process identification to the other SID. Keep the kernel process
// handle alive across the exchange so a recycled PID cannot replace this peer.
internal static class Peer
{
    private const int Query = 0x1000;
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("advapi32.dll")] private static extern bool GetKernelObjectSecurity(IntPtr process, uint info, byte[] buffer, int size, out int used);
    [DllImport("advapi32.dll")] private static extern bool SetKernelObjectSecurity(IntPtr process, uint info, byte[] buffer);
    [DllImport("kernel32.dll")] private static extern SafeProcessHandle OpenProcess(int access, bool inherit, uint id);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, [Out] char[] name, ref int size);
    [DllImport("kernel32.dll")] private static extern bool GetProcessTimes(SafeProcessHandle p, out long created, out long exited, out long kernel, out long user);

    internal static void AllowQuery(string sid)
    {
        var p = GetCurrentProcess();
        var bytes = new byte[65536];
        if (!GetKernelObjectSecurity(p,4,bytes,bytes.Length,out _)) throw new UnauthorizedAccessException();
        var descriptor = new RawSecurityDescriptor(bytes,0);
        var acl = descriptor.DiscretionaryAcl ?? throw new UnauthorizedAccessException();
        acl.InsertAce(acl.Count,new CommonAce(AceFlags.None,AceQualifier.AccessAllowed,Query,new SecurityIdentifier(sid),false,null));
        descriptor.GetBinaryForm(bytes,0);
        if (!SetKernelObjectSecurity(p,4,bytes)) throw new UnauthorizedAccessException();
    }

    internal static SafeProcessHandle Verify(Scope s, uint id, bool broker, long connected)
    {
        var handle = OpenProcess(Query,false,id);
        var name = new char[32768];
        int n = name.Length;
        if (!handle.IsInvalid && QueryFullProcessImageNameW(handle,0,name,ref n) &&
            string.Equals(new string(name,0,n),s.Executable(broker),StringComparison.OrdinalIgnoreCase) &&
            GetProcessTimes(handle,out long created,out long exited,out _,out _) && created <= connected && exited == 0)
            return handle;
        handle.Dispose();
        throw new UnauthorizedAccessException();
    }
}

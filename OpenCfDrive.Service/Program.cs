using System.ComponentModel;
using System.Diagnostics;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Configuration;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Service;

if (OpenCfDrive.Core.ProductIdentity.IsCustom)
{
    if (args.Contains("--stop", StringComparer.OrdinalIgnoreCase))
    {
        StopOtherInstances();
        if (!args.Contains("--unregister", StringComparer.OrdinalIgnoreCase))
        {
            return 0;
        }
    }

    try
    {
        CustomLab.ValidateWorkspace(args.Contains("--unregister", StringComparer.OrdinalIgnoreCase));
    }
    catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
    {
        Console.Error.WriteLine(ex.Message);
        return 1;
    }
}

ConsoleOutput.Connect();

var syncRoot = DriveSettingsFile.Current().SyncRoot.Value;

// --stop: ends the other running copies of this same exe (the installer runs
// it before replacing or removing the files). Copies elsewhere are left alone.
if (!OpenCfDrive.Core.ProductIdentity.IsCustom && args.Contains("--stop", StringComparer.OrdinalIgnoreCase))
{
    var stopped = StopOtherInstances();
    Console.WriteLine($"Stopped {stopped} running instance(s).");
    if (!args.Contains("--unregister", StringComparer.OrdinalIgnoreCase))
    {
        return 0;
    }
}

if (args.Contains("--unregister", StringComparer.OrdinalIgnoreCase))
{
    var registrar = new SyncRootRegistrar();
    var result = registrar.Unregister(syncRoot);
    Console.WriteLine(result.Message);
    return result.Success ? 0 : 1;
}

// One provider per drive: a second start (the Start Menu shortcut clicked
// twice) would connect to the same sync root and upload everything twice.
// Owned, not just created: the app opens the mutex for a moment to see whether
// the drive's service runs, so its existence alone proves nothing. The wait
// covers such a moment.
using var instance = new Mutex(initiallyOwned: false, ServiceControl.InstanceMutexName(syncRoot));
bool firstInstance;
try
{
    firstInstance = instance.WaitOne(TimeSpan.FromSeconds(2));
}
catch (AbandonedMutexException)
{
    firstInstance = true; // the previous copy ended without releasing it
}

if (!firstInstance)
{
    Console.WriteLine($"OpenCfDrive is already running for '{syncRoot}'.");
    return 0;
}

var builder = Host.CreateApplicationBuilder(args);
var activity = new ActivityLog();
builder.Logging.AddProvider(activity);
builder.Services.AddSingleton(activity);
builder.Services.AddHostedService<SyncWorker>();

var host = builder.Build();
host.Run();
return 0;

static int StopOtherInstances()
{
    var self = Environment.ProcessPath;
    var stopped = 0;
    foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(self)))
    {
        using (process)
        {
            try
            {
                if (process.Id == Environment.ProcessId ||
                    !string.Equals(process.MainModule?.FileName, self, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                process.Kill();
                process.WaitForExit(10_000);
                stopped++;
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                // Another user's copy, or already gone.
            }
        }
    }

    return stopped;
}

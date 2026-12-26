#if NATIVE_DESKTOP
using OpenCfDrive.Core.Control;

namespace OpenCfDrive.Service;

// Only the NativeDesktopLab library can instantiate this session. No generic
// host defaults, settings, service registration or external control endpoint.
public interface INativeDesktopSession : IAsyncDisposable
{
    Task<string> Command(string command, CancellationToken token);
}

public sealed partial class SyncWorker
{
    private Func<INativeDesktopSession>? _open;
    private sealed class DesktopLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => default;
        public CancellationToken ApplicationStopping => default;
        public CancellationToken ApplicationStopped => default;
        public void StopApplication() { }
    }

    public static async Task<int> RunDesktopAsync(Func<INativeDesktopSession> open)
    {
        if (!Console.IsInputRedirected || !Console.IsOutputRedirected) return 2;
        using var owner = new EventWaitHandle(false, EventResetMode.ManualReset,
#if PORTABLE_CFAPI
            @"Local\OpenCfDrive-Native-CfLab-Worker-20", out var first);
#else
            @"Local\OpenCfDrive-Native-Synthetic-Worker-18", out var first);
#endif
        if (!first) return 3;
        Console.OutputEncoding = new System.Text.UTF8Encoding(false);
        using var log = new ActivityLog();
        using var worker = new SyncWorker(Microsoft.Extensions.Logging.Abstractions.NullLogger<SyncWorker>.Instance,
            log, new DesktopLifetime()) { _open = open };
        await worker.StartAsync(default);
        try { await (worker.ExecuteTask ?? throw new IOException()); }
        finally { await worker.StopAsync(default); }
        return 0;
    }

    private async Task RunNativeSessionAsync(CancellationToken stoppingToken)
    {
        await using var session = (_open ?? throw new IOException())();
        while (await Console.In.ReadLineAsync(stoppingToken) is { } command && command != "stop")
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
#if LIVE_LAB
            // The separate gate caps each observation at 150 seconds.
            // A refresh can need an inventory and a separate content proof.
            deadline.CancelAfter(TimeSpan.FromSeconds(300));
#else
            deadline.CancelAfter(TimeSpan.FromSeconds(40));
#endif
            string result;
            try
            {
                result = await session.Command(command, deadline.Token);
                if (result.StartsWith("Paused", StringComparison.Ordinal))
                    SetState((ServiceState.Failed, result));
                else if (command == "start" || command == "resume")
                    SetState((ServiceState.Syncing, result));
            }
            catch
            {
                // No request data, exception text or object paths on the wire.
                result = "Paused • Verification incomplete";
                SetState((ServiceState.Failed, result));
            }
            await Console.Out.WriteLineAsync(result);
            await Console.Out.FlushAsync();
        }
    }
}
#endif

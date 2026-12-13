using OpenCfDrive.Core.Configuration;
using OpenCfDrive.Core.Services;

namespace OpenCfDrive.App;

/// <summary>
/// OpenCfDrive.exe: the settings and status window, behind an icon in the
/// notification area. It configures and starts the sync service
/// (OpenCfDrive.Service.exe); the service does the syncing on its own.
/// </summary>
/// <remarks>
///   (no option)    shows the window; a second start shows the running copy's
///   --background   only the icon (the sign-in start)
///   --quit         closes the running copy (the installer, before an upgrade)
///   --uninstall    --quit, and no longer starts at sign-in (the uninstaller)
/// </remarks>
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (Core.ProductIdentity.IsCustom && !Has(args, "--quit") && !Has(args, "--uninstall"))
        {
            try
            {
                CustomLab.ValidateWorkspace();
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
            {
                MessageBox.Show(ex.Message, Core.ProductIdentity.Name, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }

        if (Has(args, "--quit") || Has(args, "--uninstall"))
        {
            SingleInstance.CloseRunningCopy(TimeSpan.FromSeconds(10));
            if (Has(args, "--uninstall"))
            {
                SignInStartup.Disable();
                WindowsNotifications.Unregister();
                if (!Core.ProductIdentity.IsCustom)
                {
                    RemoveDownloadedRclone();
                }
            }

            return 0;
        }

        using var instance = SingleInstance.TryClaim();
        if (instance is null)
        {
            SingleInstance.ShowRunningCopy();
            return 0;
        }

        ApplicationConfiguration.Initialize();

        // Light or dark as chosen in Settings; by default as Windows' app mode
        // is (Settings, Personalization, Colors), and again when it changes
        // (see TrayApp).
        Theme.UseColorMode(Theme.ModeFor(SavedTheme()));
        Application.ThreadException += (_, e) => CrashLog.Write(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => CrashLog.Write(e.ExceptionObject as Exception);
        Application.Run(new TrayApp(instance, showWindow: !Has(args, "--background")));
        return 0;
    }

    private static bool Has(string[] args, string option) => args.Contains(option, StringComparer.OrdinalIgnoreCase);

    /// <summary>The theme chosen in Settings; none if the settings cannot be read (the window says why).</summary>
    private static AppTheme? SavedTheme()
    {
        try
        {
            return DriveSettingsFile.Load().Theme;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The rclone OpenCfDrive downloaded goes with it (the installer stops the
    /// service, and the rclone it runs, first). Settings, state and logs stay.
    /// </summary>
    private static void RemoveDownloadedRclone()
    {
        // Windows may take a moment to end the rclone the stopped service ran.
        for (var attempt = 1; attempt <= 10 && Directory.Exists(RcloneLocator.DownloadFolder); attempt++)
        {
            try
            {
                Directory.Delete(RcloneLocator.DownloadFolder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Still in use; harmless if it stays, it is only a program.
                Thread.Sleep(500);
            }
        }
    }
}

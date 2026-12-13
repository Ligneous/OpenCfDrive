using OpenCfDrive.App;

namespace PreflightPreview;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length != 0) return;
        ApplicationConfiguration.Initialize();
        Theme.UseColorMode(SystemColorMode.System);
        Application.Run(new PreviewForm());
    }
}

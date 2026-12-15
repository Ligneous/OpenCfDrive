using OpenCfDrive.App;

namespace PreflightPreview;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        var measure = args is ["--measure-dark"] && Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true";
        if (args.Length != 0 && !measure) return;
        ApplicationConfiguration.Initialize();
        Theme.UseColorMode(measure ? SystemColorMode.Dark : SystemColorMode.System);
        using var form = new PreviewForm();
        if (measure)
        {
            form.ShowInTaskbar = false;
            form.Opacity = 0;
            form.Shown += async (_, _) =>
            {
                try
                {
                    static IEnumerable<Control> Children(Control c) =>
                        c.Controls.Cast<Control>().SelectMany(x => Children(x).Prepend(x));
                    var controls = Children(form).ToList();
                    controls.OfType<ComboBox>().Single(x => x.AccessibleName == "Remote folder").SelectedIndex = 4;
                    await form.ScanAsync();
                    form.Scale(new SizeF(1.5f, 1.5f));
                    form.PerformLayout();
                    var grid = controls.OfType<DataGridView>().Single();
                    if (!Theme.Dark || grid.Rows.Count != 50 || grid.Height < form.Font.Height * 2 ||
                        controls.OfType<Button>().Any(b => b.Width < b.PreferredSize.Width))
                        Environment.ExitCode = 2;
                }
                catch { Environment.ExitCode = 3; }
                finally { form.Close(); }
            };
        }
        Application.Run(form);
    }
}

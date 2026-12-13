extern alias preview;

using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using OpenCfDrive.Core.Migration;
using preview::PreflightPreview;

namespace OpenCfDrive.Tests;

[Collection("Preflight measurements")]
public sealed class PreflightPreviewTests
{
    [Theory]
    [InlineData(false, 13, 1)]
    [InlineData(true, 16, 2)]
    public async Task OnlySamplesAreAvailableAndEveryCategoryHasEvidence(bool archive, int reusable, int identical)
    {
        var report = await Samples.ScanAsync(archive ? Library.Archive : Library.WorkingCopy,
            Folder.Documents, null, default);
        Assert.False(report.Partial);
        Assert.Equal(5, report.LocalFiles);
        Assert.Equal(5, report.RemoteFiles);
        Assert.Equal(16, report.BytesHashed);
        Assert.Equal(reusable, report.ReusableBytes);
        Assert.Equal(identical, report.Counts[Finding.Identical]);
        Assert.Equal(2 - identical, report.Counts[Finding.Different]);
        foreach (var finding in new[] { Finding.LocalOnly, Finding.RemoteOnly, Finding.Unknown, Finding.Conflict })
            Assert.Equal(1, report.Counts[finding]);
        Assert.All(report.Rows, r => Assert.False(string.IsNullOrWhiteSpace(r.Reason)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Samples.ScanAsync((Library)42, Folder.Documents, null, default));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Samples.ScanAsync(Library.Archive, (Folder)42, null, default));
    }

    [Fact]
    public async Task MissingPageIsVisibleAndLargeResultsStayBounded()
    {
        var partial = await Samples.ScanAsync(Library.Archive, Folder.MissingPage, null, default);
        Assert.True(partial.Partial);
        Assert.Contains(partial.Rows, r => r.Reason == "incomplete-list" && r.RemotePath == "Collection-000");
        var large = await Samples.ScanAsync(Library.WorkingCopy, Folder.LargeCatalog, null, default);
        Assert.Equal(100005, large.RemoteFiles);
        Assert.Equal(100, large.RemoteDirectories);
        Assert.Equal(1000, large.Rows.Count);
        Assert.True(large.PreviewTruncated);
        RunOnSta(() =>
        {
            using var form = new PreviewForm();
            form.StartPosition = FormStartPosition.Manual;
            form.Location = new Point(-30000, -30000);
            form.ShowInTaskbar = false;
            form.Opacity = 0;
            form.Show();
            var controls = Descendants(form).ToList();
            var grid = controls.OfType<DataGridView>().Single();
            var labels = controls.OfType<Label>().ToList();
            var filter = controls.OfType<ComboBox>().Single(c => c.AccessibleName == "Finding");
            var search = controls.OfType<TextBox>().Single();
            Assert.All(controls.OfType<ComboBox>(), c => Assert.Equal(ComboBoxStyle.DropDownList, c.DropDownStyle));
            Assert.True(grid.ReadOnly);
            form.Display(partial);
            Assert.Contains(labels, l => l.Text.Contains("Incomplete"));
            form.Display(large);
            Assert.Contains(labels, l => l.Text.StartsWith("First ") && l.Text.Contains("only"));
            Assert.Equal(50, grid.Rows.Count);
            var top = grid.Rows[0].Cells[2].Value;
            form.ShowPage(1);
            Assert.NotEqual(top, grid.Rows[0].Cells[2].Value);
            search.Text = "GUIDE";
            Assert.Single(grid.Rows.Cast<DataGridViewRow>());
            filter.SelectedIndex = 2;
            Assert.Empty(grid.Rows.Cast<DataGridViewRow>());
            search.Clear();
            Assert.Equal("Different", grid.Rows[0].Cells[0].Value);
            filter.SelectedIndex = 0;
            controls.OfType<ComboBox>().Single(c => c.AccessibleName == "Remote folder").SelectedIndex = 2;
            form.Display(large);
            using var larger = new Font(form.Font.FontFamily, form.Font.Size * 1.2f);
            form.Font = larger;
            form.Size = form.MinimumSize;
            form.PerformLayout();
            Assert.True(grid.Height >= 2 * form.Font.Height,
                $"Grid {grid.Height}, text {form.Font.Height}, window {form.Size}, DPI {form.DeviceDpi}.");
            Assert.All(controls.OfType<Button>(), b => Assert.True(b.Width >= b.PreferredSize.Width));
            var reuse = labels.Single(l => l.Text.StartsWith("Verified reusable"));
            Assert.True(reuse.Width >= TextRenderer.MeasureText(reuse.Text, reuse.Font).Width);
        });
    }

    [Fact]
    public void CancelAndRestartDoNotLeaveStaleTotalsOrFilters() => RunOnSta(() =>
    {
        using var form = new PreviewForm();
        _ = form.Handle;
        var controls = Descendants(form).ToList();
        var folder = controls.OfType<ComboBox>().Single(c => c.AccessibleName == "Remote folder");
        var labels = controls.OfType<Label>().ToList();
        folder.SelectedIndex = 2;
        var scan = form.ScanAsync();
        Assert.False(folder.Enabled);
        form.CancelScan();
        Pump(scan);
        Assert.True(folder.Enabled);
        Assert.Contains(labels, l => l.Text.StartsWith("Cancelled"));
        folder.SelectedIndex = 0;
        Assert.Contains(labels, l => l.Text.Contains("Verified reusable   —"));
        Pump(form.ScanAsync());
        Assert.Contains(labels, l => l.Text.Contains("Verified reusable   13 B"));
        Assert.DoesNotContain(labels, l => l.Text.StartsWith("Cancelled"));
    });

    private static void Pump(Task scan)
    {
        var time = Stopwatch.StartNew();
        while (!scan.IsCompleted && time.Elapsed < TimeSpan.FromSeconds(30))
            Application.DoEvents();
        Assert.True(scan.IsCompletedSuccessfully, scan.Exception?.Message);
    }

    private static IEnumerable<Control> Descendants(Control parent) =>
        parent.Controls.Cast<Control>().SelectMany(c => Descendants(c).Prepend(c));

    [DllImport("user32.dll")]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);

    private static void RunOnSta(Action run)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                Assert.NotEqual(IntPtr.Zero, SetThreadDpiAwarenessContext(-4)); // Match the preview per-monitor V2 setting.
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException, threadScope: true);
                run();
            }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        Application.EnableVisualStyles();
        thread.Start();
        thread.Join();
        failure?.Throw();
    }
}

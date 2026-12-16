extern alias preview;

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
        RunOnSta(async () =>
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
            var folders = controls.OfType<ComboBox>().Single(c => c.AccessibleName == "Remote folder");
            folders.SelectedIndex = 1;
            await form.ScanAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Contains(labels, l => l.Text.Contains("Incomplete"));
            folders.SelectedIndex = 2;
            await form.ScanAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Contains(labels, l => l.Text.StartsWith(large.Entries.ToString("N0")) && l.Text.Contains("matches"));
            Assert.Equal(50, grid.Rows.Count);
            var top = grid.Rows[0].Cells[2].Value;
            form.ShowPage(1);
            await form.PageReady.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.NotEqual(top, grid.Rows[0].Cells[2].Value);
            search.Text = "Collection-000/Record-0999";
            await form.PageReady.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Single(grid.Rows.Cast<DataGridViewRow>());
            search.Text = "GUIDE";
            await form.PageReady.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Single(grid.Rows.Cast<DataGridViewRow>());
            filter.SelectedIndex = 2;
            await form.PageReady.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Empty(grid.Rows.Cast<DataGridViewRow>());
            search.Clear();
            await form.PageReady.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal("Different", grid.Rows[0].Cells[0].Value);
            filter.SelectedIndex = 0;
            await form.PageReady.WaitAsync(TimeSpan.FromSeconds(30));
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
    public void CancelAndRestartDoNotLeaveStaleTotalsOrFilters() => RunOnSta(async () =>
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
        await scan.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(folder.Enabled);
        Assert.Contains(labels, l => l.Text.StartsWith("Cancelled"));
        folder.SelectedIndex = 0;
        Assert.Contains(labels, l => l.Text.Contains("Verified reusable   —"));
        await form.ScanAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Contains(labels, l => l.Text.Contains("Verified reusable   13 B"));
        Assert.DoesNotContain(labels, l => l.Text.StartsWith("Cancelled"));
    });

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    public void KoofrFixtureRehearsalCannotStartSync(int fixture) => RunOnSta(async () =>
    {
        using var form = new PreviewForm();
        form.ShowInTaskbar = false;
        form.Opacity = 0;
        form.Show();
        var controls = Descendants(form).ToList();
        controls.OfType<ComboBox>().Single(c => c.AccessibleName == "Remote folder").SelectedIndex = fixture;
        await form.ScanAsync();
        await form.PageReady;
        Assert.Equal(3, controls.OfType<DataGridView>().Single().Rows.Count);
        await form.RehearseAsync();
        Assert.Contains(controls.OfType<Label>(), label => label.Text.Contains("Verified 3"));
        Assert.Equal(fixture == 6, controls.OfType<Button>().Single(b => b.Text == "Read sample range").Enabled);
        if (fixture == 6)
        {
            await form.ReadSampleAsync();
            Assert.Contains(controls.OfType<Label>(), label => label.Text.Contains("4096 sample bytes"));
        }
        Assert.Contains("blocked", form.ReviewMessage);
    });

    [Fact]
    public void WizardCanCancelRecheckAndReviewButCannotStartSync() => RunOnSta(async () =>
    {
        using var form = new PreviewForm();
        form.StartPosition = FormStartPosition.Manual;
        form.Location = new Point(-30000, -30000);
        form.ShowInTaskbar = false;
        form.Opacity = 0;
        form.Show();
        var controls = Descendants(form).ToList();
        controls.OfType<ComboBox>().Single(c => c.AccessibleName == "Remote folder").SelectedIndex = 4;
        await form.ScanAsync();
        var grid = controls.OfType<DataGridView>().Single();
        Assert.Equal(50, grid.Rows.Count);
        form.ShowPage(2);
        await form.PageReady;
        Assert.Equal(30, grid.Rows.Count);
        var search = controls.OfType<TextBox>().Single();
        search.Text = "résumé";
        await form.PageReady;
        Assert.True(((string)Assert.Single(grid.Rows.Cast<DataGridViewRow>()).Cells[1].Value!).Length > 160);
        var work = form.RehearseAsync();
        form.CancelScan();
        await work.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains(controls.OfType<Label>(), label => label.Text.StartsWith("Cancelled"));
        await form.RehearseAsync();
        Assert.Contains(controls.OfType<Label>(), label => label.Text.Contains("Verified 130"));
        Assert.Contains("blocked", form.ReviewMessage);
        Assert.True(controls.OfType<Button>().Single(b => b.Text == "Review sync start").Enabled);
    });

    private static IEnumerable<Control> Descendants(Control parent) =>
        parent.Controls.Cast<Control>().SelectMany(c => Descendants(c).Prepend(c));

    [DllImport("user32.dll")]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);

    private static void RunOnSta(Func<Task> run)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                Assert.NotEqual(IntPtr.Zero, SetThreadDpiAwarenessContext(-4)); // Match the preview per-monitor V2 setting.
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException, threadScope: true);
                // Use the same dispatcher as the preview. DoEvents can tear down
                // the synchronization context between asynchronous page loads.
                using var loop = new ApplicationContext();
                using var dispatcher = new Control();
                _ = dispatcher.Handle;
                dispatcher.BeginInvoke(async () =>
                {
                    try { await run(); }
                    catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
                    finally { loop.ExitThread(); }
                });
                Application.Run(loop);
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

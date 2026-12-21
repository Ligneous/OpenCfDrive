using System.Drawing.Imaging;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using OpenCfDrive.App;
using OpenCfDrive.Core.Configuration;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Core.Storage;
using OpenCfDrive.Core.Updates;

namespace OpenCfDrive.Tests;

/// <summary>
/// The app's window lays itself out whatever the drive's state, at the size
/// it opens at and at its smallest, and with larger text: every text shows
/// whole, every button fits its words, nothing overlaps or sticks out of
/// what holds it, inputs keep room to type, and the activity list keeps some
/// lines. It does on each screen scale the PC has (the windows are created
/// as the app's are, aware of each screen's scale), light and dark. With
/// OPENCFDRIVE_UI_PICTURES set to a folder, it also saves a picture of each
/// page, for a person to look at.
/// </summary>
public sealed class MainFormLayoutTests
{
    private static readonly string? Pictures = Environment.GetEnvironmentVariable("OPENCFDRIVE_UI_PICTURES");

    public static TheoryData<string> States => new(Samples.Names);

    [Fact]
    public void NativePanelTracksLiveWorkWithoutCountingItsQueuedRecordTwice() => Sta.Run(() =>
    {
        var active = new DesktopProgress("Uploading", "Sample.jpg", Upload: true, Done: 1024, Size: 4096,
            Speed: 1024, Remaining: 2, RemainingBytes: 4096, Active: true, TotalFiles: 2, TotalBytes: 5120, OperationId: "test");
        Assert.Contains("~4 s", NativeActivityPanel.BatchSummary(active));
        foreach (var idle in new[] { active with { Active = false }, active with { Speed = 0 },
                     active with { Blocked = true }, active with { Paused = true } })
            Assert.DoesNotContain("~", NativeActivityPanel.BatchSummary(idle));
        var queued = new ActivityEvent(1, active.OperationId, "NativeContinuous", "lab", ActivityKind.Upload,
            ActivityState.Queued, active.Path, null, DateTimeOffset.UtcNow, active.Size, null, null,
            ActivitySource.Engine, null, null);
        using var panel = new NativeActivityPanel(_ => { }) { Opacity = 0 };
        panel.Size = new Size(panel.Font.Height * 25, panel.Font.Height * 31);
        panel.Show();
        var list = Descendants(panel).OfType<TransferListBox>().Single();
        Button Find(string label) => Descendants(panel).OfType<Button>().Single(b => b.Text == label);
        panel.Display(active.Status, [queued], true, false, active, true);
        Assert.Single(list.Items);
        Assert.True(Find("Cancel").Visible);
        Assert.True(Find("Folder").Enabled);
        Assert.Equal(200, Descendants(panel).OfType<ProgressBar>().Single().Value);
        panel.Display("Needs attention", [queued], true, false, new("Conflict", Blocked: true), true);
        Assert.False(Find("Cancel").Visible);
        Assert.True(Find("Pause").Enabled);
        Assert.Contains("Queued", list.Items[0]!.ToString());
        panel.Display("Paused by you", [queued], true, false, new("Paused by you", Paused: true), true);
        Assert.True(Find("Resume").Enabled);
        Assert.False(Find("Folder").Enabled);
        foreach (var (message, connected) in new[] { ("Worker stopped", false), ("Blocked • Check history", true) })
        {
            panel.Display(message, [queued], connected, false, active, true);
            Assert.False(Descendants(panel).OfType<ProgressBar>().Single().Visible);
            Assert.False(Find("Cancel").Visible);
            Assert.DoesNotContain(Descendants(panel).OfType<Label>(), l => l.Text.Contains("~4 s"));
            Assert.True(Find(connected ? "Review issues" : "Start").Enabled);
            Assert.Contains("Queued", list.Items[0]!.ToString());
        }
    });

    [Theory]
    [InlineData(-1920, 0, 1920, 1080, 17)]
    [InlineData(0, -720, 1024, 720, 32)]
    [InlineData(1536, 0, 640, 480, 43)]
    public void NativePanelBoundsFitTheSelectedDisplay(int left, int top, int width, int height, int line)
    {
        var area = new Rectangle(left, top, width, height);
        foreach (var x in new[] { left - 1, left + width / 2, area.Right + 1 })
        foreach (var y in new[] { top - 1, area.Bottom + 1 })
        {
            var panel = NativeActivityPanel.PanelBounds(area, new(x, y), line, 12);
            Assert.True(area.Contains(panel));
            Assert.Equal(y < top ? top + 12 : area.Bottom - panel.Height - 12, panel.Top);
        }
    }

    /// <summary>Each state, light and dark.</summary>
    public static TheoryData<string, bool> StatesLightAndDark
    {
        get
        {
            var data = new TheoryData<string, bool>();
            foreach (var state in Samples.Names)
            {
                data.Add(state, false);
                data.Add(state, true);
            }

            return data;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ActivityHistoryAndPanel_ShowOneRowPerOperationAndAnUnfilteredTimeline(bool dark) => Sta.RunHistory(() =>
    {
        using var mode = ColorMode.Use(dark);
        if (mode.Unavailable) return;
        var temp = Directory.CreateTempSubdirectory("activity-layout-");
        var store = new SqliteMetadataStore(Path.Combine(temp.FullName, "synthetic.db"));
        try
        {
            store.Initialize();
            void SaveEvent(string id, ActivityKind kind, ActivityState state, string path,
                string? target = null, long? released = null) => store.RecordActivity(
                id, "synthetic", "sample", kind, state, path, target, released: released);
            SaveEvent("1", ActivityKind.Pin, ActivityState.Succeeded, "Documents/Travel.pdf");
            SaveEvent("2", ActivityKind.Release, ActivityState.Succeeded, "Images/Beach.jpg", released: 40960);
            SaveEvent("3", ActivityKind.Adopt, ActivityState.Succeeded, "Work/Report.xlsx");
            SaveEvent("4", ActivityKind.Rename, ActivityState.Succeeded, "Notes.txt", "Résumé.txt");
            SaveEvent("5", ActivityKind.RemoteDelete, ActivityState.Acknowledged, "Draft.txt");
            foreach (var state in new[] { ActivityState.Queued, ActivityState.Running, ActivityState.Unknown })
                SaveEvent("6", ActivityKind.Upload, state, $"Documents/{new string('x', 112)}.txt");

            using var form = new ActivityHistoryForm(store.DbPath, temp.FullName) { Opacity = 0 };
            form.Show();
            var controls = Descendants(form).ToList();
            var grid = controls.OfType<DataGridView>().Single();
            var search = controls.OfType<TextBox>().Single(b => b.AccessibleName == "Search paths");
            var status = controls.OfType<ComboBox>().Single(b => b.AccessibleName == "All states");
            Button Find(string name) => controls.OfType<Button>().Single(b => b.Text == name);
            void WaitFor(int expected)
            {
                var limit = Environment.TickCount64 + 10000;
                while ((form.Reading || grid.RowCount != expected) && Environment.TickCount64 < limit)
                {
                    Application.DoEvents();
                    Thread.Yield();
                }
                Assert.False(form.Reading);
                Assert.Equal(expected, grid.RowCount);
            }
            WaitFor(6);
            Assert.Equal("Unknown", grid.Rows[0].Cells[2].Value);
            using var panel = new NativeActivityPanel(_ => { }) { Opacity = 0 };
            panel.Display("Paused by you", store.Activities(), true, false);
            panel.Size = new Size(panel.Font.Height * 25, panel.Font.Height * 31);
            panel.Show();
            Application.DoEvents();
            var list = Descendants(panel).OfType<TransferListBox>().Single();
            Assert.Equal(6, list.Items.Count);
            Assert.Contains("Unknown", list.Items[0]!.ToString());
            Assert.True(Descendants(panel).OfType<Button>().Single(b => b.Text == "Resume").Enabled);
            if (Pictures is { Length: > 0 })
                Save(panel, Path.Combine(Pictures, $"panel-{panel.DeviceDpi}{mode.Suffix}.png"));
            panel.Hide();

            // Exercise font-driven layout independently of the monitor's actual DPI.
            foreach (var percent in new[] { 100, 125, 150, 200 })
            {
                using var bigger = new Font(SystemFonts.MessageBoxFont!.FontFamily,
                    SystemFonts.MessageBoxFont.SizeInPoints * percent / 100f);
                form.Font = bigger;
                form.Size = new(form.MinimumSize.Width + (percent - 100) * 4,
                    form.MinimumSize.Height + (percent - 100) * 5);
                Application.DoEvents();
                Assert.True(search.Width >= form.ClientSize.Width / 2);
                Assert.False(search.Bounds.IntersectsWith(Find("Refresh").Bounds));
                Assert.True(grid.Height > grid.ColumnHeadersHeight + grid.RowTemplate.Height);
                if (Pictures is { Length: > 0 })
                    Save(form, Path.Combine(Pictures, $"history-{form.DeviceDpi}-font{percent}{mode.Suffix}.png"));
                form.Font = SystemFonts.MessageBoxFont;
            }

            status.SelectedItem = "Unknown";
            Find("Refresh").PerformClick();
            WaitFor(1);
            Find("Timeline").PerformClick();
            WaitFor(3);
            Assert.Equal("Queued", grid.Rows[0].Cells[2].Value);
            Find("Back to results").PerformClick();
            WaitFor(1);
            status.SelectedIndex = 0;
            controls.OfType<CheckBox>().Single(c => c.Text == "Show every event").Checked = true;
            Find("Refresh").PerformClick();
            WaitFor(8);
            _ = form.ShowReviewAsync();
            WaitFor(2);
            Assert.Equal("Unknown", grid.Rows[0].Cells[2].Value);
            Assert.Equal("Acknowledged", grid.Rows[1].Cells[2].Value);
            Assert.Contains("Result unknown", controls.OfType<TextBox>().Single(b => b.AccessibleName == "Selected event").Text);
            Assert.False(Find("Show in folder").Enabled);
            grid.CurrentCell = grid.Rows[1].Cells[0];
            Find("Timeline").PerformClick();
            WaitFor(1);
            var detail = controls.OfType<TextBox>().Single(b => b.AccessibleName == "Selected event");
            Assert.Contains("Deletion is unconfirmed", detail.Text);
            SaveEvent("5", ActivityKind.RemoteDelete, ActivityState.Succeeded, "Draft.txt");
            Find("Refresh").PerformClick();
            WaitFor(2);
            Assert.Equal("Acknowledged", grid.Rows[0].Cells[2].Value);
            Assert.Equal("Succeeded", grid.Rows[1].Cells[2].Value);
            Assert.Contains("Deletion is unconfirmed", detail.Text);
            Assert.Contains(controls.OfType<Label>(), l => l.Text.Contains("Latest recorded state: Succeeded"));
            Find("Back to results").PerformClick();
            WaitFor(1);
            Find("Refresh").PerformClick();
            WaitFor(1);
            _ = form.ShowAllAsync();
            WaitFor(6);
            Assert.Equal("Succeeded", grid.Rows[0].Cells[2].Value);
            Assert.False(Find("Show in folder").Enabled);
        }
        finally
        {
            SqliteMetadataStore.Delete(store.DbPath);
            temp.Delete();
        }
    });

    [Fact]
    public void ActivityHistory_PagesAndFiltersConfirmedEvents() => Sta.RunHistory(() =>
    {
        var temp = Directory.CreateTempSubdirectory("history-ui-");
        var store = new SqliteMetadataStore(Path.Combine(temp.FullName, "synthetic.db"));
        try
        {
            store.Initialize();
            for (var i = 0; i < 76; ++i)
                store.RecordActivity($"op/{i}", "sample", "root", ActivityKind.Upload,
                    ActivityState.Succeeded, $"item-{i}");
            store.RecordActivity("delete", "sample", "root", ActivityKind.LocalDelete,
                ActivityState.Succeeded, $"folder/{new string('x', 150)}-résumé");

            using var history = new ActivityHistoryForm(store.DbPath, temp.FullName) { Opacity = 0 };
            history.Show();
            var grid = Descendants(history).OfType<DataGridView>().Single();
            Button ButtonNamed(string text) => Descendants(history).OfType<Button>().Single(b => b.Text == text);
            void WaitForPage(int rows)
            {
                var deadline = Environment.TickCount64 + 10000;
                while ((history.Reading || grid.RowCount != rows) && Environment.TickCount64 < deadline)
                {
                    Application.DoEvents();
                    Thread.Yield();
                }
                Assert.False(history.Reading);
                Assert.Equal(rows, grid.RowCount);
            }

            WaitForPage(75);
            Assert.False(grid.EnableHeadersVisualStyles);
            Assert.True(grid.ReadOnly);
            Assert.True(ButtonNamed("Next").Enabled);
            ButtonNamed("Next").PerformClick();
            WaitForPage(2);
            Assert.False(ButtonNamed("Next").Enabled);
            Assert.True(ButtonNamed("Previous").Enabled, string.Join(" ", Descendants(history).OfType<Label>().Select(label => label.Text)));
            grid.CurrentCell = grid.Rows[1].Cells[0];
            ButtonNamed("Timeline").PerformClick();
            WaitForPage(1);
            ButtonNamed("Back to results").PerformClick();
            WaitForPage(2);
            Assert.Equal(1, grid.CurrentRow!.Index);
            Assert.True(ButtonNamed("Previous").Enabled);
            var search = Descendants(history).OfType<TextBox>().Single(b => b.AccessibleName == "Search paths");
            search.Text = "RÉSUMÉ";
            Assert.False(ButtonNamed("Previous").Enabled);
            ButtonNamed("Refresh").PerformClick();
            WaitForPage(1);
            Assert.Equal("LocalDelete", grid.Rows[0].Cells[1].Value);
            Assert.False(ButtonNamed("Show in folder").Enabled);
        }
        finally
        {
            SqliteMetadataStore.Delete(store.DbPath);
            temp.Delete();
        }
    });

    [Theory]
    [MemberData(nameof(StatesLightAndDark))]
    public void EveryPage_ShowsAllOfIt_AtEverySize(string state, bool dark) => Sta.Run(() =>
    {
        using var mode = ColorMode.Use(dark);
        if (mode.Unavailable)
        {
            return;
        }

        var problems = new List<string>();

        // Dark draws the same text in the same fonts: larger text once is enough.
        foreach (var (screen, largeText) in Scales().SelectMany(s => dark ? [(s, false)] : new[] { (s, false), (s, true) }))
        {
            var app = Samples.App(state);
            using var form = new MainForm(app) { Opacity = 0 };
            form.PlaceOn(screen);
            if (largeText)
            {
                form.Font = new Font(form.Font.FontFamily, form.Font.SizeInPoints * 4 / 3);
            }

            form.ShowSnapshot(app.Latest!);
            form.ShowUpdate(app.UpdateStatus);
            form.Show();
            Application.DoEvents();

            var area = Screen.FromControl(form).WorkingArea;
            Assert.True(area.Contains(form.Bounds), $"{state}: the window ({form.Bounds}) is not within the screen ({area})");
            Assert.True(form.Width >= form.MinimumSize.Width && form.Height >= form.MinimumSize.Height, $"{state}: smaller than its minimum");

            foreach (var (size, name) in new[] { (form.Size, "opened"), (form.MinimumSize, "smallest") })
            {
                form.Size = size;
                foreach (var page in Descendants(form).OfType<NavItem>().ToList())
                {
                    page.Checked = true;
                    Application.DoEvents();
                    var where = $"{state}{(dark ? ", dark" : "")}{(largeText ? ", large text" : "")}, {page.Text} page, {name} " +
                                $"({form.ClientSize.Width}x{form.ClientSize.Height} at {form.DeviceDpi} DPI)";
                    problems.AddRange(LayoutProblems(form).Select(p => $"{where}: {p}"));
                    if (page.Text == "Status")
                    {
                        var list = Descendants(form).OfType<ListView>().Single(l => l.AccessibleName == "Recent activity");
                        if (list.Height < form.Font.Height * 6)
                        {
                            problems.Add($"{where}: the activity list is {list.Height} px high, under 6 lines");
                        }
                    }

                    if (Pictures is { Length: > 0 } && !largeText)
                    {
                        Save(form, Path.Combine(Pictures, $"{state}-{page.Text}-{name}-{form.DeviceDpi}{mode.Suffix}.png".Replace(' ', '-')));
                    }
                }
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems.Distinct()));
    });

    [Theory]
    [InlineData(1240, 37, "1,240 folders kept current; 37 to check in the next minute")]
    [InlineData(1, 1, "1 folder kept current; 1 to check in the next minute")]
    [InlineData(0, 0, "-")] // it has not looked at the server yet
    public void TheStatusPage_SaysHowManyFoldersTheServerIsAskedAbout(int kept, int soon, string expected)
    {
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        try
        {
            var status = new ServiceStatus(1, DateTimeOffset.Now, "1.0", @"C:\drive", "box:", "", ServiceState.Syncing, "", true, true, 0, 0, "", [],
                FoldersKeptCurrent: kept, FoldersDueSoon: soon);

            Assert.Equal(expected, MainForm.ServerChecksText(status));
            Assert.Equal("-", MainForm.ServerChecksText(null));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = culture;
        }
    }

    [Fact]
    public void TheWindow_FitsTheScreen_AndIsBiggerThanItsSmallest() => Sta.Run(() =>
    {
        foreach (var screen in Scales())
        {
            var app = Samples.App("up to date");
            using var form = new MainForm(app) { Opacity = 0 };
            form.PlaceOn(screen);
            form.ShowSnapshot(app.Latest!);
            form.Show();
            Application.DoEvents();

            var area = screen.WorkingArea;
            Assert.Equal(area, Screen.FromControl(form).WorkingArea);
            Assert.True(form.Width <= area.Width * 9 / 10 + 1 && form.Height <= area.Height * 9 / 10 + 1);
            Assert.True(form.Width > form.MinimumSize.Width || form.Width >= area.Width * 9 / 10);
            Assert.True(form.Height > form.MinimumSize.Height || form.Height >= area.Height * 9 / 10);

            // Centred.
            Assert.InRange(form.Left - area.Left - (area.Right - form.Right), -2, 2);
            Assert.InRange(form.Top - area.Top - (area.Bottom - form.Bottom), -2, 2);
        }
    });

    /// <summary>
    /// The spacing, given at 96 DPI, comes out at the screen's scale: on the
    /// main screen, and on one with another scale (where the window is
    /// created at the main screen's scale, then moved). Setting the window
    /// to scale before adding what it holds left it all at 96 DPI sizes.
    /// </summary>
    [Fact]
    public void TheSpacing_FollowsTheScreensScale() => Sta.Run(() =>
    {
        foreach (var screen in Scales())
        {
            var app = Samples.App("up to date");
            using var form = new MainForm(app) { Opacity = 0 };
            form.PlaceOn(screen);
            form.ShowSnapshot(app.Latest!);
            form.Show();
            Application.DoEvents();

            var scale = form.DeviceDpi / 96f;
            var caption = Descendants(form).OfType<Label>().First(l => l.Text == "Folder");
            var card = (Card)caption.Parent!;
            Assert.InRange(card.Padding.Left, (int)(16 * scale) - 1, (int)(16 * scale) + 1);
            Assert.InRange(caption.Margin.Right, (int)(16 * scale) - 1, (int)(16 * scale) + 1);
            Assert.InRange(form.Font.Height, (int)(15 * scale), (int)(17 * scale) + 1);
        }
    });

    /// <summary>
    /// "Sync now" shows for a running drive. It can be pressed once the drive
    /// is connected, offline too (asking then tries the server again), and
    /// says that the server is being checked while it is.
    /// </summary>
    [Fact]
    public void SyncNow_IsOfferedForAConnectedDrive_AndSaysWhileItChecks() => Sta.Run(() =>
    {
        static (bool Shown, bool Enabled, string Text) SyncNow(FakeApp app)
        {
            using var form = new MainForm(app) { Opacity = 0 };
            form.PlaceOn(Screen.PrimaryScreen!);
            form.ShowSnapshot(app.Latest!);
            form.Show();
            Application.DoEvents();
            var button = Descendants(form).OfType<Button>().Single(b => b.Text is "Sync now" or "Checking the server...");
            return (button.Visible, button.Enabled, button.Text);
        }

        Assert.Equal((true, true, "Sync now"), SyncNow(Samples.App("up to date")));
        Assert.Equal((true, true, "Sync now"), SyncNow(Samples.App("offline")));
        Assert.Equal((true, false, "Checking the server..."), SyncNow(Samples.App("checking the server")));
        Assert.False(SyncNow(Samples.App("not set up")).Shown);
        Assert.False(SyncNow(Samples.App("rclone not found")).Shown);

        // Still starting: it looks at the server by itself as soon as it has.
        var running = Samples.App("up to date");
        var starting = running.Latest! with { Status = running.Latest!.Status! with { State = ServiceState.Starting } };
        Assert.Equal((true, false, "Sync now"), SyncNow(new FakeApp(starting, running.UpdateStatus)));
    });

    /// <summary>
    /// A running drive with a problem (its rclone stopped) offers what a
    /// running drive has, "Sync now" among it, and "Troubleshoot" after it.
    /// </summary>
    [Fact]
    public void ARunningDriveWithAProblem_OffersSyncNowAndTroubleshoot() => Sta.Run(() =>
    {
        var app = Samples.App("rclone stopped");
        using var form = new MainForm(app) { Opacity = 0 };
        form.PlaceOn(Screen.PrimaryScreen!);
        form.ShowSnapshot(app.Latest!);
        form.Show();
        Application.DoEvents();

        var row = Descendants(form).OfType<Button>().Single(b => b.Text == "Sync now").Parent!;
        var offered = row.Controls.Cast<Control>().Where(c => c.Visible).Select(c => c.Text);
        Assert.Equal(["Open folder", "Sync now", "Stop syncing", "Restart", "Troubleshoot"], offered);
    });

    /// <summary>
    /// The notification area icon's menu, in each of the drive's states and
    /// on each screen scale: every line shows its whole text, below the one
    /// before it, beside its glyph; a long remote is cut, not the menu made
    /// as wide as it.
    /// </summary>
    [Theory]
    [MemberData(nameof(StatesLightAndDark))]
    public void TheTrayMenu_ShowsAllOfIt(string state, bool dark) => Sta.Run(() =>
    {
        using var mode = ColorMode.Use(dark);
        if (mode.Unavailable)
        {
            return;
        }

        var problems = new List<string>();
        foreach (var screen in Scales())
        {
            var app = Samples.App(state);
            using var menu = new TrayMenu { Opacity = 0, AutoClose = false };
            menu.Show(app.Latest, app.UpdateStatus, app.Busy, app.Checking);
            menu.Show(new Point(screen.WorkingArea.Left + 50, screen.WorkingArea.Top + 50));
            Application.DoEvents();

            var where = $"{state}{(dark ? ", dark," : "")} at {menu.DeviceDpi} DPI";
            var bottom = 0;
            foreach (var item in menu.Items.Cast<ToolStripItem>().Where(i => i.Visible))
            {
                if (item.Bounds.Top < bottom)
                {
                    problems.Add($"{where}: \"{item.Text}\" starts at {item.Bounds.Top}, above the end of the line before it ({bottom})");
                }

                bottom = item.Bounds.Bottom;
                if (!menu.ClientRectangle.Contains(item.Bounds))
                {
                    problems.Add($"{where}: \"{item.Text}\" at {item.Bounds} sticks out of the menu ({menu.ClientSize})");
                }

                if (item is ToolStripMenuItem)
                {
                    var needs = TextRenderer.MeasureText(item.Text, item.Font, Size.Empty, TextFormatFlags.NoPrefix);
                    if (needs.Height > item.Height || needs.Width > item.ContentRectangle.Width)
                    {
                        problems.Add($"{where}: \"{item.Text}\" needs {needs} and has {item.ContentRectangle.Size}");
                    }
                }
            }

            Assert.True(menu.Width < screen.WorkingArea.Width / 2, $"{where}: the menu is {menu.Width} wide");
            if (Pictures is { Length: > 0 })
            {
                Directory.CreateDirectory(Pictures);
                using var picture = new Bitmap(menu.Width, menu.Height);
                menu.DrawToBitmap(picture, new Rectangle(Point.Empty, menu.Size));
                picture.Save(Path.Combine(Pictures, $"{state}-menu-{menu.DeviceDpi}{mode.Suffix}.png".Replace(' ', '-')), ImageFormat.Png);
            }

            menu.Close();
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems.Distinct()));
    });

    /// <summary>
    /// The window a click on the icon opens, in each of the drive's states and
    /// on each screen scale: whole on its screen, its buttons with all their
    /// words, nothing over anything else, and room for at least four files.
    /// </summary>
    [Theory]
    [MemberData(nameof(StatesLightAndDark))]
    public void TheFlyout_ShowsAllOfIt(string state, bool dark) => Sta.Run(() =>
    {
        using var mode = ColorMode.Use(dark);
        if (mode.Unavailable)
        {
            return;
        }

        var problems = new List<string>();
        foreach (var screen in Scales())
        {
            var app = Samples.App(state);
            using var flyout = new TrayFlyout(app) { Opacity = 0 };
            flyout.ShowSnapshot(app.Latest!);
            flyout.ShowTransfers(state == "not set up" ? null : state == "offline" ? TransferList.Empty : Samples.Transfers());
            flyout.PlaceNear(new Point(screen.WorkingArea.Right - 100, screen.WorkingArea.Top + 5));
            flyout.Show();
            Application.DoEvents();

            var where = $"{state}{(dark ? ", dark," : "")} at {flyout.DeviceDpi} DPI";
            if (!screen.WorkingArea.Contains(flyout.Bounds))
            {
                problems.Add($"{where}: {flyout.Bounds} is not within {screen.WorkingArea}");
            }

            // Each line has its words: ink beside its icon, at the height of both
            // its texts. Ink is what stands out from the card, dark or light.
            using (var drawn = new Bitmap(flyout.Width, flyout.Height))
            {
                flyout.DrawToBitmap(drawn, new Rectangle(Point.Empty, flyout.Size));
                var paper = Theme.Card.GetBrightness();
                bool Ink(Rectangle area)
                {
                    for (var y = area.Top; y < area.Bottom; y++)
                    {
                        for (var x = area.Left; x < area.Right; x++)
                        {
                            if (Math.Abs(drawn.GetPixel(x, y).GetBrightness() - paper) > 0.25f)
                            {
                                return true;
                            }
                        }
                    }

                    return false;
                }

                var line = flyout.Font.Height;
                for (var i = 0; flyout.List.Visible && i < flyout.List.Items.Count; i++)
                {
                    var item = flyout.List.GetItemRectangle(i);
                    if (item.Bottom > flyout.List.ClientSize.Height)
                    {
                        break;
                    }

                    var row = flyout.List.Rows.ElementAt(i);
                    var retry = TransferListBox.NoteOf(row, DateTimeOffset.Now) is null ? 0 : line + 1;
                    var below = flyout.List.ExtraHeight(row with { Heading = null }); // a problem on more lines, when it is tried again
                    var text = new Rectangle(flyout.List.Left + (line * 3), flyout.List.Top + item.Bottom - (line * 7 / 2) - below, line * 4, line * 3);
                    if (retry > 0 && !Ink(new Rectangle(text.Left, flyout.List.Top + item.Bottom - (line * 5 / 2), line * 4, line * 2)))
                    {
                        problems.Add($"{where}: line {i} does not say where it is or when it is tried again");
                    }

                    foreach (var half in new[] { text with { Height = (line * 3) / 2 }, text with { Y = text.Y + (line * 3 / 2), Height = line * 3 / 2 } })
                    {
                        if (!Ink(half))
                        {
                            problems.Add($"{where}: line {i} has nothing drawn in {half}");
                        }
                    }
                }

                if (!flyout.List.Visible && !Ink(Rectangle.Inflate(flyout.List.Bounds, -line * 2, -line * 2)))
                {
                    problems.Add($"{where}: an empty list says nothing");
                }
            }

            var controls = flyout.Controls.Cast<Control>().Where(c => c.Visible).ToList();
            foreach (var control in controls)
            {
                if (!flyout.ClientRectangle.Contains(control.Bounds))
                {
                    problems.Add($"{where}: {Describe(control)} at {control.Bounds} sticks out of {flyout.ClientSize}");
                }

                if (control is Button && control.Width < control.GetPreferredSize(Size.Empty).Width)
                {
                    problems.Add($"{where}: {Describe(control)} is {control.Width} wide, needs {control.GetPreferredSize(Size.Empty).Width}");
                }

                problems.AddRange(controls.Where(o => o != control && o.Bounds.IntersectsWith(control.Bounds)).Select(o => $"{where}: {Describe(control)} overlaps {Describe(o)}"));
            }

            if (flyout.List.Items.Count >= 4 && flyout.List.GetItemRectangle(3).Bottom > flyout.List.ClientSize.Height)
            {
                problems.Add($"{where}: under four files fit");
            }

            if (Pictures is { Length: > 0 })
            {
                Directory.CreateDirectory(Pictures);
                using var picture = new Bitmap(flyout.Width, flyout.Height);
                flyout.DrawToBitmap(picture, new Rectangle(Point.Empty, flyout.Size));
                picture.Save(Path.Combine(Pictures, $"{state}-flyout-{flyout.DeviceDpi}{mode.Suffix}.png".Replace(' ', '-')), ImageFormat.Png);
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems.Distinct()));
    });

    /// <summary>A list that only says something else keeps its place and what is chosen.</summary>
    [Fact]
    public void TheFlyoutsList_KeepsItsPlace_WhileAFileMovesOn() => Sta.Run(() =>
    {
        var app = Samples.App("syncing");
        using var flyout = new TrayFlyout(app) { Opacity = 0 };
        var transfers = Samples.Transfers();
        flyout.ShowTransfers(transfers);
        flyout.PlaceNear(Screen.PrimaryScreen!.WorkingArea.Location);
        flyout.Show();
        Application.DoEvents();
        flyout.List.TopIndex = 3;
        flyout.List.SelectedIndex = 4;
        var top = flyout.List.TopIndex;

        var moved = transfers with { Active = [transfers.Active[0] with { Bytes = 80_000_000 }, .. transfers.Active.Skip(1)] };
        flyout.ShowTransfers(moved);
        Assert.Equal((top, 4), (flyout.List.TopIndex, flyout.List.SelectedIndex));
        Assert.Equal(80_000_000, flyout.List.Rows.First().Transfer.Bytes);

        // One that ended moves to the other part.
        var ended = new TransferList(moved.Active.Skip(1).ToList(), [moved.Active[0] with { State = TransferState.Done }, .. moved.Recent]);
        flyout.ShowTransfers(ended);
        Assert.Equal(["In progress", "Recent"], flyout.List.Rows.Select(r => r.Heading).OfType<string>());
        Assert.Equal(ended.Active.Count + ended.Recent.Count, flyout.List.Items.Count);
    });

    /// <summary>
    /// Files that could not be synced come first in the window at the icon,
    /// each with what went wrong; one that is also a failed upload is not
    /// listed again among the recent files. The header says to look below.
    /// </summary>
    [Fact]
    public void TheFlyout_ListsTheFilesNotSynced_First_WithWhatWentWrong() => Sta.Run(() =>
    {
        var app = Samples.App("files not synced");
        using var flyout = new TrayFlyout(app) { Opacity = 0 };
        flyout.ShowSnapshot(app.Latest!);
        flyout.ShowTransfers(Samples.Transfers());
        flyout.PlaceNear(Screen.PrimaryScreen!.WorkingArea.Location);
        flyout.Show();
        Application.DoEvents();

        var notSynced = app.Latest!.Status!.NotSynced!;
        Assert.Equal("OpenCfDrive: 7 files not synced. " + TrayFlyout.SeeBelow, flyout.AccessibleName);
        Assert.Equal(["Not synced", "In progress", "Recent"], flyout.List.Rows.Select(r => r.Heading).OfType<string>());
        Assert.Equal(
            notSynced.Select(i => (i.Path, TransferState.Failed, (string?)i.Problem, i.RetryAt)),
            flyout.List.Rows.Take(notSynced.Count).Select(r => (r.Transfer.Path, r.Transfer.State, r.Transfer.Problem, r.Transfer.RetryAt)));
        Assert.Single(flyout.List.Rows, r => r.Transfer.Path == "Backups/backup.zip");
        Assert.Equal(notSynced.Count + Samples.Transfers().Active.Count + Samples.Transfers().Recent.Count - 1, flyout.List.Items.Count);

        // Under each, its folder and when it is tried again.
        var now = DateTimeOffset.Now;
        Assert.Equal(
            ["In Documents\\Work · Trying again in 10 min", null, "In Backups · Trying again in 22 hours"],
            flyout.List.Rows.Take(3).Select(r => TransferListBox.NoteOf(r, now)));

        // A long problem is said on two lines, not cut at the first.
        var row = flyout.List.Rows.Single(r => r.Transfer.Path.EndsWith("Quarterly report with a long name.xlsx", StringComparison.Ordinal));
        Assert.Equal(2, flyout.List.DescriptionLines(row.Transfer));

        // A service from before does not say which: the header does not send below.
        flyout.ShowSnapshot(app.Latest! with { Status = app.Latest!.Status! with { NotSynced = null } });
        Assert.DoesNotContain(TrayFlyout.SeeBelow, flyout.AccessibleName, StringComparison.Ordinal);
        Assert.DoesNotContain(flyout.List.Rows, r => r.Heading == "Not synced");

        // Once they sync, they are no longer listed.
        var synced = app.Latest! with { Status = app.Latest!.Status! with { Activity = SyncActivity.None, NotSynced = [] } };
        flyout.ShowSnapshot(synced);
        Assert.Equal(["In progress", "Recent"], flyout.List.Rows.Select(r => r.Heading).OfType<string>());
    });

    /// <summary>
    /// The Status page lists the files that could not be synced as the window
    /// at the icon does, with what went wrong, their folder and when each is
    /// tried again; its own heading, none in the list; as high as the first
    /// three. It has no such list while there are none.
    /// </summary>
    [Fact]
    public void TheStatusPage_ListsTheFilesNotSynced() => Sta.Run(() =>
    {
        static (bool Shown, string Heading, (string Path, string? Problem, string? Note, string? Heading)[] Lines, bool Fits) NotSynced(string state)
        {
            var app = Samples.App(state);
            using var form = new MainForm(app) { Opacity = 0 };
            form.PlaceOn(Screen.PrimaryScreen!);
            form.ShowSnapshot(app.Latest!);
            form.Show();
            Application.DoEvents();
            var list = Descendants(form).OfType<TransferListBox>().Single(l => l.AccessibleName == "Files not synced");
            var heading = Descendants(form).OfType<Label>().Single(l => l.Text.StartsWith("Not synced", StringComparison.Ordinal));
            var now = DateTimeOffset.Now;
            return (Shown(list) && Shown(heading), heading.Text,
                list.Rows.Select(r => (r.Transfer.Path, r.Transfer.Problem, TransferListBox.NoteOf(r, now), r.Heading)).ToArray(),
                list.Height == list.HeightOfLines(3));
        }

        var (shown, heading, lines, fits) = NotSynced("files not synced");
        Assert.True(shown);
        Assert.True(fits);
        Assert.Equal("Not synced", heading);
        Assert.Equal(7, lines.Length);
        Assert.Equal(("Documents/Work/report.docx", "Upload failed. The server answered 507 Insufficient Storage.", "In Documents\\Work · Trying again in 10 min", null), lines[0]);
        Assert.Equal(("Old name", "Renaming it on the server failed. The server answered 423 Locked.", null, null), lines[1]);
        Assert.False(NotSynced("up to date").Shown);
    });

    [Theory]
    [InlineData(1800, 10, 1488, 12)] // a taskbar on top: under it, at the right
    [InlineData(1800, 1070, 1488, 576)] // at the bottom: over it
    [InlineData(10, 1070, 12, 576)] // at the left
    [InlineData(960, 1070, 780, 576)] // the middle of a centred taskbar
    public void TheFlyout_StandsAtTheEdgeTheClickIsNearer(int x, int y, int left, int top) =>
        Assert.Equal(new Point(left, top), TrayFlyout.PlaceFor(new Rectangle(0, 0, 1860, 1068), new Size(360, 480), new Point(x, y), 12));

    [Theory]
    [InlineData(TransferKind.Upload, TransferState.Done, "Photos/2026/a.jpg", null, "Uploaded to 2026, 5 min ago")]
    [InlineData(TransferKind.Upload, TransferState.Done, "a.jpg", null, "Uploaded, 5 min ago")]
    [InlineData(TransferKind.Download, TransferState.Done, "Photos/a.jpg", null, "Downloaded from Photos, 5 min ago")]
    [InlineData(TransferKind.Upload, TransferState.Active, "a.jpg", null, "Uploading 2.0 MB")]
    [InlineData(TransferKind.Upload, TransferState.Active, "a.jpg", 1048576L, "1.0 MB of 2.0 MB, 512.0 KB/s")]
    [InlineData(TransferKind.Upload, TransferState.Failed, "a.jpg", null, "The server answered 413 Payload Too Large.")]
    public void AFilesLine_SaysWhatBecomesOfIt(TransferKind kind, TransferState state, string path, long? bytes, string expected)
    {
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        try
        {
            var now = DateTimeOffset.Now;
            var transfer = new Transfer(
                1, kind, path, 2 << 20, state, now.AddMinutes(-5.5), bytes, bytes is null ? null : 512 << 10,
                state == TransferState.Failed ? "The server answered 413 Payload Too Large." : null);

            Assert.Equal(expected, TransferListBox.Describe(transfer, now));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = culture;
        }
    }

    [Theory]
    [InlineData(10, "Trying again soon")]
    [InlineData(-10, "Trying again soon")]
    [InlineData(125, "Trying again in 3 min")]
    [InlineData(3600, "Trying again in 1 hour")]
    [InlineData(86400, "Trying again in 24 hours")]
    public void AFailedFile_SaysWhenItIsTriedAgain(int seconds, string expected)
    {
        var now = DateTimeOffset.Now;
        var failed = new Transfer(1, TransferKind.Upload, "a.txt", 1, TransferState.Failed, now, Problem: "no", RetryAt: now.AddSeconds(seconds));

        Assert.Equal(expected, TransferListBox.DescribeRetry(failed, now));
        Assert.Null(TransferListBox.DescribeRetry(failed with { RetryAt = null }, now));
        Assert.Null(TransferListBox.DescribeRetry(failed with { State = TransferState.Done }, now));
        Assert.Equal("Open in another program; it's sent once closed", TransferListBox.Describe(failed with { State = TransferState.Waiting }, now));
    }

    /// <summary>The menu offers what the drive's state allows, and says it on top.</summary>
    [Fact]
    public void TheTrayMenu_OffersWhatCanBeDone() => Sta.Run(() =>
    {
        static (string Header, string Enabled) Menu(string state)
        {
            var app = Samples.App(state);
            using var menu = new TrayMenu();
            menu.Show(app.Latest, app.UpdateStatus, app.Busy, app.Checking);
            var offered = new[] { menu.SyncNow, menu.Start, menu.Stop, menu.Restart, menu.InstallUpdate }
                .Where(i => i.Enabled && i.Available).Select(i => i.Text);
            return (menu.Items[0].Text!, string.Join(", ", offered));
        }

        Assert.Equal(("Up to date, box:", "Sync now, Stop syncing, Restart syncing"), Menu("up to date"));
        Assert.Equal(("Offline, box:", "Sync now, Stop syncing, Restart syncing"), Menu("offline"));
        Assert.Equal(("Up to date, box:", "Stop syncing, Restart syncing"), Menu("checking the server"));
        Assert.Equal(("Not set up, OpenCfDrive", ""), Menu("not set up"));
        Assert.Equal(("rclone not found, box:", "Start syncing"), Menu("rclone not found"));
        Assert.Equal(("Up to date, box:", "Sync now, Stop syncing, Restart syncing, Restart and update to 1.4.0"), Menu("update ready"));
    });

    /// <summary>While files could not be synced, the menu says so, and leads to them.</summary>
    [Fact]
    public void TheTrayMenu_LeadsToTheFilesNotSynced() => Sta.Run(() =>
    {
        static (string Header, string? NotSynced) Menu(string state)
        {
            var app = Samples.App(state);
            using var menu = new TrayMenu();
            menu.Show(app.Latest, app.UpdateStatus, app.Busy, app.Checking);
            return (menu.Items[0].Text!, menu.NotSynced.Available ? menu.NotSynced.Text : null);
        }

        Assert.Equal(("7 files not synced, box:", "See the 7 files not synced, and why"), Menu("files not synced"));
        Assert.Equal(("1 file not synced, box:", "See the file not synced, and why"), Menu("own rclone"));
        Assert.Equal(("Up to date, box:", null), Menu("up to date"));

        // A service from before does not say which: nothing to lead to.
        var older = Samples.App("files not synced");
        using var menu = new TrayMenu();
        menu.Show(older.Latest! with { Status = older.Latest!.Status! with { NotSynced = null } }, older.UpdateStatus, older.Busy, older.Checking);
        Assert.False(menu.NotSynced.Available);
    });

    /// <summary>
    /// The text reads on the pages and the cards, light and dark: at least
    /// 4.5 to 1, as WCAG asks of text, also on a line under the pointer and
    /// on the chosen page's name, and the window's links on what is behind
    /// them. The cards stand apart from the page, and
    /// what is under the pointer or chosen from what is not.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheColours_Read_LightAndDark(bool dark) => Sta.Run(() =>
    {
        using var mode = ColorMode.Use(dark);
        if (mode.Unavailable)
        {
            return;
        }

        Assert.Equal(dark, Theme.Page.GetBrightness() < 0.5f);
        var problems = new List<string>();
        var texts = new[] { ("text", SystemColors.ControlText), ("subtle", Theme.Subtle), ("good", Theme.Good), ("busy", Theme.Busy), ("problem", Theme.Problem) };
        var backs = new[] { ("page", Theme.Page), ("card", Theme.Card), ("a line under the pointer", Theme.Shade(Theme.Card, 0.12f)) };
        foreach (var ((text, ink), (back, paper)) in texts.SelectMany(t => backs.Select(b => (t, b))))
        {
            if (Contrast(ink, paper) < 4.5)
            {
                problems.Add($"{text} ({ink}) on the {back} ({paper}): {Contrast(ink, paper):0.00} to 1");
            }
        }

        foreach (var (back, paper) in new[] { ("hover", Theme.Hover), ("selected", Theme.Selected), ("menu highlight", Theme.Shade(Theme.Card, 0.18f)) })
        {
            if (Contrast(SystemColors.ControlText, paper) < 4.5)
            {
                problems.Add($"text on the {back} ({paper}): {Contrast(SystemColors.ControlText, paper):0.00} to 1");
            }
        }

        using (var form = new MainForm(Samples.App("update ready")))
        {
            problems.AddRange(LinkProblems(form));
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
        Assert.True(Contrast(Theme.Card, Theme.Page) > 1.1, "the cards do not stand apart from the page");
        Assert.True(Contrast(Theme.Hover, Theme.Page) > 1.05, "what is under the pointer does not stand apart");
        Assert.True(Contrast(Theme.Selected, Theme.Page) > Contrast(Theme.Hover, Theme.Page), "the chosen page is no plainer than the one under the pointer");
    });

    /// <summary>
    /// Windows turns dark while the window is open, then light again (or the
    /// other way round): the window follows as it is, on the same page, with
    /// what was typed and not saved, the theme's colours swapped, every
    /// control's native window made anew (WinForms gives it its look then),
    /// its input fields drawn in the new mode, its links readable, and laid
    /// out as before.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheOpenWindow_FollowsWindowsIntoTheOtherModeAndBack_KeepingWhatIsTyped(bool startDark) => Sta.Run(() =>
    {
        using var mode = ColorMode.Use(startDark);
        if (mode.Unavailable)
        {
            return;
        }

        var app = Samples.App("syncing");
        using var form = new MainForm(app) { Opacity = 0 };
        form.PlaceOn(Screen.PrimaryScreen!);
        form.ShowSnapshot(app.Latest!);
        form.Show();
        form.ShowSettingsPage();
        Application.DoEvents();

        var folder = Descendants(form).OfType<TextBox>().Single(t => t.AccessibleName == "Drive folder");
        var remote = Descendants(form).OfType<ComboBox>().Single(c => c.AccessibleName == "rclone remote");
        var save = Descendants(form).OfType<Button>().Single(b => b.Text == "Save");
        folder.Text = @"D:\Elsewhere";
        remote.Text = "other:backup";
        Application.DoEvents();
        Assert.True(save.Enabled);

        // Controls in the theme's colours, which the system's do not change by
        // themselves; each stays in its colour.
        Func<Color>[] colours = [() => Theme.Good, () => Theme.Busy, () => Theme.Problem, () => Theme.Subtle];
        Func<Color>? ColourOf(Color color) => colours.FirstOrDefault(c => c() == color);
        var controls = Descendants(form).Select(c => (Control: c, Colour: ColourOf(c.ForeColor))).Where(c => c.Colour is not null).ToList();
        var activity = Descendants(form).OfType<ListView>().Single(l => l.AccessibleName == "Recent activity");
        var items = activity.Items.Cast<ListViewItem>().Select(i => (Item: i, Colour: ColourOf(i.ForeColor))).Where(i => i.Colour is not null).ToList();
        Assert.Contains(controls, c => c.Colour!() == Theme.Subtle);
        Assert.Contains(controls, c => c.Colour!() != Theme.Subtle);
        Assert.Contains(items, i => i.Colour!() == Theme.Busy);
        Assert.Contains(items, i => i.Colour!() == Theme.Problem);
        var bounds = form.Bounds;

        foreach (var dark in new[] { !startDark, startDark })
        {
            var handles = Descendants(form).Where(c => c.IsHandleCreated).ToDictionary(c => c, c => c.Handle);
            Theme.UseColorMode(dark ? SystemColorMode.Dark : SystemColorMode.Classic);
            if (Theme.Dark != dark)
            {
                return; // no dark mode here: before Windows 11, or high contrast
            }

            form.FollowColorMode();
            Application.DoEvents();

            var where = $"{(startDark ? "dark" : "light")} to {(dark ? "dark" : "light")}{(dark == startDark ? " again" : "")}";
            Assert.True(Shown(folder), $"{where}: not on the Settings page any more");
            Assert.Equal(@"D:\Elsewhere", folder.Text);
            Assert.Equal("other:backup", remote.Text);
            Assert.True(save.Enabled, $"{where}: the change is no longer there to save");
            Assert.Equal(bounds, form.Bounds);
            if (DwmGetWindowAttribute(form.Handle, 20, out var darkTitle, sizeof(int)) >= 0) // DWMWA_USE_IMMERSIVE_DARK_MODE
            {
                Assert.True(darkTitle != 0 == dark, $"{where}: the title bar is {(darkTitle != 0 ? "dark" : "light")}");
            }
            Assert.All(controls, c => Assert.Equal(c.Colour!(), c.Control.ForeColor));
            Assert.All(items, i => Assert.Equal(i.Colour!(), i.Item.ForeColor));
            Assert.All(handles, h => Assert.NotEqual(h.Value, h.Key.Handle));
            var layout = LayoutProblems(form).ToList();
            Assert.True(layout.Count == 0, $"{where}: " + string.Join(Environment.NewLine, layout));

            // Its fields and buttons as a window made in this mode draws them.
            using (var fresh = new MainForm(app) { Opacity = 0 })
            {
                fresh.PlaceOn(Screen.PrimaryScreen!);
                fresh.ShowSnapshot(app.Latest!);
                fresh.Show();
                fresh.ShowSettingsPage();
                fresh.Bounds = form.Bounds;
                Descendants(fresh).OfType<TextBox>().Single(t => t.AccessibleName == "Drive folder").Text = folder.Text;
                Descendants(fresh).OfType<ComboBox>().Single(c => c.AccessibleName == "rclone remote").Text = remote.Text;
                Application.DoEvents();

                // Each page, the Settings page last, where the window was.
                foreach (var page in Descendants(form).OfType<NavItem>().OrderBy(n => n.Text == "Settings").ToList())
                {
                    page.Checked = true;
                    Descendants(fresh).OfType<NavItem>().Single(n => n.Text == page.Text).Checked = true;
                    Application.DoEvents();
                    if (Pictures is { Length: > 0 })
                    {
                        Save(form, Path.Combine(Pictures, $"followed-{where}-{page.Text}.png".Replace(' ', '-')));
                    }

                    var made = DrawnControls(fresh);
                    var followed = DrawnControls(form);
                    Assert.True(
                        made.SequenceEqual(followed),
                        $"{where}, {page.Text} page: drawn as {string.Join(", ", followed)}, a window made {(dark ? "dark" : "light")} draws {string.Join(", ", made)}");
                }

                Assert.Equal(LinkColours(fresh), LinkColours(form));
            }

            var links = LinkProblems(form).ToList();
            Assert.True(links.Count == 0, $"{where}: " + string.Join(Environment.NewLine, links));
        }
    });

    /// <summary>
    /// The icon's menu is made once: made light and shown again after
    /// Windows turned dark (or the other way round), it is drawn as a menu
    /// made in that mode.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheTrayMenu_FollowsWindowsIntoTheOtherMode(bool startDark) => Sta.Run(() =>
    {
        using var mode = ColorMode.Use(startDark);
        if (mode.Unavailable)
        {
            return;
        }

        var app = Samples.App("files not synced");
        Bitmap Drawn(TrayMenu menu)
        {
            menu.Show(app.Latest, app.UpdateStatus, app.Busy, app.Checking);
            menu.Show(new Point(50, 50));
            Application.DoEvents();
            var picture = new Bitmap(menu.Width, menu.Height);
            menu.DrawToBitmap(picture, new Rectangle(Point.Empty, menu.Size));
            menu.Close();
            return picture;
        }

        using var kept = new TrayMenu { Opacity = 0, AutoClose = false };
        Drawn(kept).Dispose();
        Theme.UseColorMode(startDark ? SystemColorMode.Classic : SystemColorMode.Dark);
        Assert.Equal(!startDark, Theme.Dark);

        using var made = new TrayMenu { Opacity = 0, AutoClose = false };
        using var expected = Drawn(made);
        using var followed = Drawn(kept);
        Assert.Equal(expected.Size, followed.Size);
        var differ = Enumerable.Range(0, expected.Width * expected.Height)
            .Count(i => expected.GetPixel(i % expected.Width, i / expected.Width) != followed.GetPixel(i % expected.Width, i / expected.Width));
        Assert.True(differ == 0, $"{differ} of its pixels differ from a menu made {(startDark ? "light" : "dark")}");
    });

    /// <summary>
    /// The theme chosen in Settings: shown as it was saved, a change to it is
    /// one to save or discard as any other, and Save keeps what was chosen.
    /// </summary>
    [Fact]
    public void TheTheme_IsShownAsSaved_AndSavedAsChosen() => Sta.Run(() =>
    {
        var sample = Samples.App("syncing");
        var app = new FakeApp(sample.Latest! with { Saved = sample.Latest!.Saved with { Theme = AppTheme.Dark } }, sample.UpdateStatus);
        using var form = new MainForm(app) { Opacity = 0 };
        form.PlaceOn(Screen.PrimaryScreen!);
        form.ShowSnapshot(app.Latest!);
        form.Show();
        form.ShowSettingsPage();
        Application.DoEvents();

        var choices = Descendants(form).OfType<RadioButton>().Where(r => r.Text is "System" or "Light" or "Dark").ToDictionary(r => r.Text);
        var save = Descendants(form).OfType<Button>().Single(b => b.Text == "Save");
        var discard = Descendants(form).OfType<Button>().Single(b => b.Text == "Discard changes");
        Assert.Equal(3, choices.Count);
        Assert.True(choices.Values.All(Shown));
        Assert.Equal(["Dark"], choices.Values.Where(c => c.Checked).Select(c => c.Text));
        Assert.False(save.Enabled);

        choices["Light"].PerformClick();
        Application.DoEvents();
        Assert.Equal(["Light"], choices.Values.Where(c => c.Checked).Select(c => c.Text));
        Assert.True(save.Enabled);

        discard.PerformClick();
        Application.DoEvents();
        Assert.Equal(["Dark"], choices.Values.Where(c => c.Checked).Select(c => c.Text));

        choices["System"].PerformClick();
        Application.DoEvents();
        save.PerformClick();
        Application.DoEvents();
        Assert.Equal(AppTheme.System, Assert.Single(app.Applied).Theme);
    });

    /// <summary>
    /// A theme chosen as always light or always dark stays so when Windows'
    /// app mode is read again, as the app does when Windows changes it;
    /// System is Windows' mode.
    /// </summary>
    [Fact]
    public void AChosenTheme_StaysWhenWindowsIsReadAgain() => Sta.Run(() =>
    {
        try
        {
            foreach (var (theme, dark) in new[] { (AppTheme.Light, false), (AppTheme.Dark, true), (AppTheme.Light, false) })
            {
                Theme.UseColorMode(Theme.ModeFor(theme));
                if (Theme.Dark != dark)
                {
                    return; // no dark mode here: before Windows 11, or high contrast
                }

                Assert.False(Theme.UseColorMode(Theme.Mode));
                Assert.Equal(dark, Theme.Dark);
            }

            Theme.UseColorMode(Theme.ModeFor(null));
            Assert.Equal(SystemColorMode.System, Theme.Mode);
            Assert.Equal(Application.SystemColorMode == SystemColorMode.Dark, Theme.Dark);
            Assert.Equal(SystemColorMode.System, Theme.ModeFor(AppTheme.System));
        }
        finally
        {
            Theme.UseColorMode(SystemColorMode.Classic);
        }
    });

    /// <summary>
    /// On the page shown, at a place in each field, button, box and list:
    /// the colour drawn there.
    /// </summary>
    private static List<string> DrawnControls(Form form)
    {
        using var drawn = new Bitmap(form.Width, form.Height);
        form.DrawToBitmap(drawn, new Rectangle(Point.Empty, form.Size));
        var origin = form.PointToScreen(Point.Empty) - (Size)form.Location;
        var controls = Descendants(form).Where(c => Shown(c) && c is (TextBoxBase or ComboBox or ButtonBase or ListView) && InView(c)).ToList();
        Assert.Contains(controls, c => c is Button);
        return controls.Select(c =>
        {
            var inside = c switch
            {
                ButtonBase => new Point(4, c.Height / 2), // a button's face, a box's or a circle's edge, the page's highlight
                ListView => new Point(c.Width / 2, c.Height - 4),
                _ => new Point(c.Width * 3 / 4, c.Height / 2),
            };
            var point = form.PointToClient(c.PointToScreen(inside));
            return $"{Describe(c)} {drawn.GetPixel(point.X + origin.X, point.Y + origin.Y).ToArgb():X8}";
        }).ToList();
    }

    /// <summary>Whole within what holds it, all the way up: not scrolled out of a page, not under the window's edge.</summary>
    private static bool InView(Control control)
    {
        var bounds = control.RectangleToScreen(control.ClientRectangle);
        for (var parent = control.Parent; parent is not null; parent = parent.Parent)
        {
            if (!parent.RectangleToScreen(parent.ClientRectangle).Contains(bounds))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Each link whose text does not read on what is behind it: under 4.5 to 1.</summary>
    private static IEnumerable<string> LinkProblems(Control root) =>
        Descendants(root).OfType<LinkLabel>()
            .Where(l => Contrast(l.LinkColor, l.BackColor) < 4.5)
            .Select(l => $"{Describe(l)} ({l.LinkColor}) on {l.BackColor}: {Contrast(l.LinkColor, l.BackColor):0.00} to 1");

    /// <summary>Each link's colours, at rest and pressed.</summary>
    private static List<string> LinkColours(Control root) =>
        Descendants(root).OfType<LinkLabel>().Select(l => $"{Describe(l)} {l.LinkColor} {l.ActiveLinkColor}").ToList();

    /// <summary>WCAG's contrast ratio of two colours, 1 to 21.</summary>
    private static double Contrast(Color a, Color b)
    {
        static double Luminance(Color c)
        {
            static double Channel(int value) => value / 255.0 is var v && v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
            return (0.2126 * Channel(c.R)) + (0.7152 * Channel(c.G)) + (0.0722 * Channel(c.B));
        }

        var (la, lb) = (Luminance(a), Luminance(b));
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    /// <summary>
    /// The app drawn light or dark for a test, light again after. Tests of
    /// the window run one at a time, so no other sees the change.
    /// </summary>
    private sealed class ColorMode : IDisposable
    {
        private ColorMode(bool dark)
        {
            Theme.UseColorMode(dark ? SystemColorMode.Dark : SystemColorMode.Classic);
            Unavailable = dark && !Theme.Dark;
            Suffix = dark ? "-dark" : "";
        }

        /// <summary>Dark was asked for and Windows has none: before Windows 11, or high contrast.</summary>
        public bool Unavailable { get; }

        /// <summary>For the pictures' names.</summary>
        public string Suffix { get; }

        public static ColorMode Use(bool dark) => new(dark);

        public void Dispose() => Theme.UseColorMode(SystemColorMode.Classic);
    }

    /// <summary>A screen of each scale the PC has.</summary>
    private static IEnumerable<Screen> Scales() => Screen.AllScreens.DistinctBy(Dpi);

    private static uint Dpi(Screen screen)
    {
        var monitor = MonitorFromPoint(new Point(screen.Bounds.Left + 1, screen.Bounds.Top + 1), 2);
        return GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 ? dpi : 96;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(Point point, uint flags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);

    /// <summary>What a person would see cut off, squeezed or on top of something else.</summary>
    private static IEnumerable<string> LayoutProblems(Control root)
    {
        foreach (var control in Descendants(root).Where(Shown))
        {
            var parent = control.Parent!;
            var name = Describe(control);

            // Within what holds it (a page that scrolls holds more than it shows).
            if (parent is not ScrollableControl { AutoScroll: true } && parent is not Form)
            {
                var room = parent.ClientRectangle;
                room.Inflate(1, 1);
                if (!room.Contains(control.Bounds))
                {
                    yield return $"{name} at {control.Bounds} sticks out of its {Describe(parent)} ({parent.ClientSize.Width}x{parent.ClientSize.Height})";
                }
            }

            // All of its text.
            if (control is Label or ButtonBase && control.Text.Length > 0)
            {
                var needs = control.GetPreferredSize(new Size(control.Width, 0));
                if (needs.Height > control.Height + 1 || (control is ButtonBase && needs.Width > control.Width + 1))
                {
                    yield return $"{name} is {control.Width}x{control.Height} but its text needs {needs.Width}x{needs.Height}";
                }
            }

            if (control is TextBoxBase or ComboBox && control.Width < control.Font.Height * 8)
            {
                yield return $"{name} is {control.Width} px wide: too narrow to type in";
            }

            // No empty space: each row of a card as high as what is in it needs.
            if (control is Card card)
            {
                var heights = card.GetRowHeights();
                for (var row = 0; row < heights.Length; row++)
                {
                    var cells = card.Controls.Cast<Control>()
                        .Where(c => c.Visible && card.GetRow(c) == row && card.GetRowSpan(c) == 1)
                        .ToList();
                    var needs = cells.Count == 0 ? 0 : cells.Max(c => c.GetPreferredSize(new Size(c.Width, 0)).Height + c.Margin.Vertical);
                    if (heights[row] > needs + 2)
                    {
                        yield return $"row {row} of a card is {heights[row]} px high, but what is in it needs {needs} " +
                                     $"({string.Join(", ", cells.Select(Describe))})";
                    }
                }

                if (card.Height > heights.Sum() + card.Padding.Vertical + 2)
                {
                    yield return $"a card is {card.Height} px high, but its rows need {heights.Sum() + card.Padding.Vertical}";
                }
            }
        }

        foreach (var parent in Descendants(root).Prepend(root).Where(c => c == root || Shown(c)))
        {
            var children = parent.Controls.Cast<Control>().Where(c => c.Visible).ToList();
            for (var i = 0; i < children.Count; i++)
            {
                for (var j = i + 1; j < children.Count; j++)
                {
                    if (children[i].Bounds.IntersectsWith(children[j].Bounds))
                    {
                        yield return $"{Describe(children[i])} {children[i].Bounds} overlaps {Describe(children[j])} {children[j].Bounds}";
                    }
                }
            }
        }
    }

    /// <summary>Shown on screen: it and everything holding it are visible.</summary>
    private static bool Shown(Control control)
    {
        for (var c = control; c is not null; c = c.Parent)
        {
            if (!c.Visible)
            {
                return false;
            }
        }

        return true;
    }

    private static string Describe(Control control) =>
        $"{control.GetType().Name}{(control.Text is { Length: > 0 } text ? $" \"{(text.Length > 40 ? text[..40] + "..." : text)}\"" : "")}";

    private static IEnumerable<Control> Descendants(Control root)
    {
        foreach (Control child in root.Controls)
        {
            yield return child;
            foreach (var descendant in Descendants(child))
            {
                yield return descendant;
            }
        }
    }

    /// <summary>The window as it shows, and each page whole, scrolled part included.</summary>
    private static void Save(Form form, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var window = new Bitmap(form.Width, form.Height))
        {
            form.DrawToBitmap(window, new Rectangle(Point.Empty, form.Size));
            window.Save(path, ImageFormat.Png);
        }
    }

    /// <summary>The drive in each state the window shows differently.</summary>
    private static class Samples
    {
        public static readonly string[] Names =
        [
            "not set up", "up to date", "syncing", "offline", "rclone not found", "own rclone", "update ready", "long names",
            "checking the server", "rclone stopped", "files not synced",
        ];

        private const string Root = @"C:\Users\someone\OpenCfDrive";

        public static FakeApp App(string state)
        {
            var remote = state == "long names" ? "a-remote-with-a-long-name:photos/2026/holidays/the-summer-trip/edited" : "box:";
            var root = state == "long names" ? @"C:\Users\someone.with.a.long.name\Documents\Cloud drives\OpenCfDrive for the photos" : Root;
            var own = state == "own rclone";
            var saved = state == "not set up"
                ? new DriveSettings()
                : new DriveSettings { Remote = remote, SyncRoot = root, ManageRclone = !own, RcUser = own ? "opencfdrive" : null };
            var settings = new EffectiveSettings(
                new EffectiveSetting(root, SettingSource.SettingsFile, DriveSettingsFile.SyncRootVariable),
                state == "not set up"
                    ? new EffectiveSetting("", SettingSource.Default, DriveSettingsFile.RemoteVariable)
                    : new EffectiveSetting(remote, SettingSource.SettingsFile, DriveSettingsFile.RemoteVariable),
                new EffectiveSetting(DriveSettingsFile.DefaultRcUrl, SettingSource.Default, DriveSettingsFile.RcUrlVariable),
                ManageRclone: !own,
                RcUser: own ? "opencfdrive" : null,
                RcPassword: own ? "secret" : null);

            var running = state is not ("not set up" or "rclone not found");
            var rclone = state == "rclone not found"
                ? new RcloneProbeResult("run||", false, false, null,
                    "rclone was not found: it is not on PATH, and OpenCfDrive has not downloaded it.", null)
                : new RcloneProbeResult(own ? "url" : "run||", true, true, "v1.75.2", null, ["box", "a-remote-with-a-long-name"],
                    own ? null : new RcloneProgram(@"C:\Users\someone\AppData\Local\OpenCfDrive\rclone\rclone.exe", RcloneSource.Downloaded),
                    own ? null : @"C:\Users\someone\AppData\Roaming\rclone\rclone.conf");
            // What rclone said about the remote (the window asks for it otherwise).
            var info = state == "not set up"
                ? null
                : running
                    ? new RemoteInfo(SyncStatePaths.NormalizeRemote(remote), "webdav (nextcloud) at https://cloud.example.com/remote.php/dav/files/someone",
                        new RemoteSpace(10L << 30, 3L << 30, 7L << 30), null, null)
                    : new RemoteInfo(SyncStatePaths.NormalizeRemote(remote), null, null, null, "rclone was not found.");

            var activity = state switch
            {
                "syncing" => new SyncActivity(Sending: 3, Downloading: 1),
                "offline" => new SyncActivity(Waiting: 2),
                "up to date" or "update ready" or "long names" or "checking the server" => SyncActivity.None,
                "files not synced" => new SyncActivity(Failing: 7),
                _ => new SyncActivity(Failing: 1),
            };
            var status = running
                ? new ServiceStatus(
                    ProcessId: 4242,
                    StartedAt: DateTimeOffset.Now.AddHours(-3),
                    Version: "1.3.0",
                    SyncRoot: root,
                    Remote: remote,
                    RcUrl: "http://127.0.0.1:24858",
                    State: state == "offline" ? ServiceState.Offline : ServiceState.Syncing,
                    Detail: state == "offline"
                        ? "The server can't be reached (no such host is known). Files you downloaded still open; your changes wait for it."
                        : "The drive is registered with Explorer and connected.",
                    Registered: true,
                    Connected: true,
                    ItemsTracked: 1234,
                    BytesDownloaded: 52_000_000,
                    LogPath: @"C:\Users\someone\AppData\Local\OpenCfDrive\logs\OpenCfDrive.log",
                    RecentActivity: Activity(state == "long names" ? 0 : 40),
                    Rclone: own
                        ? new RcloneStatus(false, DriveSettingsFile.DefaultRcUrl, null, null, "v1.75.2", null, "Running", "rclone v1.75.2 answers.", null)
                        : state == "rclone stopped" // the service runs, its rclone does not: a running drive with a problem
                            ? new RcloneStatus(true, "http://127.0.0.1:24858", @"C:\Users\someone\AppData\Local\OpenCfDrive\rclone\rclone.exe",
                                nameof(RcloneSource.Downloaded), "v1.75.2", null, "Restarting", "rclone stopped (exit code 1). Starting it again in 30 s.",
                                @"C:\Users\someone\AppData\Local\OpenCfDrive\logs\rclone.log")
                            : new RcloneStatus(true, "http://127.0.0.1:24858", @"C:\Users\someone\AppData\Local\OpenCfDrive\rclone\rclone.exe",
                                nameof(RcloneSource.Downloaded), "v1.75.2", 5151, "Running", "rclone v1.75.2 runs (process 5151).",
                                @"C:\Users\someone\AppData\Local\OpenCfDrive\logs\rclone.log"),
                    Activity: activity,
                    Revision: 3,
                    FoldersKeptCurrent: 1240,
                    FoldersDueSoon: 37,
                    NotSynced: NotSynced().Take(activity.Failing).ToList())
                : null;

            var update = state == "update ready"
                ? new UpdateStatus(UpdateStage.Ready, "OpenCfDrive 1.4.0 is downloaded and ready to install.", new Version(1, 4, 0),
                    "https://github.com/owner/name/releases/tag/v1.4.0", DateTimeOffset.Now)
                : new UpdateStatus(UpdateStage.UpToDate, "You have the latest version.", CheckedAt: DateTimeOffset.Now);

            return new FakeApp(new DriveSnapshot(saved, null, settings, running, status, rclone, info), update)
            {
                Checking = state == "checking the server", // a "Sync now" under way
            };
        }

        public static TransferList Transfers()
        {
            var now = DateTimeOffset.Now;
            return new TransferList(
                [
                    new Transfer(101, TransferKind.Upload, "Videos/holiday-2026.mp4", 96_000_000, TransferState.Active, now, 48_000_000, 3_200_000),
                    new Transfer(102, TransferKind.Upload, "Budget draft.xlsx", 2_000_000, TransferState.Active, now),
                    new Transfer(103, TransferKind.Download, "Documents/report.pdf", 8_000_000, TransferState.Active, now, 6_500_000, 1_500_000),
                ],
                [
                    new Transfer(100, TransferKind.Upload, "Photos/IMG_2041.jpg", 4_000_000, TransferState.Done, now.AddMinutes(-1), 4_000_000),
                    new Transfer(99, TransferKind.Download, "contract.pdf", 300_000, TransferState.Done, now.AddMinutes(-9), 300_000),
                    new Transfer(98, TransferKind.Upload, "Backups/backup.zip", 300_000_000, TransferState.Failed, now.AddHours(-2), null, null,
                        "The server answered 413 Payload Too Large.", now.AddHours(22)),
                    new Transfer(120, TransferKind.Upload, "Documents/letter.docx", 40_000, TransferState.Waiting, now.AddHours(-2)),
                    .. Enumerable.Range(0, 20).Select(i => new Transfer(
                        97 - i, TransferKind.Upload, $"Documents/A folder with a long name/a file whose name is rather long as well {i}.docx",
                        20_000, TransferState.Done, now.AddHours(-3 - i), 20_000)),
                ]);
        }

        /// <summary>Files that could not be synced, newest first: a failed upload among them.</summary>
        private static IEnumerable<NotSyncedItem> NotSynced()
        {
            var now = DateTimeOffset.Now;
            yield return new NotSyncedItem("Documents/Work/report.docx", "Upload failed. The server answered 507 Insufficient Storage.",
                now.AddMinutes(-2), now.AddMinutes(9.5));
            yield return new NotSyncedItem("Old name", "Renaming it on the server failed. The server answered 423 Locked.", now.AddMinutes(-5));
            yield return new NotSyncedItem("Backups/backup.zip", "Upload failed. The server answered 413 Payload Too Large.", now.AddHours(-2), now.AddHours(22));
            yield return new NotSyncedItem(
                "Documents/A folder with a long name/Quarterly report with a long name.xlsx",
                "Upload failed. Access to the path 'Quarterly report with a long name.xlsx' is denied, as another program or a setting keeps it from being read.",
                now.AddHours(-3), now.AddMinutes(1));
            yield return new NotSyncedItem("Photos/New album", "Creating the folder on the server failed. The server answered 403 Forbidden.", now.AddHours(-4));
            yield return new NotSyncedItem("notes.txt", "Upload failed. The server answered 500 Internal Server Error.", now.AddHours(-5), now.AddHours(1));
            yield return new NotSyncedItem("Photos/IMG_2042.jpg", "Upload failed. The server answered 413 Payload Too Large.", now.AddHours(-6), now.AddHours(20));
        }

        private static List<ActivityEntry> Activity(int count) => Enumerable.Range(0, count)
            .Select(i => new ActivityEntry(
                DateTimeOffset.Now.AddMinutes(i - count),
                i % 7 == 3 ? "Warning" : i % 11 == 5 ? "Error" : "Information",
                i % 3 == 0
                    ? $"Uploaded 'Documents/Projects/A folder with a long name/report-{i}.docx' (1.2 MB) after the server answered slowly"
                    : $"Downloaded 'photo-{i}.jpg'"))
            .ToList();
    }

    private sealed class FakeApp(DriveSnapshot latest, UpdateStatus update) : IDriveApp
    {
        public DriveSnapshot? Latest { get; } = latest;

        public bool Busy => false;

        public bool Checking { get; init; }

        public Version CurrentVersion { get; } = new(1, 3, 0);

        public UpdateStatus UpdateStatus { get; } = update;

        public Task CheckForUpdatesAsync() => Task.CompletedTask;

        public Task InstallUpdateAsync(bool ask = false) => Task.CompletedTask;

        public Task StartAsync() => Task.CompletedTask;

        public Task StopAsync() => Task.CompletedTask;

        public Task RestartAsync() => Task.CompletedTask;

        public Task SyncNowAsync() => Task.CompletedTask;

        /// <summary>The settings saved, in order.</summary>
        public List<DriveSettings> Applied { get; } = [];

        public Task<string?> ApplySettingsAsync(DriveSettings settings, DriveChange change)
        {
            Applied.Add(settings);
            return Task.FromResult<string?>(null);
        }

        public Task<string?> DownloadRcloneAsync(IProgress<string> progress) => Task.FromResult<string?>(null);

        public void OpenFolder()
        {
        }

        public void ShowItem(string path)
        {
        }

        public void ShowWindow(bool settings = false)
        {
        }

        public void OpenLog()
        {
        }

        public void OpenRcloneLog()
        {
        }

        public void Open(string target)
        {
        }
    }

    /// <summary>
    /// Windows Forms needs a single-threaded apartment; and the app is aware
    /// of each screen's scale (PerMonitorV2), so the window is too.
    /// </summary>
    private static class Sta
    {
        // A nested DoEvents pump alone can uninstall the WinForms context
        // between queries. Keep the real dispatcher for the entire test.
        public static void RunHistory(Action action) => Run(() =>
        {
            using var loop = new ApplicationContext();
            using var dispatcher = new Control();
            _ = dispatcher.Handle;
            dispatcher.BeginInvoke(() =>
            {
                try { action(); }
                finally { loop.ExitThread(); }
            });
            Application.Run(loop);
        });

        public static void Run(Action action)
        {
            ExceptionDispatchInfo? failure = null;
            var thread = new Thread(() =>
            {
                try
                {
                    // As ApplicationConfiguration.Initialize does in the app; once a
                    // process has chosen, the thread is made aware all the same.
                    Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                    SetThreadDpiAwarenessContext(-4); // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2

                    // What a window's code throws fails the test, instead of
                    // a dialog on the screen that waits for someone.
                    Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException, threadScope: true);
                    action();
                }
                catch (Exception ex)
                {
                    failure = ExceptionDispatchInfo.Capture(ex);
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            Application.EnableVisualStyles(); // as the app does: themed buttons, the sizes they really have
            thread.Start();
            thread.Join();
            failure?.Throw();
        }

        [DllImport("user32.dll")]
        private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    }
}

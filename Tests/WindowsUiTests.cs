#if WINDOWS
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;

namespace ClipJoin.Tests;

// Exercise the compiled BAML, bindings and event handlers on a real WPF dispatcher.
public class WindowsUiTests
{
    [Fact]
    public void WindowsLoadAndPreserveUserSelections()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var main = new MainWindow();
                var input = Control<TextBox>(main, "InputPathTextBox");
                var output = Control<TextBox>(main, "OutputPathTextBox");
                input.Text = @"D:\shows";
                Assert.Equal(@"D:\shows_out", output.Text);
                output.Text = @"D:\publish";
                input.Text = @"D:\shows2";
                Assert.Equal(@"D:\publish", output.Text);
                Assert.False(Control<Button>(main, "CancelBtn").IsEnabled);
                CheckMergeProgress(main);
                main.Close();

                var settings = new SettingsWindow();
                settings.ShowAiSettings();
                Assert.True(Control<TabItem>(settings, "AiTab").IsSelected);
                Assert.Equal(AppSettings.Load().CompressCovers, Control<CheckBox>(settings, "CompressCoversBox").IsChecked);
                Assert.Equal(AppSettings.Load().KeepSourceSizes, Control<CheckBox>(settings, "KeepSourceSizesBox").IsChecked);
                Assert.Equal(AppSettings.Load().MaxConcurrentGroups, Control<ComboBox>(settings, "ConcurrentGroupsBox").SelectedIndex);
                settings.Close();

                var analysis = new FolderAnalysis
                {
                    Groups = [new() { Name = "A", VideoFiles = ["1.mp4", "2.mp4"] },
                              new() { Name = "B", VideoFiles = ["3.mp4"] }]
                };
                var manual = new ManualSortWindow(analysis);
                var files = Control<ListBox>(manual, "FileListBox");
                var first = files.Items[0];
                files.SelectedIndex = 0;
                Control<Button>(manual, "MoveDownBtn").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Same(first, files.Items[1]);
                var groups = Control<ComboBox>(manual, "GroupComboBox");
                groups.SelectedIndex = 1;
                Assert.Single(files.Items);
                groups.SelectedIndex = 0;
                Assert.Same(first, files.Items[1]);
                Assert.Equal("1.mp4", analysis.Groups[0].VideoFiles[0]);
                manual.Close();

                var conflict = new ConflictDialog([new("A", "A.mp4")]);
                Assert.True(Control<RadioButton>(conflict, "RadioSkip").IsChecked);
                conflict.Close();
                var subdir = new SubdirConfirmDialog(1, [("A", 2)]);
                Assert.Single(Control<ItemsControl>(subdir, "GroupList").Items);
                subdir.Close();
                var result = new MergeResultDialog(new MergeSummary { SkippedCount = 1 }, "");
                Assert.Contains("跳过", Control<TextBlock>(result, "TitleText").Text);
                result.Close();

                var timeout = new MergeResultDialog(new MergeSummary
                {
                    SucceededCount = 1,
                    Failed = [new("A", "单片超时") { TimedOut = true }, new("B", "整批超时") { NotStarted = true }]
                }, "");
                Assert.Contains("超时", Control<TextBlock>(timeout, "TitleText").Text);
                Assert.Equal("0", Control<TextBlock>(timeout, "FailCount").Text);
                Assert.Equal("1", Control<TextBlock>(timeout, "TimeoutCount").Text);
                Assert.Equal("1", Control<TextBlock>(timeout, "NotStartedCount").Text);
                Assert.Contains("【未开始】B", Control<TextBox>(timeout, "DetailsText").Text);
                timeout.Close();
            }
            catch (Exception ex) { failure = ex; }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "WPF initialization timed out");
        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static void CheckMergeProgress(MainWindow main)
    {
        var update = typeof(MainWindow).GetMethod("UpdateProgress",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .CreateDelegate<Action<MergeProgress>>(main);
        update(new MergeProgress { IsPreflight = true, PreflightProcessed = 1, TotalFiles = 7828 });
        Assert.Contains("1 / 7828", Control<TextBlock>(main, "StatusText").Text);
        Assert.Equal("<1%", Control<TextBlock>(main, "TotalPercentText").Text);

        var first = new ActiveMerge(1, new string('片', 150), "正在转码", 0.2, TimeSpan.FromMinutes(150),
            TimeSpan.FromMinutes(90), TimeSpan.FromSeconds(67), default, default, TimeSpan.FromHours(3), 78);
        var second = first with { Index = 2, Name = "B", EstimatedTranscode = TimeSpan.FromMinutes(195) };
        var tasks = Control<ItemsControl>(main, "ActiveTasks");
        var status = Control<TextBlock>(main, "StatusText");
        var time = Control<TextBlock>(main, "TimeText");
        // Read the fields used by the template separately from its hover-only protection limit.
        static string Field(object row, string name) => Assert.IsType<string>(row.GetType().GetProperty(name)!.GetValue(row));
        update(new MergeProgress
        {
            ActiveGroups = [first, second], BatchDuration = new TimeSpan(370, 15, 8),
            BatchTimeLimit = new TimeSpan(444, 18, 10), BatchElapsed = first.Elapsed
        });
        Assert.Equal("整批素材 370 小时 15 分钟", status.Text);
        Assert.Contains("已用 00:01:07", time.Text);
        Assert.Contains("测速中", time.Text);
        Assert.DoesNotContain("444:18:10", status.Text + time.Text);
        Assert.Contains("整批超时保护上限 444:18:10", Assert.IsType<string>(status.ToolTip));
        Assert.Equal(2, tasks.Items.Count);
        Assert.Contains("78 集视频需转码", Field(tasks.Items[0], "Plan"));
        Assert.Contains("测速中", Field(tasks.Items[0], "Plan"));
        Assert.Contains("本片共 150 分钟", Field(tasks.Items[0], "Details"));
        Assert.DoesNotContain("03:00:00", Field(tasks.Items[0], "Plan") + Field(tasks.Items[0], "Details"));
        Assert.Contains("本片超时保护上限 03:00:00", Field(tasks.Items[0], "LimitTip"));
        Assert.Contains("预计用时 195 分钟", Field(tasks.Items[1], "Plan"));
        Assert.DoesNotContain("超时", Field(tasks.Items[1], "Plan"));

        var copy = first with { TranscodeDuration = default, VideoTranscodeCount = 0 };
        update(new MergeProgress
        {
            ActiveGroups = [copy, copy with { Index = 2, AudioAdjustedCount = 80, KeepsSourceSizes = true }],
            BatchTimeLimit = TimeSpan.FromHours(18), EstimatedRemaining = TimeSpan.FromMinutes(50)
        });
        Assert.Equal("视频直接复制", Field(tasks.Items[0], "Plan"));
        Assert.Contains("保留原分辨率，仅调整 80 集音频", Field(tasks.Items[1], "Plan"));
        Assert.Contains("预计剩余 00:50:00", time.Text);

        update(new MergeProgress
        {
            ActiveGroups = [second with { Elapsed = TimeSpan.FromMinutes(166) }],
            BatchTimeLimit = TimeSpan.FromHours(18), BatchElapsed = TimeSpan.FromHours(17),
            EstimatedRemaining = TimeSpan.FromHours(2)
        });
        Assert.Single(tasks.Items);
        Assert.Contains("本片临近超时", Field(tasks.Items[0], "Plan"));
        Assert.Contains("整批临近超时", time.Text);
        update(new MergeProgress { IsComplete = true });
        Assert.Empty(tasks.Items);
        Assert.Null(status.ToolTip);
    }

    private static T Control<T>(Window window, string name) => Assert.IsType<T>(window.FindName(name));
}
#endif

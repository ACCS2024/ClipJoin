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
                main.Close();

                var settings = new SettingsWindow();
                settings.ShowAiSettings();
                Assert.True(Control<TabItem>(settings, "AiTab").IsSelected);
                Assert.Equal(AppSettings.Load().CompressCovers, Control<CheckBox>(settings, "CompressCoversBox").IsChecked);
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
            }
            catch (Exception ex) { failure = ex; }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "WPF initialization timed out");
        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static T Control<T>(Window window, string name) => Assert.IsType<T>(window.FindName(name));
}
#endif

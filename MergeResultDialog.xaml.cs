using System.Windows;
using System.Windows.Media;
using ClipJoin.Services;

namespace ClipJoin;

public partial class MergeResultDialog : Window
{
    private readonly string _outputPath;

    public MergeResultDialog(MergeSummary summary, string outputPath)
    {
        InitializeComponent();
        _outputPath = outputPath;

        SuccessCount.Text = summary.SucceededCount.ToString();
        SkipCount.Text = summary.SkippedCount.ToString();
        var failuresOnly = summary.Failed.Count - summary.TimedOutCount - summary.NotStartedCount;
        FailCount.Text = failuresOnly.ToString();
        if (failuresOnly > 0)
            FailCount.Foreground = Brushes.Firebrick;
        TimeoutCount.Text = summary.TimedOutCount.ToString();
        NotStartedCount.Text = summary.NotStartedCount.ToString();
        if (summary.TimedOutCount > 0) TimeoutSection.Visibility = Visibility.Visible;
        if (summary.NotStartedCount > 0) NotStartedSection.Visibility = Visibility.Visible;

        TitleText.Text = summary switch
        {
            { NotStartedCount: > 0 } => "整批超时，部分任务未开始",
            { TimedOutCount: > 0 } => "合并结束，有任务超时",
            { TotalHandled: 0 } => "没有需要处理的任务",
            { HasFailures: false, SucceededCount: 0 } => "所有任务均已跳过",
            { HasFailures: false, SkippedCount: > 0 } => "合并完成，部分任务已跳过",
            { HasFailures: false } => "全部合并完成",
            { SucceededCount: 0, SkippedCount: 0 } => "所有任务均失败",
            { SucceededCount: 0 } => "部分任务失败，其余已跳过",
            _ => "合并结束，部分任务失败"
        };

        var elapsed = VideoMergeService.FormatTimeSpan(summary.TotalElapsed);
        SubtitleText.Text = $"共 {summary.TotalHandled} 个任务，耗时 {elapsed}";
        if (summary.Warnings.Count > 0)
            SubtitleText.Text += $"，有 {summary.Warnings.Count} 条提醒";

        if (summary.CompressedCovers > 0)
            SubtitleText.Text += "\n" + summary.CoverSummary;

        if (summary.HasFailures || summary.Warnings.Count > 0)
        {
            MinHeight = Math.Min(360, MaxHeight);
            IconText.Text = "⚠";
            IconBorder.Background = Brushes.PapayaWhip;
            var failures = summary.Failed.Select(f =>
            {
                var state = f.NotStarted ? "未开始" : f.TimedOut ? "超时" : "失败";
                return $"【{state}】{f.GroupName}\n{f.ErrorMessage}";
            });
            var warnings = summary.Warnings.Select(message => $"【提醒】{message}");
            DetailsText.Text = string.Join("\n\n", failures.Concat(warnings));
            DetailsSection.Visibility = Visibility.Visible;
        }
        else if (summary.SucceededCount == 0)
        {
            IconText.Text = "ℹ";
            IconBorder.Background = Brushes.AliceBlue;
        }
        else
        {
            IconText.Text = "✓";
            IconBorder.Background = Brushes.Honeydew;
        }
    }

    private void OpenFolderBtn_Click(object sender, RoutedEventArgs e) => OutputFolder.Open(this, _outputPath);
}

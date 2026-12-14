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
        FailCount.Text = summary.Failed.Count.ToString();
        if (summary.HasFailures)
            FailCount.Foreground = Brushes.Firebrick;

        TitleText.Text = summary switch
        {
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
            var failures = summary.Failed.Select(f => $"【失败】{f.GroupName}\n{f.ErrorMessage}");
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

using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using ClipJoin.Services;
using Microsoft.Win32;
using static ClipJoin.Services.VideoMergeService;

namespace ClipJoin;

public partial class MainWindow : Window
{
    private readonly VideoMergeService _mergeService = new();
    private readonly AiSortService _aiSortService = new();
    private CancellationTokenSource? _operation;
    private bool _closing;
    private FolderAnalysis? _sortedAnalysis;
    private string _lastSuggestion = "";
    private string _lastOutputPath = "";

    public MainWindow()
    {
        InitializeComponent();
        var assembly = typeof(MainWindow).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        VersionText.Text = "ClipJoin v" + (version?.Split('+')[0].TrimStart('v') ?? assembly.GetName().Version?.ToString(3));
        RefreshStatus();
    }

    private void RefreshStatus()
    {
        var ready = FFmpegHelper.IsAvailable();
        ToolsStatus.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
        FFmpegWarningBorder.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;
        FFmpegStatusText.Text = "缺少 FFmpeg 或 FFprobe，安装后即可合并。";
        StartBtn.IsEnabled = ready && _operation == null;
        CoverStatus.Text = AppSettings.Load().CompressCovers ? "封面压缩已开启" : "封面按原图复制";
    }

    private void InputPathTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_operation != null) return;
        ResetOrder();
        ProgressSection.Visibility = OpenOutputBtn.Visibility = Visibility.Collapsed;
        FooterText.Text = "就绪";
        var input = InputPathTextBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(OutputPathTextBox.Text) && OutputPathTextBox.Text != _lastSuggestion)
            return; // Keep an explicitly chosen destination when the input changes.

        try
        {
            _lastSuggestion = Path.IsPathFullyQualified(input) ? FolderScanner.GetDefaultOutputPath(input) : "";
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            _lastSuggestion = ""; // Let the user finish editing before validating the path.
        }
        OutputPathTextBox.Text = _lastSuggestion;
    }

    private void BrowseInput_Click(object sender, RoutedEventArgs e) =>
        BrowseFolder(InputPathTextBox, "选择包含视频的文件夹");

    private void BrowseOutput_Click(object sender, RoutedEventArgs e) =>
        BrowseFolder(OutputPathTextBox, "选择输出文件夹");

    private void BrowseFolder(TextBox target, string title)
    {
        if (_operation != null) return;
        var dialog = new OpenFolderDialog { Title = title };
        if (dialog.ShowDialog(this) == true) target.Text = dialog.FolderName;
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        e.Effects = _operation == null ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        e.Handled = true;
        if (_operation != null || e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } paths)
            return;

        var position = e.GetPosition(OutputPathTextBox);
        var target = new Rect(OutputPathTextBox.RenderSize).Contains(position) ? OutputPathTextBox : InputPathTextBox;
        var path = paths[0];
        target.Text = File.Exists(path) ? Path.GetDirectoryName(path) ?? "" : path;
        if (paths.Length > 1)
            FooterText.Text = "已使用第一项所在的目录，请确认路径。";
    }

    private async Task RunAsync(string name, Func<CancellationToken, Task> work)
    {
        if (_operation != null) return;
        using var operation = new CancellationTokenSource();
        _operation = operation;
        PathPanel.IsEnabled = SettingsBtn.IsEnabled = InstallFFmpegBtn.IsEnabled =
            AiSortBtn.IsEnabled = ManualSortBtn.IsEnabled = StartBtn.IsEnabled = ExportBtn.IsEnabled = false;
        CancelBtn.IsEnabled = true;
        ProgressSection.Visibility = Visibility.Collapsed;
        FooterText.Text = name + "…";
        try
        {
            await work(operation.Token);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            FooterText.Text = "已取消";
            ProgressSection.Visibility = Visibility.Collapsed;
            AppendLog($"已取消{name}，已输出的文件会保留。");
        }
        catch (Exception ex)
        {
            FooterText.Text = name + "失败";
            ProgressSection.Visibility = Visibility.Collapsed;
            AppendLog(ex.Message, error: true);
            if (!_closing) MessageBox.Show(this, ex.Message, FooterText.Text, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _operation = null;
            CancelBtn.IsEnabled = false;
            PathPanel.IsEnabled = SettingsBtn.IsEnabled = InstallFFmpegBtn.IsEnabled =
                AiSortBtn.IsEnabled = ManualSortBtn.IsEnabled = ExportBtn.IsEnabled = true;
            if (_closing) Close();
            else
            {
                RefreshStatus();
                if (FooterText.Text.EndsWith('…')) FooterText.Text = "就绪";
            }
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_operation == null) return;
        CancelBtn.IsEnabled = false;
        FooterText.Text = "正在取消…";
        _operation.Cancel();
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_operation == null) return;
        e.Cancel = true;
        if (_closing) return;
        if (!_operation.IsCancellationRequested &&
            MessageBox.Show(this, "当前操作尚未完成。取消操作并退出？", "退出 ClipJoin",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        // The nested message loop can finish the work while the confirmation is open.
        if (_operation == null)
        {
            e.Cancel = false;
            return;
        }
        _closing = true;
        Cancel_Click(this, new RoutedEventArgs());
    }

    private async void InstallFFmpeg_Click(object sender, RoutedEventArgs e) =>
        await RunAsync("安装 FFmpeg", async token =>
        {
            var progress = new Progress<(string message, double percent)>(p =>
            {
                if (_operation?.Token != token || token.IsCancellationRequested) return;
                FFmpegStatusText.Text = p.message;
                FooterText.Text = $"安装 FFmpeg  {p.percent:F0}%";
            });
            await FFmpegHelper.DownloadAndInstallAsync(progress, token);
            AppendLog("FFmpeg 和 FFprobe 安装成功。");
            FooterText.Text = "安装完成";
        });

    private async Task<FolderAnalysis> ScanAsync(CancellationToken token)
    {
        var input = InputPathTextBox.Text.Trim();
        if (input.Length == 0) throw new InvalidOperationException("请先选择输入文件夹。");

        FooterText.Text = "正在扫描输入文件夹…";
        var analysis = await Task.Run(() => FolderScanner.Analyze(input, token), token);
        token.ThrowIfCancellationRequested();
        if (analysis.Groups.Count == 0)
        {
            ResetOrder();
            throw new InvalidOperationException("输入目录及其一级子目录中没有找到视频文件。");
        }
        foreach (var warning in analysis.ScanWarnings) AppendLog(warning, error: true);
        if (_sortedAnalysis == null) return analysis;
        if (analysis.ApplyOrder(_sortedAnalysis) is { } ordered) return ordered;
        ResetOrder();
        throw new InvalidOperationException("视频列表已变化，已清除过期顺序。请重新排序，或直接使用自然顺序合并。");
    }

    private void ResetOrder()
    {
        _sortedAnalysis = null;
        OrderLabel.Text = "自然排序";
    }

    private async void Start_Click(object sender, RoutedEventArgs e) =>
        await RunAsync("合并", async token =>
        {
            var analysis = await ScanAsync(token);
            var output = OutputPathTextBox.Text.Trim();
            if (output.Length == 0)
                OutputPathTextBox.Text = output = FolderScanner.GetDefaultOutputPath(analysis.InputPath);

            var plan = await Task.Run(() => new MergePlan(analysis, output, token), token);
            token.ThrowIfCancellationRequested();
            if (analysis.Mode == FolderMode.SubDirectory)
            {
                var groups = analysis.Groups.Select(group =>
                {
                    var source = group.SourceDir == analysis.InputPath ? "当前目录" : Path.GetFileName(group.SourceDir);
                    return ($"{source} → {group.Name}.mp4", group.VideoFiles.Count);
                });
                if (new SubdirConfirmDialog(analysis.Groups.Count, groups) { Owner = this }.ShowDialog() != true)
                    return;
            }

            var settings = AppSettings.Load();
            var resolution = ChooseResolution(plan, settings);
            if (resolution == null) return;
            token.ThrowIfCancellationRequested();
            LogTextBox.Document.Blocks.Clear();
            AppendLog($"输入目录　{analysis.InputPath}\n输出目录　{plan.OutputPath}");
            AppendLog($"共 {analysis.Groups.Count} 组，{analysis.Groups.Sum(g => g.VideoFiles.Count)} 个视频，{OrderLabel.Text}。" +
                (settings.CompressCovers ? "自动压缩封面。" : "复制原图。"));
            foreach (var warning in analysis.ScanWarnings) AppendLog(warning, error: true);
            if (plan.Conflicts.Count > 0)
            {
                var action = resolution switch
                {
                    ConflictResolution.Rename => "自动重命名",
                    ConflictResolution.Overwrite => "覆盖",
                    _ => "跳过"
                };
                AppendLog($"发现 {plan.Conflicts.Count} 个同名文件，处理方式为{action}。");
            }

            _lastOutputPath = plan.OutputPath;
            OpenOutputBtn.Visibility = Visibility.Collapsed;
            ProgressSection.Visibility = Visibility.Visible;
            UpdateProgress(new MergeProgress { StatusMessage = "准备合并", TotalFolders = analysis.Groups.Count });
            var progress = new Progress<MergeProgress>(p =>
            {
                if (_operation?.Token == token && !token.IsCancellationRequested) UpdateProgress(p);
            });
            MergeSummary summary;
            try
            {
                summary = await Task.Run(() => _mergeService.MergeAsync(plan, progress, resolution.Value, token,
                    settings.CompressCovers, settings.MaxConcurrentGroups, settings.KeepSourceSizes), token);
            }
            finally
            {
                // A cancelled batch can still have completed videos and a partial log.
                if (!_closing && Directory.Exists(plan.OutputPath)) OpenOutputBtn.Visibility = Visibility.Visible;
            }
            if (_closing) return;
            FooterText.Text = $"成功 {summary.SucceededCount}，跳过 {summary.SkippedCount}，" +
                $"失败 {summary.Failed.Count - summary.TimedOutCount - summary.NotStartedCount}";
            if (summary.TimedOutCount > 0) FooterText.Text += $"，超时 {summary.TimedOutCount}";
            if (summary.NotStartedCount > 0) FooterText.Text += $"，未开始 {summary.NotStartedCount}";
            new MergeResultDialog(summary, plan.OutputPath) { Owner = this }.ShowDialog();
        });

    private ConflictResolution? ChooseResolution(MergePlan plan, AppSettings settings)
    {
        if (plan.Conflicts.Count == 0) return ConflictResolution.Ask;
        if (settings.DefaultConflictResolution != ConflictResolution.Ask) return settings.DefaultConflictResolution;

        var dialog = new ConflictDialog(plan.Conflicts) { Owner = this };
        if (dialog.ShowDialog() != true) return null;
        if (dialog.RememberChoice)
        {
            settings.DefaultConflictResolution = dialog.SelectedResolution;
            try { settings.Save(); }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"无法保存偏好，本次选择仍然有效。\n{ex.Message}", "设置未保存",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        return dialog.SelectedResolution;
    }

    private void UpdateProgress(MergeProgress p)
    {
        var preflight = p.IsPreflight && p.TotalFiles > 0;
        var running = !p.IsComplete && !p.IsPreflight && (p.ActiveGroups.Count > 0 || p.BatchTimeLimit > TimeSpan.Zero);
        var percent = preflight ? 100.0 * p.PreflightProcessed / p.TotalFiles : p.TotalPercent;
        TotalBarRow.Visibility = preflight || running ? Visibility.Visible : Visibility.Collapsed;
        TotalLabel.Text = preflight ? "预检进度" : "总进度";
        TotalProgressBar.Value = Math.Clamp(percent, 0, 100);
        TotalPercentText.Text = PercentText(TotalProgressBar.Value);

        StatusText.Text = p.StatusMessage;
        StatusText.ToolTip = running ? LimitTip("整批", p.BatchTimeLimit) : null;
        TimeText.Text = p.IsComplete ? $"总耗时 {FormatTimeSpan(p.Elapsed)}" : "";
        TimeText.ClearValue(TextBlock.ForegroundProperty);
        if (preflight)
        {
            StatusText.Text = $"正在分析视频　{p.PreflightProcessed} / {p.TotalFiles}";
            TimeText.Text = $"预检已用 {FormatTimeSpan(p.Elapsed)}";
        }
        else if (running)
        {
            var duration = p.BatchDuration;
            StatusText.Text = duration <= TimeSpan.Zero ? "整批素材时长未知" :
                duration.TotalHours < 1 ? $"整批素材 {MediaLength(duration)}" :
                $"整批素材 {(int)duration.TotalHours} 小时" + (duration.Minutes > 0 ? $" {duration.Minutes} 分钟" : "");
            var remaining = p.EstimatedRemaining > TimeSpan.Zero
                ? $"预计剩余 {FormatTimeSpan(p.EstimatedRemaining)}" : "测速中…";
            TimeText.Text = $"已用 {FormatTimeSpan(p.BatchElapsed)}　{remaining}";
            if (NearTimeout(p.BatchTimeLimit, p.BatchElapsed, p.EstimatedRemaining))
            {
                TimeText.Text += "　整批临近超时";
                TimeText.Foreground = Brushes.Firebrick;
            }
        }

        // Each snapshot contains all active groups in queue order. Keep the two rows
        // stable even when FFmpeg reports alternating progress from different groups.
        while (ActiveTasks.Items.Count > p.ActiveGroups.Count)
            ActiveTasks.Items.RemoveAt(ActiveTasks.Items.Count - 1);
        for (int i = 0; i < p.ActiveGroups.Count; i++)
        {
            var row = DescribeTask(p.ActiveGroups[i]);
            if (i == ActiveTasks.Items.Count) ActiveTasks.Items.Add(row);
            else if (!row.Equals(ActiveTasks.Items[i])) ActiveTasks.Items[i] = row;
        }
        CurrentTaskText.Text = p.ActiveGroups.Count == 0 ? p.CurrentTask : "";
        CurrentTaskText.Visibility = CurrentTaskText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        FooterText.Text = p.IsPreflight ? "正在检查素材，预检不占合并时限" :
            $"已处理 {p.CompletedFolders}/{p.TotalFolders} 个任务" +
            (p.ActiveGroups.Count > 1 ? $"　并发处理 {p.ActiveGroups.Count} 部" : "");
        if (!string.IsNullOrEmpty(p.LogMessage)) AppendLog(p.LogMessage, p.IsGroupError);
    }

    private static string? LimitTip(string scope, TimeSpan limit) => limit <= TimeSpan.Zero ? null :
        $"{scope}超时保护上限 {FormatTimeSpan(limit)}（时、分、秒）\n达到上限会自动停止。预计用时按处理速度另算。";

    // An unstable early estimate alone should never trigger a timeout warning.
    private static bool NearTimeout(TimeSpan limit, TimeSpan elapsed, TimeSpan remaining, TimeSpan transcode = default) =>
        limit > TimeSpan.Zero && elapsed >= limit * 0.9 && elapsed < limit &&
        (remaining > limit - elapsed || transcode > limit);

    private sealed record TaskDisplay(string Name, string Stage, double Percent, string PercentText,
        string Plan, string Details, string? LimitTip, bool MayTimeout);

    private static TaskDisplay DescribeTask(ActiveMerge task)
    {
        var duration = task.Duration > TimeSpan.Zero ? $"本片共 {MediaLength(task.Duration)}" : "本片时长未知";
        var plan = task.KeepsSourceSizes ? "保留原分辨率" : "视频直接复制";
        if (task.VideoTranscodeCount > 0)
        {
            plan = (task.KeepsSourceSizes ? "保留原分辨率，" : "") + $"{task.VideoTranscodeCount} 集视频需转码";
            if (task.TranscodeDuration > TimeSpan.Zero)
            {
                plan += $"（{MediaLength(task.TranscodeDuration)}）";
                plan += task.EstimatedTranscode > TimeSpan.Zero
                    ? $"预计用时 {MediaLength(task.EstimatedTranscode)}" : "测速中…";
            }
            else plan += "，转码时长未知";
        }
        else if (task.AudioAdjustedCount > 0)
            plan += $"，仅调整 {task.AudioAdjustedCount} 集音频";

        var detail = $"　{duration}　已用 {FormatTimeSpan(task.Elapsed)}";
        if (task.EstimatedRemaining > TimeSpan.Zero) detail += $"　预计剩余 {FormatTimeSpan(task.EstimatedRemaining)}";
        var mayTimeout = NearTimeout(task.TimeLimit, task.Elapsed, task.EstimatedRemaining, task.EstimatedTranscode);
        if (mayTimeout) plan = "本片临近超时　" + plan;
        var percent = Math.Clamp(task.Percent, 0, 100);
        return new TaskDisplay($"{task.Index}. {task.Name}", task.CurrentTask, percent, PercentText(percent),
            plan, detail, LimitTip("本片", task.TimeLimit), mayTimeout);
    }

    private static string PercentText(double value) => value is > 0 and < 1 ? "<1%" : $"{Math.Floor(value)}%";

    private static string MediaLength(TimeSpan value) => value.TotalSeconds < 60
        ? $"{Math.Ceiling(value.TotalSeconds)} 秒" : $"{value.TotalMinutes:0.#} 分钟";

    private void AppendLog(string message, bool error = false)
    {
        LogPlaceholder.Visibility = Visibility.Collapsed;
        var blocks = LogTextBox.Document.Blocks;
        while (blocks.Count >= 400) blocks.Remove(blocks.FirstBlock);
        var paragraph = new Paragraph(new Run(message)) { Margin = new Thickness(0, 2, 0, 2) };
        if (error) paragraph.Foreground = Brushes.Firebrick;
        blocks.Add(paragraph);
        LogTextBox.ScrollToEnd();
    }

    private async void AiSort_Click(object sender, RoutedEventArgs e)
    {
        var settings = AppSettings.Load();
        if (!settings.IsConfigured)
        {
            if (MessageBox.Show(this, "尚未配置 AI 接口。现在打开设置？", "AI 排序",
                MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                OpenSettings(ai: true);
            return;
        }

        await RunAsync("AI 排序", async token =>
        {
            var analysis = await ScanAsync(token);
            var groups = analysis.Groups.ToList();
            int succeeded = 0, failed = 0;
            for (int i = 0; i < groups.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var group = groups[i];
                if (group.VideoFiles.Count < 2) continue;
                FooterText.Text = $"AI 排序 {i + 1}/{groups.Count}　{group.Name}";
                try
                {
                    var files = await _aiSortService.SortFilesAsync(group.VideoFiles, settings, token);
                    groups[i] = group with { VideoFiles = files };
                    AppendLog($"{group.Name} 排序完成　" + string.Join(" → ", files.Take(10).Select(Path.GetFileName)) +
                        (files.Count > 10 ? " …" : ""));
                    succeeded++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failed++;
                    AppendLog($"{group.Name} 排序失败，保留原顺序。{ex.Message}", error: true);
                }
            }
            token.ThrowIfCancellationRequested();
            if (succeeded > 0)
            {
                _sortedAnalysis = analysis with { Groups = groups };
                OrderLabel.Text = failed == 0 ? "AI 排序" : "部分使用 AI 排序";
            }
            FooterText.Text = failed + succeeded == 0 ? "各组只有一个视频，无需排序" : $"排序成功 {succeeded} 组，失败 {failed} 组";
            if (failed > 0)
                MessageBox.Show(this, $"{FooterText.Text}。失败的组保留原顺序，请通过手动排序检查。", "AI 排序",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
        });
    }

    private async void ManualSort_Click(object sender, RoutedEventArgs e) =>
        await RunAsync("手动排序", async token =>
        {
            var analysis = await ScanAsync(token);
            var window = new ManualSortWindow(analysis) { Owner = this };
            if (window.ShowDialog() != true || window.Result == null) return;
            _sortedAnalysis = window.Result;
            OrderLabel.Text = "手动排序";
            FooterText.Text = "已确认播放顺序";
            AppendLog("已保存本次手动排序，合并将使用确认后的顺序。");
        });

    private void OpenOutput_Click(object sender, RoutedEventArgs e) => OutputFolder.Open(this, _lastOutputPath);

    private void Settings_Click(object sender, RoutedEventArgs e) => OpenSettings(ai: false);

    private void OpenSettings(bool ai)
    {
        var window = new SettingsWindow { Owner = this };
        if (ai) window.ShowAiSettings();
        window.ShowDialog();
        RefreshStatus();
    }

    private async void ExportLog_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "导出 AI 错误日志", Filter = "文本文件 (*.txt)|*.txt",
            FileName = $"ClipJoin_AI_Errors_{DateTime.Now:yyyyMMdd_HHmmss}.txt"
        };
        if (dialog.ShowDialog(this) != true) return;
        await RunAsync("导出 AI 错误日志", async token =>
        {
            var file = dialog.FileName;
            await Task.Run(() => AiSortService.ExportLogs(file, token), token);
            FooterText.Text = $"日志已导出到 {file}";
        });
    }
}

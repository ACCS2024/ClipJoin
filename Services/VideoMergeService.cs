using System.Diagnostics;

namespace ClipJoin.Services;

/// <summary>Runs one batch sequentially. MediaMerger bounds concurrency inside each group.</summary>
public sealed class VideoMergeService
{
    public FolderAnalysis AnalyzeFolder(string inputPath, CancellationToken cancellationToken = default)
        => FolderScanner.Analyze(inputPath, cancellationToken);

    public static string GetDefaultOutputPath(string inputPath) => FolderScanner.GetDefaultOutputPath(inputPath);

    public static List<ConflictItem> ScanConflicts(FolderAnalysis analysis, string outputPath)
        => [.. new MergePlan(analysis, outputPath).Conflicts];

    public Task<MergeSummary> MergeAsync(FolderAnalysis analysis, string outputPath,
        IProgress<MergeProgress> progress, ConflictResolution conflictResolution = ConflictResolution.Ask,
        CancellationToken cancellationToken = default, bool compressCovers = true)
        => MergeAsync(new MergePlan(analysis, outputPath, cancellationToken), progress, conflictResolution,
            cancellationToken, compressCovers);

    public async Task<MergeSummary> MergeAsync(MergePlan plan, IProgress<MergeProgress> progress,
        ConflictResolution conflictResolution = ConflictResolution.Ask,
        CancellationToken cancellationToken = default, bool compressCovers = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var ffmpeg = FFmpegHelper.FindFFmpeg() ?? throw new InvalidOperationException("请先安装 FFmpeg。");
        if (FFmpegHelper.FindFFprobe() == null)
            throw new InvalidOperationException("缺少 FFprobe，请重新安装 FFmpeg。");

        Directory.CreateDirectory(plan.OutputPath);
        var groups = plan.Analysis.Groups;
        var watch = Stopwatch.StartNew();
        var failed = new List<FailedGroup>();
        var warnings = plan.Analysis.ScanWarnings.ToList();
        int succeeded = 0, skipped = 0, compressed = 0;
        long savedBytes = 0;
        var log = new BatchLog(plan.OutputPath, warnings);
        log.Write($"ClipJoin 合并日志  {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        log.Write($"输出目录：{plan.OutputPath}，共 {groups.Count} 个任务，封面压缩：{(compressCovers ? "开" : "关")}");
        log.Write($"FFmpeg：{ffmpeg}");
        foreach (var warning in plan.Analysis.ScanWarnings) log.Write(warning);

        try
        {
            for (int i = 0; i < groups.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var group = groups[i];
                log.Write($"\n[任务 {i + 1}/{groups.Count}] {group.Name}  {group.SourceDir}");
                for (int j = 0; j < group.VideoFiles.Count; j++)
                    log.Write($"  {j + 1}. {Path.GetFileName(group.VideoFiles[j])}");

                void Report(string task, double percent, string? message = null, bool done = false, bool error = false)
                {
                    var units = done ? i + 1 : i + Math.Clamp(percent, 0, 100) / 100;
                    progress.Report(new MergeProgress
                    {
                        StatusMessage = $"{i + 1}/{groups.Count}  {group.Name}",
                        CurrentTask = task, CompletedFolders = done ? i + 1 : i, TotalFolders = groups.Count,
                        FolderPercent = percent, TotalPercent = units * 100 / groups.Count,
                        Elapsed = watch.Elapsed, EstimatedRemaining = EstimateRemaining(watch.Elapsed, units, groups.Count),
                        LogMessage = message, IsGroupError = error
                    });
                }

                try
                {
                    var (file, skip, overwrite) = plan.Resolve(group, conflictResolution, cancellationToken);
                    var name = Path.GetFileName(file);
                    if (skip)
                    {
                        skipped++;
                        log.Write($"  跳过已存在的文件：{name}");
                        Report("已跳过", 100, $"跳过已存在的文件：{name}", done: true);
                        continue;
                    }

                    var preview = string.Join(" → ", group.VideoFiles.Take(8).Select(Path.GetFileName));
                    if (group.VideoFiles.Count > 8) preview += " …";
                    Report("准备合并", 0, $"{name}（共 {group.VideoFiles.Count} 集）\n{preview}");
                    await MediaMerger.MergeAsync(ffmpeg, group, file, overwrite,
                        (task, percent, message) => Report(task, percent, message), log.Write, cancellationToken);
                    succeeded++;

                    // Once the video has been committed, a cover failure is a warning, never a failed video.
                    var prefix = plan.Analysis.Mode == FolderMode.SubDirectory ? Path.GetFileNameWithoutExtension(file) + "_" : "";
                    for (var j = 0; j < group.ImageFiles.Count; j++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var source = group.ImageFiles[j];
                        Report($"正在处理封面 {j + 1}/{group.ImageFiles.Count}", 95 + 5.0 * j / group.ImageFiles.Count);
                        try
                        {
                            var result = await CoverExporter.ExportAsync(ffmpeg, source, plan.OutputPath, prefix,
                                compressCovers, cancellationToken);
                            if (result.Warning != null) warnings.Add($"{group.Name} · {Path.GetFileName(source)}：{result.Warning}");
                            if (result.SavedBytes > 0)
                            {
                                compressed++;
                                savedBytes += result.SavedBytes;
                            }
                            log.Write($"  封面：{Path.GetFileName(source)} → {Path.GetFileName(result.Path)}，" +
                                $"{result.OriginalBytes:N0} → {result.OutputBytes:N0} 字节 {result.Warning}");
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            var warning = $"{group.Name} · 封面 {Path.GetFileName(source)} 未能复制：{ex.Message}";
                            warnings.Add(warning);
                            log.Write(warning);
                        }
                    }
                    Report("合并完成", 100, $"已生成 {name}", done: true);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failed.Add(new FailedGroup(group.Name, ex.Message));
                    var message = $"{group.Name} 失败：{ex.Message}";
                    log.Write(message);
                    Report("任务失败", 0, message, done: true, error: true);
                }
            }
        }
        catch (OperationCanceledException)
        {
            log.Write("用户已取消操作，保留已完成的文件。");
            throw;
        }
        finally
        {
            watch.Stop();
            log.Write($"成功 {succeeded}，跳过 {skipped}，失败 {failed.Count}，耗时 {FormatTimeSpan(watch.Elapsed)}");
            log.Write($"已压缩 {compressed} 张封面，共节省 {savedBytes:N0} 字节。");
            log.Dispose();
        }

        var summary = new MergeSummary
        {
            SucceededCount = succeeded, SkippedCount = skipped, Failed = failed, Warnings = warnings,
            TotalElapsed = watch.Elapsed, CompressedCovers = compressed, SavedCoverBytes = savedBytes
        };
        var counts = $"成功 {succeeded}，跳过 {skipped}，失败 {failed.Count}，提醒 {warnings.Count}";
        progress.Report(new MergeProgress
        {
            StatusMessage = "批处理结束", CurrentTask = counts, CompletedFolders = groups.Count,
            TotalFolders = groups.Count, TotalPercent = 100, FolderPercent = 100, Elapsed = watch.Elapsed,
            LogMessage = counts + (compressed > 0 ? "\n" + summary.CoverSummary : "") +
                         (log.FileName != null ? $"\n日志已保存到 {log.FileName}" : "")
        });
        return summary;
    }

    private static TimeSpan EstimateRemaining(TimeSpan elapsed, double completed, int total) =>
        completed <= 0 ? TimeSpan.Zero :
        TimeSpan.FromSeconds(Math.Clamp(elapsed.TotalSeconds * (total - completed) / completed, 0, TimeSpan.MaxValue.TotalSeconds - 1));

    public static string FormatTimeSpan(TimeSpan ts) => ts.TotalHours >= 1
        ? $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}"
        : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
}

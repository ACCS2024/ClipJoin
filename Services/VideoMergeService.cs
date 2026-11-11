using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ClipJoin.Services;

/// <summary>
/// Progress information reported during the merge operation.
/// </summary>
public class MergeProgress
{
    public string StatusMessage { get; init; } = "";
    public string CurrentTask { get; init; } = "";
    public int CompletedFolders { get; init; }
    public int TotalFolders { get; init; }
    public double FolderPercent { get; init; }
    public double TotalPercent { get; init; }
    public TimeSpan Elapsed { get; init; }
    public TimeSpan EstimatedRemaining { get; init; }
    public string? LogMessage { get; init; }
    /// <summary>True when the current group just failed (so UI can highlight it).</summary>
    public bool IsGroupError { get; init; }
}

/// <summary>
/// A single group-level failure recorded during the merge.
/// </summary>
public record FailedGroup(string GroupName, string ErrorMessage);

/// <summary>
/// Summary returned by <see cref="VideoMergeService.MergeAsync"/> after the whole batch completes.
/// </summary>
public class MergeSummary
{
    public int SucceededCount { get; init; }
    public int SkippedCount { get; init; }
    public IReadOnlyList<FailedGroup> Failed { get; init; } = [];
    public TimeSpan TotalElapsed { get; init; }

    public bool HasFailures => Failed.Count > 0;
    public bool IsFullSuccess => Failed.Count == 0 && SkippedCount == 0;
    public int TotalHandled => SucceededCount + SkippedCount + Failed.Count;
}

/// <summary>
/// Determines how to handle output files that already exist.
/// </summary>
public enum ConflictResolution
{
    /// <summary>Ask the user before starting.</summary>
    Ask,
    /// <summary>Skip groups whose output file already exists.</summary>
    Skip,
    /// <summary>Overwrite existing output files.</summary>
    Overwrite,
    /// <summary>Auto-rename the new output file (e.g. name_2.mp4).</summary>
    Rename
}

/// <summary>
/// Describes a single output file conflict detected in pre-flight.
/// </summary>
public record ConflictItem(string GroupName, string OutputFile);

/// <summary>
/// Indicates whether the input folder contains video files directly or in subdirectories.
/// </summary>
public enum FolderMode
{
    /// <summary>Video files are directly in the selected folder.</summary>
    Direct,
    /// <summary>Multiple subdirectories each contain video files.</summary>
    SubDirectory
}

/// <summary>
/// Result of analyzing the input folder structure.
/// </summary>
public class FolderAnalysis
{
    public FolderMode Mode { get; init; }
    public List<MergeGroup> Groups { get; init; } = [];
}

/// <summary>
/// A group of video files to be merged into a single output file.
/// </summary>
public class MergeGroup
{
    public string Name { get; init; } = "";
    public string SourceDir { get; init; } = "";
    public List<string> VideoFiles { get; init; } = [];
    public List<string> ImageFiles { get; init; } = [];
}

/// <summary>
/// Core service for analyzing folders and merging video files using FFmpeg.
/// </summary>
public class VideoMergeService
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".flv", ".ts", ".m4v", ".mpg", ".mpeg"
    };

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp"
    };

    /// <summary>
    /// Analyzes the input folder to determine the mode and discover merge groups.
    /// </summary>
    public FolderAnalysis AnalyzeFolder(string inputPath)
    {
        var directVideos = GetVideoFiles(inputPath);
        var directImages = GetImageFiles(inputPath);
        var subDirs = Directory.GetDirectories(inputPath);

        // Check subdirectories for video files
        var subGroups = new List<MergeGroup>();
        foreach (var subDir in subDirs.OrderBy(d => d, NaturalStringComparer.Instance))
        {
            var videos = GetVideoFiles(subDir);
            if (videos.Count > 0)
            {
                subGroups.Add(new MergeGroup
                {
                    Name = Path.GetFileName(subDir),
                    SourceDir = subDir,
                    VideoFiles = videos,
                    ImageFiles = GetImageFiles(subDir)
                });
            }
        }

        // If subdirectories contain videos, use subdirectory mode
        if (subGroups.Count > 0)
        {
            // Also include root-level videos as a group if any
            if (directVideos.Count > 0)
            {
                var rootName = Path.GetFileName(inputPath.TrimEnd(
                    Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                subGroups.Insert(0, new MergeGroup
                {
                    Name = SafeFileName(rootName),
                    SourceDir = inputPath,
                    VideoFiles = directVideos,
                    ImageFiles = directImages
                });
            }

            return new FolderAnalysis
            {
                Mode = FolderMode.SubDirectory,
                Groups = subGroups
            };
        }

        // Direct mode: video files in the folder itself
        var folderName = SafeFileName(Path.GetFileName(
            inputPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));

        return new FolderAnalysis
        {
            Mode = FolderMode.Direct,
            Groups =
            [
                new MergeGroup
                {
                    Name = folderName,
                    SourceDir = inputPath,
                    VideoFiles = directVideos,
                    ImageFiles = directImages
                }
            ]
        };
    }

    /// <summary>
    /// Sanitizes a string for use as a file/folder name by replacing illegal characters.
    /// </summary>
    private static string SafeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "output";

        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        return string.IsNullOrWhiteSpace(safe) ? "output" : safe;
    }

    /// <summary>
    /// Gets the default output path: a sibling directory with "_out" suffix.
    /// </summary>
    public static string GetDefaultOutputPath(string inputPath)
    {
        var trimmed = inputPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var root = Path.GetPathRoot(inputPath);

        // Special-case drive/UNC roots: e.g. "D:\" → "D:\root_out"
        if (string.Equals(trimmed, root?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
        {
            var driveLetter = trimmed.Replace(":", "").Replace("\\", "").Replace("/", "");
            var safeName = string.IsNullOrWhiteSpace(driveLetter) ? "root" : driveLetter;
            return Path.Combine(root!, safeName + "_out");
        }

        var parent = Path.GetDirectoryName(trimmed);
        var folderName = Path.GetFileName(trimmed);
        return Path.Combine(parent ?? trimmed, folderName + "_out");
    }

    /// <summary>
    /// Scans expected output paths and returns any that already exist (pre-flight check).
    /// </summary>
    public static List<ConflictItem> ScanConflicts(FolderAnalysis analysis, string outputPath)
    {
        var result = new List<ConflictItem>();
        foreach (var group in analysis.Groups)
        {
            var outputFile = Path.Combine(outputPath, group.Name + ".mp4");
            if (File.Exists(outputFile))
                result.Add(new ConflictItem(group.Name, outputFile));
        }
        return result;
    }

    /// <summary>
    /// Returns a non-conflicting path by appending _2, _3, … until free.
    /// </summary>
    private static string GetNonConflictingPath(string path)
    {
        var dir = Path.GetDirectoryName(path)!;
        var nameNoExt = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        int n = 2;
        string candidate;
        do { candidate = Path.Combine(dir, $"{nameNoExt}_{n++}{ext}"); }
        while (File.Exists(candidate));
        return candidate;
    }

    /// <summary>
    /// Executes the merge operation for all groups in the analysis.
    /// </summary>
    public async Task<MergeSummary> MergeAsync(
        FolderAnalysis analysis,
        string outputPath,
        IProgress<MergeProgress> progress,
        ConflictResolution conflictResolution = ConflictResolution.Overwrite,
        CancellationToken cancellationToken = default)
    {
        var ffmpeg = FFmpegHelper.FindFFmpeg()
                     ?? throw new InvalidOperationException("FFmpeg 未找到，请先安装 FFmpeg");

        if (FFmpegHelper.FindFFprobe() == null)
            throw new InvalidOperationException("FFprobe 未找到，请确保 FFmpeg 完整安装（需包含 ffprobe）");

        var totalGroups = analysis.Groups.Count;
        var stopwatch = Stopwatch.StartNew();
        var sessionLog = new StringBuilder();
        var failedGroups = new List<FailedGroup>();
        int succeededCount = 0;
        int skippedCount = 0;

        Directory.CreateDirectory(outputPath);

        // Session log header
        var sessionStart = DateTime.Now;
        sessionLog.AppendLine($"ClipJoin 合并日志");
        sessionLog.AppendLine($"时间: {sessionStart:yyyy-MM-dd HH:mm:ss}");
        sessionLog.AppendLine($"输出目录: {outputPath}");
        sessionLog.AppendLine($"模式: {analysis.Mode}");
        sessionLog.AppendLine($"任务数: {totalGroups}");
        sessionLog.AppendLine($"FFmpeg: {ffmpeg}");
        sessionLog.AppendLine(new string('═', 60));

        for (int i = 0; i < totalGroups; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var group = analysis.Groups[i];
            var basePercent = (double)i / totalGroups * 100;

            // --- Detailed file order log ---
            sessionLog.AppendLine();
            sessionLog.AppendLine($"[任务 {i + 1}/{totalGroups}] {group.Name}");
            sessionLog.AppendLine($"  源目录: {group.SourceDir}");
            sessionLog.AppendLine($"  文件数: {group.VideoFiles.Count}");
            sessionLog.AppendLine($"  排序后文件列表 (自然排序):");
            for (int fi = 0; fi < group.VideoFiles.Count; fi++)
            {
                sessionLog.AppendLine($"    {fi + 1,4}. {Path.GetFileName(group.VideoFiles[fi])}");
            }

            // Report file order to UI log
            var orderLogLines = new StringBuilder();
            orderLogLines.AppendLine($"[{DateTime.Now:HH:mm:ss}] ─── 任务 {i + 1}/{totalGroups}: {group.Name} ───");
            orderLogLines.Append($"[{DateTime.Now:HH:mm:ss}] 文件顺序 ({group.VideoFiles.Count} 个):");
            for (int fi = 0; fi < group.VideoFiles.Count; fi++)
            {
                orderLogLines.Append($"\n[{DateTime.Now:HH:mm:ss}]   {fi + 1,3}. {Path.GetFileName(group.VideoFiles[fi])}");
            }

            progress.Report(new MergeProgress
            {
                StatusMessage = $"正在合并: {group.Name}",
                CurrentTask = $"正在处理第 {i + 1}/{totalGroups} 个任务: {group.Name}",
                CompletedFolders = i,
                TotalFolders = totalGroups,
                FolderPercent = 0,
                TotalPercent = basePercent,
                Elapsed = stopwatch.Elapsed,
                EstimatedRemaining = EstimateRemaining(stopwatch.Elapsed, i, totalGroups),
                LogMessage = orderLogLines.ToString()
            });

            var outputFile = Path.Combine(outputPath, group.Name + ".mp4");

            // ── Conflict resolution ────────────────────────────────────────
            if (File.Exists(outputFile))
            {
                switch (conflictResolution)
                {
                    case ConflictResolution.Skip:
                        sessionLog.AppendLine($"[任务 {i + 1}/{totalGroups}] {group.Name} — 跳过（文件已存在）");
                        progress.Report(new MergeProgress
                        {
                            StatusMessage = $"跳过: {group.Name}",
                            CurrentTask = $"文件已存在，跳过: {group.Name}.mp4",
                            CompletedFolders = i + 1,
                            TotalFolders = totalGroups,
                            FolderPercent = 100,
                            TotalPercent = (double)(i + 1) / totalGroups * 100,
                            Elapsed = stopwatch.Elapsed,
                            EstimatedRemaining = EstimateRemaining(stopwatch.Elapsed, i + 1, totalGroups),
                            LogMessage = $"[{DateTime.Now:HH:mm:ss}] ⏭ 跳过已存在: {group.Name}.mp4"
                        });
                        skippedCount++;
                        continue;

                    case ConflictResolution.Rename:
                        var renamedPath = GetNonConflictingPath(outputFile);
                        progress.Report(new MergeProgress
                        {
                            StatusMessage = $"重命名输出: {group.Name}",
                            CurrentTask = $"输出已存在，将写入: {Path.GetFileName(renamedPath)}",
                            CompletedFolders = i,
                            TotalFolders = totalGroups,
                            FolderPercent = 0,
                            TotalPercent = (double)i / totalGroups * 100,
                            Elapsed = stopwatch.Elapsed,
                            EstimatedRemaining = EstimateRemaining(stopwatch.Elapsed, i, totalGroups),
                            LogMessage = $"[{DateTime.Now:HH:mm:ss}] 📄 输出重命名: {group.Name}.mp4 → {Path.GetFileName(renamedPath)}"
                        });
                        sessionLog.AppendLine($"  输出重命名: {group.Name}.mp4 → {Path.GetFileName(renamedPath)}");
                        outputFile = renamedPath;
                        break;

                    // ConflictResolution.Overwrite: fall through, -y flag handles overwrite
                }
            }
            // ──────────────────────────────────────────────────────────────

            try
            {
            if (group.VideoFiles.Count == 1)
            {
                sessionLog.AppendLine($"  操作: 单文件复制");
                sessionLog.AppendLine($"  输出: {outputFile}");

                progress.Report(new MergeProgress
                {
                    StatusMessage = $"正在复制: {group.Name}",
                    CurrentTask = $"单文件复制: {Path.GetFileName(group.VideoFiles[0])}",
                    CompletedFolders = i,
                    TotalFolders = totalGroups,
                    FolderPercent = 50,
                    TotalPercent = basePercent + 50.0 / totalGroups,
                    Elapsed = stopwatch.Elapsed,
                    EstimatedRemaining = EstimateRemaining(stopwatch.Elapsed, i + 0.5, totalGroups),
                    LogMessage = $"[{DateTime.Now:HH:mm:ss}] 单文件模式，直接复制: {Path.GetFileName(group.VideoFiles[0])}"
                });

                File.Copy(group.VideoFiles[0], outputFile, true);
                sessionLog.AppendLine($"  结果: 复制成功");
            }
            else if (group.VideoFiles.Count > 1)
            {
                await ConcatVideosAsync(ffmpeg, group, outputFile, i, totalGroups,
                    stopwatch, progress, sessionLog, cancellationToken);
            }

            // Copy images from source to output
            CopyImages(group, outputPath, analysis.Mode);

            progress.Report(new MergeProgress
            {
                StatusMessage = $"已完成: {group.Name}",
                CurrentTask = $"已完成第 {i + 1}/{totalGroups} 个任务",
                CompletedFolders = i + 1,
                TotalFolders = totalGroups,
                FolderPercent = 100,
                TotalPercent = (double)(i + 1) / totalGroups * 100,
                Elapsed = stopwatch.Elapsed,
                EstimatedRemaining = EstimateRemaining(stopwatch.Elapsed, i + 1, totalGroups),
                LogMessage = $"[{DateTime.Now:HH:mm:ss}] ✅ 完成合并: {group.Name} → {Path.GetFileName(outputFile)}"
            });

            sessionLog.AppendLine($"  完成时间: {DateTime.Now:HH:mm:ss}");
            succeededCount++;
            }
            catch (OperationCanceledException)
            {
                // User cancelled — rethrow immediately, do not swallow
                throw;
            }
            catch (Exception groupEx)
            {
                failedGroups.Add(new FailedGroup(group.Name, groupEx.Message));
                sessionLog.AppendLine($"  结果: 失败 — {groupEx.Message}");

                progress.Report(new MergeProgress
                {
                    StatusMessage = $"失败: {group.Name}",
                    CurrentTask = $"任务失败，继续处理下一个...",
                    CompletedFolders = i + 1,
                    TotalFolders = totalGroups,
                    FolderPercent = 0,
                    TotalPercent = (double)(i + 1) / totalGroups * 100,
                    Elapsed = stopwatch.Elapsed,
                    EstimatedRemaining = EstimateRemaining(stopwatch.Elapsed, i + 1, totalGroups),
                    LogMessage = $"[{DateTime.Now:HH:mm:ss}] ❌ 任务失败: {group.Name} — {groupEx.Message}",
                    IsGroupError = true
                });
            }
        }

        stopwatch.Stop();

        var failedSummary = failedGroups.Count > 0
            ? $"\n失败任务 ({failedGroups.Count}):\n" + string.Join("\n", failedGroups.Select(f => $"  • {f.GroupName}: {f.ErrorMessage}"))
            : "";

        sessionLog.AppendLine();
        sessionLog.AppendLine(new string('═', 60));
        sessionLog.AppendLine($"全部完成，总耗时: {FormatTimeSpan(stopwatch.Elapsed)}");
        sessionLog.AppendLine($"成功: {succeededCount}，跳过: {skippedCount}，失败: {failedGroups.Count}");
        if (failedGroups.Count > 0)
        {
            sessionLog.AppendLine("失败任务:");
            foreach (var f in failedGroups)
                sessionLog.AppendLine($"  • {f.GroupName}: {f.ErrorMessage}");
        }

        // Save session log file to output directory
        SaveSessionLog(outputPath, sessionStart, sessionLog);

        var summaryIcon = failedGroups.Count == 0 ? "🎉" : failedGroups.Count < totalGroups ? "⚠️" : "❌";
        var summaryMsg = failedGroups.Count == 0
            ? $"全部完成！共处理 {totalGroups} 个任务"
            : $"完成 {succeededCount}，失败 {failedGroups.Count}，跳过 {skippedCount}；详情见日志";

        progress.Report(new MergeProgress
        {
            StatusMessage = $"{summaryIcon} 批处理完成",
            CurrentTask = summaryMsg,
            CompletedFolders = totalGroups,
            TotalFolders = totalGroups,
            FolderPercent = 100,
            TotalPercent = 100,
            Elapsed = stopwatch.Elapsed,
            EstimatedRemaining = TimeSpan.Zero,
            LogMessage = $"[{DateTime.Now:HH:mm:ss}] {summaryIcon} {summaryMsg}，总耗时: {FormatTimeSpan(stopwatch.Elapsed)}\n" +
                         $"[{DateTime.Now:HH:mm:ss}] 📄 日志已保存到输出目录"
        });

        return new MergeSummary
        {
            SucceededCount = succeededCount,
            SkippedCount = skippedCount,
            Failed = failedGroups,
            TotalElapsed = stopwatch.Elapsed
        };
    }

    /// <summary>
    /// Saves a detailed session log to the output directory for post-mortem debugging.
    /// </summary>
    private static void SaveSessionLog(string outputPath, DateTime sessionStart, StringBuilder sessionLog)
    {
        try
        {
            var logFileName = $"ClipJoin_log_{sessionStart:yyyyMMdd_HHmmss}.txt";
            var logFilePath = Path.Combine(outputPath, logFileName);
            File.WriteAllText(logFilePath, sessionLog.ToString(), Encoding.UTF8);
        }
        catch
        {
            // Logging failure should never block the main workflow
        }
    }

    // Share of a group's progress bar taken by each phase.
    private const double SegmentPhaseEnd = 60;   // 0–60 %   remux/normalise every episode to .ts (parallel)
    private const double ConcatPhaseEnd = 65;    // 60–65 %  concatenate .ts segments
    private const double Mp4PhaseEnd = 90;       // 65–90 %  .ts → .mp4
                                                 // 90–100 % integrity verification

    /// <summary>
    /// Merges all episodes of <paramref name="group"/> into <paramref name="outputFile"/>.
    ///
    /// Pipeline (episodes → .ts → merged.ts → .mp4) with these guarantees:
    ///  • Audio is never blindly stream-copied: every episode is probed first and only episodes
    ///    whose audio matches the merged track are copied, the rest are normalised
    ///    (<see cref="AudioPlan"/>).
    ///  • The result is written to a temporary file and fully verified (complete audio decode +
    ///    duration sanity) before it replaces <paramref name="outputFile"/>. A bad merge is
    ///    retried once in "safe mode" (all audio re-encoded) and otherwise reported as failed;
    ///    a corrupt file is never delivered.
    /// </summary>
    private async Task ConcatVideosAsync(
        string ffmpegPath,
        MergeGroup group,
        string outputFile,
        int groupIndex,
        int totalGroups,
        Stopwatch stopwatch,
        IProgress<MergeProgress> progress,
        StringBuilder sessionLog,
        CancellationToken cancellationToken)
    {
        var count = group.VideoFiles.Count;
        var tempDir = Path.Combine(Path.GetTempPath(), $"clipjoin_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        var tsListFile = Path.Combine(tempDir, "concat.txt");
        var mergedTs = Path.Combine(tempDir, "merged.ts");
        var partFile = outputFile + ".part";   // same directory → final Move is an atomic rename

        var logLock = new object();
        void Log(string line) { lock (logLock) sessionLog.AppendLine(line); }

        void Report(string task, double folderPct, string? logMessage = null) =>
            progress.Report(new MergeProgress
            {
                StatusMessage = $"正在合并: {group.Name}",
                CurrentTask = task,
                CompletedFolders = groupIndex,
                TotalFolders = totalGroups,
                FolderPercent = folderPct,
                TotalPercent = (groupIndex + folderPct / 100.0) / totalGroups * 100,
                Elapsed = stopwatch.Elapsed,
                EstimatedRemaining = EstimateRemaining(stopwatch.Elapsed, groupIndex + folderPct / 100.0, totalGroups),
                LogMessage = logMessage
            });

        try
        {
            // ── Step 0: probe every episode once, in parallel ───────────────────────────
            Report($"正在分析 {count} 个分集...", 0);
            var infos = await ProbeAllAsync(group.VideoFiles, cancellationToken);
            var totalDuration = infos.Sum(i => i.Duration);

            Log($"  操作: MP4→TS→MP4 合并（逐集分析音频，参数不一致自动统一，合并后全轨解码校验）");
            Log($"  输出文件: {outputFile}");
            Log($"  总时长: {FormatTimeSpan(TimeSpan.FromSeconds(totalDuration))}");
            Log($"  分集数量: {count}");

            var videoCodecs = infos.Select(i => i.VideoCodec ?? "none").Distinct().ToList();
            if (videoCodecs.Count > 1)
                Log($"  ⚠ 各分集视频编码不一致: {string.Join(", ", videoCodecs)}（视频不会被重编码，播放器兼容性无法保证）");

            var audios = infos.Select(i => i.Audio).ToList();
            var plan = AudioPlan.Create(audios);

            for (int i = 0; i < count; i++)
                Log($"    音频[{i + 1,3}] {Path.GetFileName(group.VideoFiles[i])}: {audios[i]?.ToString() ?? "无音轨"}");
            Log($"  音频方案: {plan.Summary}");

            Report($"总时长: {FormatTimeSpan(TimeSpan.FromSeconds(totalDuration))}，正在转换为 TS 格式...", 0,
                $"[{DateTime.Now:HH:mm:ss}] 合并 {count} 个文件，总时长 {FormatTimeSpan(TimeSpan.FromSeconds(totalDuration))}"
                + (plan.AdjustedCount > 0 ? $"\n[{DateTime.Now:HH:mm:ss}] ⚠ {plan.Summary}" : ""));

            var tsFiles = Enumerable.Range(0, count).Select(i => Path.Combine(tempDir, $"seg_{i:D4}.ts")).ToList();
            var produced = new AudioAction?[count];   // action each existing .ts was built with (for reuse on retry)

            for (int attempt = 1; ; attempt++)
            {
                // ── Step 1: episode → .ts (parallel); outliers get their audio normalised ──
                await BuildSegmentsAsync(ffmpegPath, group, infos, plan, tsFiles, produced,
                    Log, Report, cancellationToken);

                // ── Step 2: concatenate all .ts ───────────────────────────────────────────
                var tsLines = tsFiles.Select(f => $"file '{f.Replace("'", "'\\''")}'").ToList();
                await File.WriteAllLinesAsync(tsListFile, tsLines, cancellationToken);

                var concatTsArgs = $"-hide_banner -nostdin -loglevel error -f concat -safe 0 -i \"{tsListFile}\" -c copy -y \"{mergedTs}\"";
                Log($"  合并命令: {ffmpegPath} {concatTsArgs}");
                Report("正在拼接所有片段...", SegmentPhaseEnd,
                    $"[{DateTime.Now:HH:mm:ss}] 正在拼接 {count} 个 TS 片段...");
                await RunFFmpegAsync(ffmpegPath, concatTsArgs, 0, null, "合并 TS 片段失败", cancellationToken);

                // ── Step 3: merged.ts → temporary .mp4 (restore container, faststart) ─────
                var toMp4Args = $"-hide_banner -nostdin -loglevel error -stats -i \"{mergedTs}\" " +
                                $"-map 0:v:0? -map 0:a:0? -c copy -movflags +faststart -f mp4 -y \"{partFile}\"";
                Log($"  输出命令: {ffmpegPath} {toMp4Args}");
                Report("正在生成最终 MP4...", ConcatPhaseEnd);
                await RunFFmpegAsync(ffmpegPath, toMp4Args, totalDuration,
                    frac => Report($"生成 MP4: {frac * 100:F0}%",
                        ConcatPhaseEnd + frac * (Mp4PhaseEnd - ConcatPhaseEnd)),
                    "生成最终 MP4 失败", cancellationToken);

                // ── Step 4: verify before delivering ──────────────────────────────────────
                Report("正在校验音轨完整性...", Mp4PhaseEnd);
                var problem = await VerifyMergedFileAsync(ffmpegPath, partFile, plan, totalDuration, cancellationToken);
                if (problem == null)
                {
                    Log($"  校验: 通过（音轨完整解码无错误，音视频时长一致）");
                    break;
                }

                Log($"  校验: 未通过 — {problem}");
                try { File.Delete(partFile); } catch { /* best-effort */ }

                if (plan.IsForced || !plan.HasAudio)
                    throw new InvalidOperationException($"合并结果未通过完整性校验，已放弃输出: {problem}");

                // Probe-based plan was not enough → retry once re-encoding every episode's audio.
                plan = AudioPlan.Create(audios, forceTranscodeAll: true);
                Log($"  降级重试 (第 {attempt + 1} 次): {plan.Summary}");
                Report("校验未通过，正在以安全模式（统一重编码音频）重试...", 0,
                    $"[{DateTime.Now:HH:mm:ss}] ⚠ 校验未通过（{problem}），改用安全模式重试");
            }

            File.Move(partFile, outputFile, overwrite: true);
            Log($"  结果: 成功");
        }
        finally
        {
            try { if (File.Exists(partFile)) File.Delete(partFile); } catch { /* best-effort */ }
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { /* best-effort */ }
        }
    }

    /// <summary>Probes all files concurrently; throws a descriptive error for unreadable files.</summary>
    private static async Task<MediaInfo[]> ProbeAllAsync(
        IReadOnlyList<string> files,
        CancellationToken cancellationToken)
    {
        using var gate = new SemaphoreSlim(Math.Clamp(Environment.ProcessorCount, 1, 8));
        var tasks = files.Select(async file =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                return await FFmpegHelper.ProbeMediaAsync(file, cancellationToken)
                       ?? throw new InvalidOperationException(
                           $"无法读取媒体信息（文件损坏或格式不支持）: {Path.GetFileName(file)}");
            }
            finally
            {
                gate.Release();
            }
        }).ToArray();

        return await Task.WhenAll(tasks);
    }

    /// <summary>
    /// Step 1: converts every episode into an MPEG-TS segment, a few at a time.
    /// Segments that already exist from a previous attempt with an identical audio action are reused.
    /// </summary>
    private static async Task BuildSegmentsAsync(
        string ffmpegPath,
        MergeGroup group,
        MediaInfo[] infos,
        AudioPlan plan,
        IReadOnlyList<string> tsFiles,
        AudioAction?[] produced,
        Action<string> log,
        Action<string, double, string?> report,
        CancellationToken cancellationToken)
    {
        var count = infos.Length;
        var fractions = new double[count];
        var degree = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);

        void ReportSegments()
        {
            double sum; int done;
            lock (fractions) { sum = fractions.Sum(); done = fractions.Count(f => f >= 1); }
            report($"转换 TS: 已完成 {done}/{count}", sum / count * SegmentPhaseEnd, null);
        }

        using var gate = new SemaphoreSlim(degree);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Exception? failure = null;

        var tasks = Enumerable.Range(0, count).Select(async i =>
        {
            var token = cts.Token;
            await gate.WaitAsync(token);
            try
            {
                var action = plan.Actions[i];
                if (produced[i] == action && File.Exists(tsFiles[i]))
                {
                    lock (fractions) fractions[i] = 1;
                    ReportSegments();
                    return;
                }

                var src = group.VideoFiles[i];
                var args = BuildSegmentArgs(src, tsFiles[i], infos[i], action, plan.Target);
                log($"  TS[{i + 1}/{count}] {action,-9} video={infos[i].VideoCodec ?? "none"}: {ffmpegPath} {args}");

                await RunFFmpegAsync(ffmpegPath, args, infos[i].Duration,
                    frac =>
                    {
                        lock (fractions) fractions[i] = Math.Min(frac, 0.999);
                        ReportSegments();
                    },
                    $"转换 TS 失败: {Path.GetFileName(src)}", token);

                produced[i] = action;
                lock (fractions) fractions[i] = 1;
                ReportSegments();
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref failure, ex, null);
                cts.Cancel();   // stop the other workers; the first real error is rethrown below
                throw;
            }
            finally
            {
                gate.Release();
            }
        }).ToArray();

        try
        {
            await Task.WhenAll(tasks);
        }
        catch
        {
            if (cancellationToken.IsCancellationRequested) throw;
            if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
            throw;
        }
    }

    /// <summary>
    /// Builds the ffmpeg arguments that turn one episode into an MPEG-TS segment.
    /// Video is always stream-copied; audio depends on <paramref name="action"/>.
    /// Streams are mapped explicitly so cover art, subtitles and data tracks never leak into the TS.
    /// </summary>
    private static string BuildSegmentArgs(string src, string tsFile, MediaInfo info, AudioAction action, AudioTarget? target)
    {
        var bsf = FFmpegHelper.GetMp4ToAnnexBFilter(info.VideoCodec);
        var bsfArg = bsf != null ? $"-bsf:v {bsf} " : "";
        const string common = "-hide_banner -nostdin -loglevel error -stats";

        switch (action)
        {
            case AudioAction.Transcode when target != null:
                // aresample=async=1 keeps audio in sync with video across timestamp gaps/overlaps.
                return $"{common} -i \"{src}\" -map 0:V:0? -map 0:a:0 -sn -dn -c:v copy {bsfArg}" +
                       $"-c:a aac -b:a {target.BitrateKbps}k -ar {target.SampleRate} -ac {target.Channels} " +
                       $"-af aresample=async=1:first_pts=0 -f mpegts -y \"{tsFile}\"";

            case AudioAction.Silence when target != null:
                var dur = info.Duration > 0
                    ? $"-t {info.Duration.ToString("0.###", CultureInfo.InvariantCulture)} "
                    : "";
                return $"{common} -i \"{src}\" -f lavfi {dur}" +
                       $"-i anullsrc=channel_layout={target.ChannelLayout}:sample_rate={target.SampleRate} " +
                       $"-map 0:V:0? -map 1:a:0 -sn -dn -c:v copy {bsfArg}" +
                       $"-c:a aac -b:a {target.BitrateKbps}k -shortest -f mpegts -y \"{tsFile}\"";

            default: // Copy / None
                return $"{common} -i \"{src}\" -map 0:V:0? -map 0:a:0? -sn -dn -c copy {bsfArg}" +
                       $"-f mpegts -y \"{tsFile}\"";
        }
    }

    /// <summary>
    /// Verifies the merged file. Returns null when it is fit to deliver, otherwise a description
    /// of what is wrong.
    ///  1. the audio track decodes completely with zero errors (mirrors the downstream transcoder's check);
    ///  2. audio and video lengths agree (catches silently mis-decoded audio, e.g. wrong sample rate);
    ///  3. total length matches the sum of the episodes (catches dropped/duplicated content).
    /// </summary>
    private static async Task<string?> VerifyMergedFileAsync(
        string ffmpegPath,
        string file,
        AudioPlan plan,
        double expectedDuration,
        CancellationToken cancellationToken)
    {
        var info = await FFmpegHelper.ProbeMediaAsync(file, cancellationToken);
        if (info == null)
            return "无法读取合并结果文件";

        if (plan.HasAudio)
        {
            if (info.Audio == null)
                return "合并结果缺少音轨";

            var decode = await FFmpegHelper.VerifyAudioDecodeAsync(ffmpegPath, file, cancellationToken);
            if (!decode.Ok)
                return $"音轨解码出错（退出码 {decode.ExitCode}，{decode.ErrorLines} 行错误，首条: {Truncate(decode.FirstError, 120)}）";

            if (info.VideoDuration is > 0 && info.AudioDuration is > 0)
            {
                var diff = Math.Abs(info.VideoDuration.Value - info.AudioDuration.Value);
                var allowed = Math.Max(3.0, info.VideoDuration.Value * 0.02);
                if (diff > allowed)
                    return $"音视频时长不一致（视频 {info.VideoDuration:F1}s，音频 {info.AudioDuration:F1}s）";
            }
        }

        if (expectedDuration > 0)
        {
            var diff = Math.Abs(info.Duration - expectedDuration);
            var allowed = Math.Max(10.0, expectedDuration * 0.02);
            if (diff > allowed)
                return $"总时长与各分集之和不符（期望 {expectedDuration:F1}s，实际 {info.Duration:F1}s）";
        }

        return null;
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    /// <summary>
    /// Runs an FFmpeg command and throws on a non-zero exit code. Progress is derived from the
    /// <c>time=</c> field of the stats output relative to <paramref name="durationSeconds"/>
    /// (reported as 0..1). The tail of stderr is included in the exception to make failures diagnosable.
    /// Cancellation kills the process.
    /// </summary>
    private static async Task RunFFmpegAsync(
        string ffmpegPath,
        string arguments,
        double durationSeconds,
        Action<double>? onProgress,
        string errorContext,
        CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            Arguments = arguments,
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = false,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8
        };

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"无法启动 FFmpeg 进程: {errorContext}");

        var tail = new Queue<string>();
        var stderrReader = Task.Run(async () =>
        {
            try
            {
                while (await proc.StandardError.ReadLineAsync(CancellationToken.None) is { } line)
                {
                    var timeIdx = line.LastIndexOf("time=", StringComparison.Ordinal);
                    if (timeIdx >= 0 && line.Contains("bitrate=", StringComparison.Ordinal))
                    {
                        if (onProgress != null && durationSeconds > 0)
                        {
                            var timeStr = line[(timeIdx + 5)..].Split(' ')[0];
                            if (TryParseFFmpegTime(timeStr, out var currentTime))
                                onProgress(Math.Clamp(currentTime / durationSeconds, 0, 1));
                        }
                    }
                    else if (!string.IsNullOrWhiteSpace(line))
                    {
                        lock (tail)
                        {
                            tail.Enqueue(line.Trim());
                            if (tail.Count > 20) tail.Dequeue();
                        }
                    }
                }
            }
            catch { /* ignore stderr parsing errors */ }
        }, CancellationToken.None);

        try
        {
            await proc.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            try { await proc.WaitForExitAsync(CancellationToken.None); } catch (InvalidOperationException) { }
            throw;
        }

        await stderrReader;   // make sure the whole stderr has been consumed

        if (proc.ExitCode != 0)
        {
            string detail;
            lock (tail) detail = string.Join(" | ", tail.TakeLast(3));
            throw new InvalidOperationException(
                $"{errorContext} (FFmpeg 退出代码: {proc.ExitCode})" +
                (detail.Length > 0 ? $" — {Truncate(detail, 300)}" : ""));
        }
    }

    /// <summary>
    /// Copies image files from the source group to the output directory.
    /// In subdirectory mode, images are prefixed with the group name to avoid conflicts.
    /// </summary>
    private static void CopyImages(MergeGroup group, string outputPath, FolderMode mode)
    {
        foreach (var imageFile in group.ImageFiles)
        {
            var fileName = Path.GetFileName(imageFile);
            var destName = mode == FolderMode.SubDirectory
                ? $"{group.Name}_{fileName}"
                : fileName;

            var destPath = Path.Combine(outputPath, destName);

            // Handle name collisions
            if (File.Exists(destPath))
            {
                var nameWithoutExt = Path.GetFileNameWithoutExtension(destName);
                var ext = Path.GetExtension(destName);
                int counter = 1;
                do
                {
                    destPath = Path.Combine(outputPath, $"{nameWithoutExt}_{counter}{ext}");
                    counter++;
                } while (File.Exists(destPath));
            }

            File.Copy(imageFile, destPath, false);
        }
    }

    private static List<string> GetVideoFiles(string dirPath)
    {
        if (!Directory.Exists(dirPath)) return [];

        return Directory.GetFiles(dirPath)
            .Where(f => VideoExtensions.Contains(Path.GetExtension(f)))
            .OrderBy(f => f, NaturalStringComparer.Instance)
            .ToList();
    }

    private static List<string> GetImageFiles(string dirPath)
    {
        if (!Directory.Exists(dirPath)) return [];

        return Directory.GetFiles(dirPath)
            .Where(f => ImageExtensions.Contains(Path.GetExtension(f)))
            .OrderBy(f => f, NaturalStringComparer.Instance)
            .ToList();
    }

    private static bool TryParseFFmpegTime(string timeStr, out double seconds)
    {
        seconds = 0;
        var parts = timeStr.Split(':');
        if (parts.Length != 3) return false;

        if (double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var h) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var m) &&
            double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var s))
        {
            seconds = h * 3600 + m * 60 + s;
            return true;
        }

        return false;
    }

    private static TimeSpan EstimateRemaining(TimeSpan elapsed, double completedUnits, int totalUnits)
    {
        if (completedUnits <= 0 || totalUnits <= 0) return TimeSpan.Zero;

        var rate = elapsed.TotalSeconds / completedUnits;
        var remaining = rate * (totalUnits - completedUnits);
        return TimeSpan.FromSeconds(Math.Max(0, remaining));
    }

    /// <summary>
    /// Formats a TimeSpan as HH:MM:SS or MM:SS.
    /// </summary>
    public static string FormatTimeSpan(TimeSpan ts)
    {
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
    }
}

/// <summary>
/// Natural string comparer that sorts numeric portions of strings numerically.
/// For example: "1.mp4", "2.mp4", "10.mp4" instead of "1.mp4", "10.mp4", "2.mp4".
/// Handles: leading zeros, very long numbers, mixed alpha-numeric segments,
/// and Unicode file names (Chinese, etc.).
/// </summary>
public class NaturalStringComparer : IComparer<string>
{
    public static readonly NaturalStringComparer Instance = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x == null) return -1;
        if (y == null) return 1;

        int ix = 0, iy = 0;
        while (ix < x.Length && iy < y.Length)
        {
            var cx = x[ix];
            var cy = y[iy];

            if (char.IsDigit(cx) && char.IsDigit(cy))
            {
                // Skip leading zeros, but count them for tie-breaking
                int zx = 0, zy = 0;
                while (ix < x.Length && x[ix] == '0') { zx++; ix++; }
                while (iy < y.Length && y[iy] == '0') { zy++; iy++; }

                // Extract numeric digits (without leading zeros)
                int startX = ix, startY = iy;
                while (ix < x.Length && char.IsDigit(x[ix])) ix++;
                while (iy < y.Length && char.IsDigit(y[iy])) iy++;

                int lenX = ix - startX;
                int lenY = iy - startY;

                // More digits (ignoring leading zeros) = larger number
                if (lenX != lenY) return lenX.CompareTo(lenY);

                // Same digit count: compare digit by digit
                for (int i = 0; i < lenX; i++)
                {
                    if (x[startX + i] != y[startY + i])
                        return x[startX + i].CompareTo(y[startY + i]);
                }

                // Identical numeric value: fewer leading zeros sorts first
                // e.g., "2" before "02" before "002"
                if (zx != zy) return zx.CompareTo(zy);
            }
            else
            {
                // Case-insensitive character comparison
                var ux = char.ToUpperInvariant(cx);
                var uy = char.ToUpperInvariant(cy);
                if (ux != uy) return ux.CompareTo(uy);
                ix++;
                iy++;
            }
        }

        // Shorter string comes first
        return (x.Length - ix).CompareTo(y.Length - iy);
    }
}

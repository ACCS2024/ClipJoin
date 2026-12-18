namespace ClipJoin.Services;

public sealed class VideoMergeService
{
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    public FolderAnalysis AnalyzeFolder(string inputPath, CancellationToken cancellationToken = default)
        => FolderScanner.Analyze(inputPath, cancellationToken);

    public static string GetDefaultOutputPath(string inputPath) => FolderScanner.GetDefaultOutputPath(inputPath);

    public static List<ConflictItem> ScanConflicts(FolderAnalysis analysis, string outputPath)
        => [.. new MergePlan(analysis, outputPath).Conflicts];

    public Task<MergeSummary> MergeAsync(FolderAnalysis analysis, string outputPath,
        IProgress<MergeProgress> progress, ConflictResolution conflictResolution = ConflictResolution.Ask,
        CancellationToken cancellationToken = default, bool compressCovers = true, int maxConcurrentGroups = 0,
        bool keepSourceSizes = true)
        => MergeAsync(new MergePlan(analysis, outputPath, cancellationToken), progress, conflictResolution,
            cancellationToken, compressCovers, maxConcurrentGroups, keepSourceSizes);

    // Each worker owns one result. Aggregate only after all workers (including child processes) stop.
    private sealed class Result
    {
        public bool Published, Skipped;
        public FailedGroup? Failure;
        public readonly List<string> Warnings = [];
        public int Compressed;
        public long SavedBytes;
    }

    public async Task<MergeSummary> MergeAsync(MergePlan plan, IProgress<MergeProgress> progress,
        ConflictResolution conflictResolution = ConflictResolution.Ask,
        CancellationToken cancellationToken = default, bool compressCovers = true, int maxConcurrentGroups = 0,
        bool keepSourceSizes = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var ffmpeg = FFmpegHelper.FindFFmpeg() ?? throw new InvalidOperationException("请先安装 FFmpeg。");
        if (FFmpegHelper.FindFFprobe() == null)
            throw new InvalidOperationException("缺少 FFprobe，请重新安装 FFmpeg。");

        Directory.CreateDirectory(plan.OutputPath);
        var groups = plan.Analysis.Groups;
        var meter = new BatchProgress(progress, groups.Count, Clock);
        var results = groups.Select(_ => new Result()).ToArray();
        var warnings = plan.Analysis.ScanWarnings.ToList();
        var log = new BatchLog(plan.OutputPath, warnings);
        log.Write($"ClipJoin 合并日志  {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        log.Write($"输出目录：{plan.OutputPath}，共 {groups.Count} 个任务，封面压缩：{(compressCovers ? "开" : "关")}");
        log.Write($"FFmpeg：{ffmpeg}");
        foreach (var warning in plan.Analysis.ScanWarnings) log.Write(warning);

        MergeSummary summary;
        try
        {
            var jobs = await PrepareJobsAsync(plan, conflictResolution, results, meter, log, keepSourceSizes, cancellationToken);
            if (jobs.Count > 0)
            {
                var workers = maxConcurrentGroups == 0 ? (Environment.ProcessorCount >= 12 ? 2 : 1)
                    : Math.Clamp(maxConcurrentGroups, 1, 2);
                workers = Math.Min(workers, jobs.Count);
                var duration = TimeSpan.FromSeconds(jobs.Sum(j => j.Media.Duration));
                var limit = MergeDeadline.ForDuration(duration, jobs.Count(j => j.Duration == TimeSpan.Zero));
                using var resources = new MergeResources();
                log.Write($"优先保留原分辨率：{(keepSourceSizes ? "开" : "关")}，" +
                    $"{jobs.Count(j => j.Media.Video.KeepsSourceSizes)} 部保留不同分辨率，" +
                    $"预计需转码视频 {jobs.Sum(j => j.Media.TranscodeCount)} 集，共 {jobs.Sum(j => j.Media.TranscodeDuration) / 60:0.##} 分钟素材。");
                log.Write($"预检完成，{jobs.Count} 个任务，最多同时处理 {workers} 部，共享 {resources.Parallelism} 个处理名额，整批时限 {FormatTimeSpan(limit)}");
                await using var batch = new MergeDeadline(limit, cancellationToken, Clock);
                meter.Begin(jobs, batch, workers);
                var options = new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = cancellationToken };
                await Parallel.ForEachAsync(jobs, options, async (job, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    await RunJobAsync(ffmpeg, job, plan, results[job.Index], resources, compressCovers,
                        meter, log, batch, cancellationToken);
                });
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            log.Write("用户已取消操作，保留已完成的文件。");
            throw;
        }
        finally
        {
            warnings.AddRange(results.SelectMany(r => r.Warnings));
            summary = new MergeSummary
            {
                SucceededCount = results.Count(r => r.Published), SkippedCount = results.Count(r => r.Skipped),
                Failed = results.Select(r => r.Failure).OfType<FailedGroup>().ToArray(), Warnings = warnings,
                TotalElapsed = meter.Elapsed, CompressedCovers = results.Sum(r => r.Compressed),
                SavedCoverBytes = results.Sum(r => r.SavedBytes)
            };
            log.Write($"成功 {summary.SucceededCount}，跳过 {summary.SkippedCount}，未成功 {summary.Failed.Count}，耗时 {FormatTimeSpan(summary.TotalElapsed)}");
            log.Write(summary.CoverSummary);
            log.Dispose();
        }

        var counts = $"成功 {summary.SucceededCount}，跳过 {summary.SkippedCount}，未成功 {summary.Failed.Count}，提醒 {warnings.Count}";
        meter.Complete(counts, counts + (summary.CompressedCovers > 0 ? "\n" + summary.CoverSummary : "") +
            (log.FileName != null ? $"\n日志已保存到 {log.FileName}" : ""));
        return summary;
    }

    private static async Task<List<MergeJob>> PrepareJobsAsync(MergePlan plan, ConflictResolution resolution,
        Result[] results, BatchProgress meter, BatchLog log, bool keepSourceSizes, CancellationToken token)
    {
        var groups = plan.Analysis.Groups;
        var pending = new List<(int Index, string File, bool Overwrite)>();
        var jobs = new List<MergeJob>();

        void Fail(int index, Exception error, int remaining = 0)
        {
            results[index].Failure = new FailedGroup(groups[index].Name, error.Message);
            var message = $"{groups[index].Name} 预检失败：{error.Message}";
            log.Write(message);
            meter.Preflight("预检失败", remaining, message, error: true, done: true);
        }

        for (int i = 0; i < groups.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var (file, skip, overwrite) = plan.Resolve(groups[i], resolution, token);
                if (!skip)
                {
                    pending.Add((i, file, overwrite));
                    continue;
                }
                results[i].Skipped = true;
                var message = $"跳过已存在的文件：{Path.GetFileName(file)}";
                log.Write(message);
                meter.Preflight("已跳过", message: message, done: true);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { Fail(i, ex); }
        }

        // Probe parallelism is already bounded within each group. Exclude skipped files before probing.
        meter.TotalFiles = pending.Sum(p => groups[p.Index].VideoFiles.Count);
        foreach (var (index, file, overwrite) in pending)
        {
            token.ThrowIfCancellationRequested();
            var group = groups[index];
            var task = $"{index + 1}/{groups.Count}  {group.Name}";
            meter.Preflight(task);
            var probed = 0;
            try
            {
                var prepared = await MediaMerger.PrepareAsync(group, token, () =>
                {
                    Interlocked.Increment(ref probed);
                    meter.Preflight(task, files: 1);
                }, keepSourceSizes);
                jobs.Add(new MergeJob(index, group, file, overwrite, prepared));
                if (prepared.Duration <= 0)
                    log.Write($"[任务 {index + 1}] {group.Name} 时长未知，使用 2 小时时限。");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Fail(index, ex, group.VideoFiles.Count - probed);
            }
        }
        if (pending.Count > 0) meter.Preflight("预检完成");
        return jobs;
    }

    private async Task RunJobAsync(string ffmpeg, MergeJob job, MergePlan plan, Result result, MergeResources resources,
        bool compressCovers, BatchProgress meter, BatchLog log, MergeDeadline batch, CancellationToken cancellationToken)
    {
        var group = job.Group;
        void Log(string line) => log.Write($"[任务 {job.Index + 1}] {line}");
        void Fail(string reason, bool timedOut = false, bool notStarted = false)
        {
            result.Failure = new FailedGroup(group.Name, reason) { TimedOut = timedOut, NotStarted = notStarted };
            var message = $"{group.Name} 未成功：{reason}";
            Log(message);
            meter.Finish(job, message, error: true);
        }

        if (batch.Token.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Fail("整批超时，未开始", notStarted: true);
            return;
        }

        await using var deadline = new MergeDeadline(job.Limit, batch.Token, Clock);
        var estimate = new TranscodeEstimate(job.Media.TranscodeDuration);
        void Report(string task, double percent, string? message = null) =>
            meter.Update(job, task, percent, deadline.Elapsed, estimate.Total, message);

        var name = Path.GetFileName(job.File);
        try
        {
            var preview = string.Join(" → ", group.VideoFiles.Take(8).Select(Path.GetFileName));
            if (group.VideoFiles.Count > 8) preview += " …";
            var detail = $"{name}（共 {group.VideoFiles.Count} 集），视频转码 {job.Media.TranscodeCount} 集";
            Log($"{detail}，单片超时上限 {FormatTimeSpan(job.Limit)}  {group.SourceDir}");
            Report("准备合并", 0, $"{detail}\n{preview}");
            await MediaMerger.MergeAsync(ffmpeg, group, job.File, job.Overwrite, Report, Log, deadline.Token,
                job.Media, resources, seconds => estimate.Observe(seconds, deadline.Elapsed - job.RetryStarted.GetValueOrDefault()),
                media =>
                {
                    job = job with { Media = media, RetryStarted = deadline.Elapsed };
                    estimate = new TranscodeEstimate(media.TranscodeDuration);
                });
            result.Published = true;

            // Once the video has been committed, a cover failure is a warning, never a failed video.
            var prefix = plan.Analysis.Mode == FolderMode.SubDirectory ? Path.GetFileNameWithoutExtension(job.File) + "_" : "";
            for (var j = 0; j < group.ImageFiles.Count; j++)
            {
                deadline.Token.ThrowIfCancellationRequested();
                var source = group.ImageFiles[j];
                Report($"正在处理封面 {j + 1}/{group.ImageFiles.Count}", 95 + 5.0 * j / group.ImageFiles.Count);
                try
                {
                    var cover = await CoverExporter.ExportAsync(ffmpeg, source, plan.OutputPath, prefix, compressCovers, deadline.Token);
                    if (cover.Warning != null) result.Warnings.Add($"{group.Name} · {Path.GetFileName(source)}：{cover.Warning}");
                    if (cover.SavedBytes > 0)
                    {
                        result.Compressed++;
                        result.SavedBytes += cover.SavedBytes;
                    }
                    Log($"封面：{Path.GetFileName(source)} → {Path.GetFileName(cover.Path)}，" +
                        $"{cover.OriginalBytes:N0} → {cover.OutputBytes:N0} 字节 {cover.Warning}");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var warning = $"{group.Name} · 封面 {Path.GetFileName(source)} 未能复制：{ex.Message}";
                    result.Warnings.Add(warning);
                    Log(warning);
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.Token.IsCancellationRequested)
        {
            var reason = batch.Token.IsCancellationRequested ? $"整批超时（{FormatTimeSpan(batch.Limit)}）" :
                $"单片超时（{FormatTimeSpan(job.Limit)}）";
            if (!result.Published)
            {
                Fail(reason, timedOut: true);
                return;
            }
            var warning = $"{group.Name} · {reason}，视频已保留，部分封面未完成。";
            result.Warnings.Add(warning);
            Log(warning);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Fail(ex.Message);
            return;
        }

        Log($"本片用时 {FormatTimeSpan(deadline.Elapsed)}");
        meter.Finish(job, $"已生成 {name}", error: false, elapsed: deadline.Elapsed);
    }

    public static string FormatTimeSpan(TimeSpan ts) => $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}";
}

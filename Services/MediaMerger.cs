using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace ClipJoin.Services;

/// <summary>Produces one verified MP4 without touching the destination until publication.</summary>
internal static class MediaMerger
{
    private const double SegmentPhaseEnd = 60;
    private const double ConcatPhaseEnd = 65;
    private const double Mp4PhaseEnd = 90;

    public static async Task MergeAsync(
        string ffmpegPath,
        MergeGroup group,
        string outputFile,
        bool overwrite,
        Action<string, double, string?> report,
        Action<string> log,
        CancellationToken cancellationToken,
        PreparedMedia? prepared = null,
        MergeResources? resources = null,
        Action<double>? onTranscodedSeconds = null,
        Action<PreparedMedia>? onReplanned = null)
    {
        var files = group.VideoFiles;
        if (prepared == null)
        {
            report($"正在分析 {files.Count} 个文件...", 0, null);
            prepared = await PrepareAsync(group, cancellationToken);
        }
        using var localResources = resources == null ? new MergeResources() : null;
        resources ??= localResources!;
        try
        {
            await MergePreparedAsync(prepared);
        }
        catch (InvalidOperationException ex) when (prepared.Video.KeepsSourceSizes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var uniform = PreparedMedia.Create(prepared.Infos, prepared.Sources, keepSourceSizes: false);
            log($"  保留原分辨率失败：{ex.Message}");
            onReplanned?.Invoke(uniform);
            report("切换到统一分辨率", 0, "原分辨率拼接未通过，自动改用统一分辨率重试。");
            await MergePreparedAsync(uniform);
        }

        Task MergePreparedAsync(PreparedMedia media) => MergeAttemptAsync(ffmpegPath, group, outputFile, overwrite,
            report, log, cancellationToken, media, resources, onTranscodedSeconds, onReplanned);
    }

    // Each attempt owns its staging files. An audio-only retry can reuse segments
    // within an attempt, but changing the video plan must invalidate all of them.
    private static async Task MergeAttemptAsync(string ffmpegPath, MergeGroup group, string outputFile,
        bool overwrite, Action<string, double, string?> report, Action<string> log, CancellationToken cancellationToken,
        PreparedMedia prepared, MergeResources resources, Action<double>? onTranscodedSeconds,
        Action<PreparedMedia>? onReplanned)
    {
        var files = group.VideoFiles;
        var infos = prepared.Infos;
        var videoPlan = prepared.Video;
        var expectedDuration = prepared.Duration;
        var plan = prepared.Audio;
        var direct = prepared.CanJoinDirectly(files);
        CheckInputs();
        void CheckInputs()
        {
            for (int i = 0; i < files.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (SourceStamp.Read(files[i]) != prepared.Sources[i])
                    throw new IOException($"预检后文件已变化，请重新合并：{Path.GetFileName(files[i])}");
            }
        }
        var copySingle = files.Count == 1 && Path.GetExtension(files[0]).Equals(".mp4", StringComparison.OrdinalIgnoreCase)
            && infos[0].FormatName?.Split(',').Contains("mp4") == true;

        log($"  输出文件: {outputFile}");
        log(expectedDuration > 0 ? $"  总时长: {expectedDuration:F2} 秒" : "  总时长未知");
        for (int i = 0; i < files.Count; i++)
            log($"    [{i + 1,3}] {Path.GetFileName(files[i])}: {VideoFormat.From(infos[i])}，{infos[i].Audio?.ToString() ?? "无音轨"}");
        if (videoPlan.KeepsSourceSizes)
        {
            var message = $"保留各集原分辨率，直接复制 {files.Count - videoPlan.TranscodeCount} 集视频。" +
                (videoPlan.TranscodeCount == 0 ? "" : $"其余 {videoPlan.TranscodeCount} 集转为 {videoPlan.Target.Codec}。") +
                "需要固定分辨率时可在设置中关闭此选项。";
            log($"  视频方案: {message}");
            report("保留原分辨率", 0, message);
        }
        else if (videoPlan.TranscodeCount > 0)
        {
            var reason = infos.Any(i => i.HasDiscardedVideo) ? "检测到剪辑起点前的隐藏帧" : "视频参数不一致";
            var message = $"{reason}，自动统一为 {videoPlan.Target}，" +
                $"{files.Count - videoPlan.TranscodeCount} 集直接复制，{videoPlan.TranscodeCount} 集重编码。" +
                (prepared.TranscodeDuration > 0 ? $"需转码的素材共 {prepared.TranscodeDuration / 60:0.##} 分钟。" : "");
            log($"  视频方案: {message}");
            report("正在统一视频参数...", 0, message);
        }
        log(copySingle ? "  单文件 MP4 原样复制" : $"  音频方案: {plan.Summary}");

        // The part file must be unique and on the destination volume, including for a single input.
        var partFile = Path.Combine(Path.GetDirectoryName(outputFile)!, $".clipjoin-{Guid.NewGuid():N}.part");
        DirectoryInfo? tempDir = null;
        try
        {
            if (files.Count > 1)
                tempDir = Directory.CreateTempSubdirectory("clipjoin_");
            var produced = new AudioAction?[files.Count];
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var watch = Stopwatch.StartNew();
                if (copySingle)
                {
                    report($"正在复制 {Path.GetFileName(files[0])}...", 5, null);
                    await using var source = File.OpenRead(files[0]);
                    await using var destination = new FileStream(partFile, FileMode.CreateNew, FileAccess.Write,
                        FileShare.None, 81920, useAsync: true);
                    var buffer = new byte[256 * 1024];
                    var nextReport = TimeSpan.Zero;
                    int bytes;
                    while ((bytes = await source.ReadAsync(buffer, cancellationToken)) > 0)
                    {
                        await destination.WriteAsync(buffer.AsMemory(0, bytes), cancellationToken);
                        if (watch.Elapsed < nextReport) continue;
                        report("正在复制 MP4...", (double)source.Position / source.Length * Mp4PhaseEnd, null);
                        nextReport = watch.Elapsed + TimeSpan.FromMilliseconds(500);
                    }
                }
                else if (files.Count == 1)
                {
                    report("正在转封装为 MP4...", 0, null);
                    var audio = plan.Actions[0] == AudioAction.Transcode ? EncodeAudio(plan.Target!) : "-c:a copy";
                    var args = $"-xerror -i \"{files[0]}\" -map 0:V:0 -map 0:a:0? -c:v copy {audio} " +
                               $"-movflags +faststart -f mp4 -n \"{partFile}\"";
                    log($"  转封装命令: {ffmpegPath} {args}");
                    await RunFFmpegAsync(ffmpegPath, args, expectedDuration,
                        fraction => report("正在转封装为 MP4...", fraction * Mp4PhaseEnd, null),
                        "转封装 MP4 失败", cancellationToken);
                }
                else if (direct)
                {
                    try
                    {
                        await DirectConcatAsync(ffmpegPath, files, tempDir!.FullName, partFile, expectedDuration,
                            report, log, cancellationToken);
                    }
                    catch (InvalidOperationException ex)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        File.Delete(partFile);
                        direct = false;
                        log($"  快速合并失败，改用分段合并：{ex.Message}");
                        report("正在切换到分段合并", 0, "快速合并不兼容，自动改用分段合并。");
                        continue;
                    }
                }
                else
                {
                    await ConcatVideosAsync(ffmpegPath, files, prepared, plan, tempDir!.FullName,
                        partFile, produced, report, log, resources, onTranscodedSeconds, cancellationToken);
                }

                log($"  生成耗时 {watch.Elapsed.TotalSeconds:F2} 秒");
                var phase = videoPlan.TranscodeCount > 0 ? "逐帧校验" : "校验音视频";
                report($"正在{phase}...", Mp4PhaseEnd, null);
                await resources.Slots.WaitAsync(cancellationToken);
                string? problem;
                try
                {
                    watch.Restart();
                    problem = await VerifyMergedFileAsync(ffmpegPath, partFile, videoPlan, plan.HasAudio, expectedDuration,
                        direct || videoPlan.KeepsSourceSizes ? infos.Sum(i => i.VideoFrames) : null, fraction =>
                        {
                            report($"{phase} {fraction:P0}", Mp4PhaseEnd + (videoPlan.KeepsSourceSizes ? 3 : 5) * fraction, null);
                        }, cancellationToken);
                    log($"  {phase}耗时 {watch.Elapsed.TotalSeconds:F2} 秒");
                    if (problem == null && videoPlan.KeepsSourceSizes)
                    {
                        watch.Restart();
                        report("正在校验分辨率切换...", 93, null);
                        await KeyframeVerifier.VerifyAsync(partFile, infos.Select(videoPlan.OutputFor).ToArray(), fraction =>
                            report("正在校验分辨率切换...", 93 + 2 * fraction, null), cancellationToken);
                        log($"  分辨率切换校验通过，耗时 {watch.Elapsed.TotalSeconds:F2} 秒");
                    }
                }
                finally { resources.Slots.Release(); }
                if (problem == null) break;

                log($"  校验未通过: {problem}");
                if (direct)
                {
                    File.Delete(partFile);
                    direct = false;
                    report("正在切换到分段合并", 0, "快速合并未通过校验，自动改用分段合并。");
                    continue;
                }
                if (copySingle || plan.IsForced || !plan.Actions.Contains(AudioAction.Copy))
                    throw new InvalidOperationException($"合并结果未通过完整性校验，已放弃输出: {problem}");

                File.Delete(partFile);
                plan = AudioPlan.Create(infos.Select(i => i.Audio).ToList(), forceTranscodeAll: true);
                // Video for this retry is already staged. The UI should count only audio work.
                onReplanned?.Invoke(prepared with
                {
                    Audio = plan, Video = videoPlan with { TranscodeCount = 0 }, TranscodeDuration = 0
                });
                log($"  重试: {plan.Summary}");
                report("正在统一重编码音频后重试...", 0,
                    $"[{DateTime.Now:HH:mm:ss}] ⚠ 校验未通过（{problem}），改用安全模式重试");
            }

            CheckInputs();
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(partFile, outputFile, overwrite);
            log("  结果: 校验通过，输出成功");
        }
        finally
        {
            try { File.Delete(partFile); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log($"  无法清理临时文件 {partFile}: {ex.Message}");
            }
            try { tempDir?.Delete(recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log($"  无法清理临时目录 {tempDir}: {ex.Message}");
            }
        }
    }

    public static async Task<PreparedMedia> PrepareAsync(MergeGroup group, CancellationToken cancellationToken,
        Action? onFileProbed = null, bool keepSourceSizes = false)
    {
        var files = group.VideoFiles;
        if (files.Count == 0) throw new InvalidOperationException("没有可合并的视频文件。");
        var infos = new MediaInfo[files.Count];
        var sources = new SourceStamp[files.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, files.Count), new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 8),
            CancellationToken = cancellationToken
        }, async (index, token) =>
        {
            var file = files[index];
            sources[index] = SourceStamp.Read(file);
            using var probeTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            probeTimeout.CancelAfter(TimeSpan.FromSeconds(30));
            MediaInfo info;
            try
            {
                var inspectStart = files.Count > 1 && Path.GetExtension(file).ToLowerInvariant() is ".mp4" or ".m4v" or ".mov";
                info = await FFmpegHelper.ProbeMediaAsync(file, probeTimeout.Token, inspectStart)
                    ?? throw new InvalidOperationException($"无法读取媒体信息（文件损坏或格式不支持）: {Path.GetFileName(file)}");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && probeTimeout.IsCancellationRequested)
            {
                throw new TimeoutException($"读取媒体信息超时：{Path.GetFileName(file)}");
            }
            if (info.VideoCodec == null || info.Width <= 0 || info.Height <= 0)
                throw new InvalidOperationException($"没有可用的视频流: {Path.GetFileName(file)}");
            infos[index] = info;
            onFileProbed?.Invoke();
        });

        return PreparedMedia.Create(infos, sources, keepSourceSizes);
    }

    private static async Task DirectConcatAsync(string ffmpeg, IReadOnlyList<string> files, string tempDir,
        string partFile, double duration, Action<string, double, string?> report, Action<string> log,
        CancellationToken token)
    {
        var list = Path.Combine(tempDir, "inputs.txt");
        var lines = files.Select(f => $"file '{Path.GetFullPath(f).Replace("'", "'\\''")}'");
        await File.WriteAllLinesAsync(list, lines, token);
        // AAC priming can cause a one-packet timestamp adjustment at a join. The MP4 muxer
        // resolves that warning itself. Reject actual error messages and check the output below.
        var args = $"-f concat -safe 0 -protocol_whitelist file -i \"{list}\" " +
                   $"-map 0:V:0 -map 0:a:0? -c copy -movflags +faststart -f mp4 -n \"{partFile}\"";
        log($"  快速合并：{ffmpeg} {args}");
        report("正在快速合并...", 0, $"音视频参数匹配，直接拼接 {files.Count} 集，无需转码。");
        await RunFFmpegAsync(ffmpeg, args, duration, fraction =>
            report("正在快速合并...", fraction * Mp4PhaseEnd, null), "快速合并失败", token, rejectErrors: true);
    }

    private static async Task ConcatVideosAsync(
        string ffmpegPath,
        IReadOnlyList<string> files,
        PreparedMedia prepared,
        AudioPlan plan,
        string tempDir,
        string partFile,
        AudioAction?[] produced,
        Action<string, double, string?> report,
        Action<string> log,
        MergeResources resources,
        Action<double>? onTranscodedSeconds,
        CancellationToken cancellationToken)
    {
        var count = files.Count;
        var totalDuration = prepared.Duration;
        var tsFiles = Enumerable.Range(0, count).Select(i => Path.Combine(tempDir, $"seg_{i:D4}.ts")).ToArray();
        var tsListFile = Path.Combine(tempDir, "concat.txt");
        var mergedTs = Path.Combine(tempDir, "merged.ts");

        report("正在转换为 TS 格式...", 0, plan.AdjustedCount > 0 ? $"[{DateTime.Now:HH:mm:ss}] {plan.Summary}" : null);
        var watch = Stopwatch.StartNew();
        await BuildSegmentsAsync(ffmpegPath, files, prepared, plan, tsFiles, produced, log, report,
            resources, onTranscodedSeconds, cancellationToken);
        log($"  分段耗时 {watch.Elapsed.TotalSeconds:F2} 秒，并发上限 {resources.Parallelism}，每路编码线程 {resources.EncoderThreads}");

        // Only generated ASCII filenames go into the list. FFmpeg resolves them relative to the list file.
        var lines = tsFiles.Select(file => $"file '{Path.GetFileName(file)}'");
        await File.WriteAllLinesAsync(tsListFile, lines, cancellationToken);
        var concatArgs = $"-f concat -i \"{tsListFile}\" -map 0:V:0 -map 0:a:0? -c copy -y \"{mergedTs}\"";
        log($"  合并命令: {ffmpegPath} {concatArgs}");
        report($"正在拼接 {count} 个 TS 片段...", SegmentPhaseEnd, null);
        await RunFFmpegAsync(ffmpegPath, concatArgs, totalDuration, fraction =>
            report($"正在拼接 {count} 个 TS 片段...", SegmentPhaseEnd + fraction * (ConcatPhaseEnd - SegmentPhaseEnd), null),
            "合并 TS 片段失败", cancellationToken);

        var mp4Args = $"-i \"{mergedTs}\" -map 0:V:0 -map 0:a:0? -c copy -movflags +faststart -f mp4 -n \"{partFile}\"";
        log($"  输出命令: {ffmpegPath} {mp4Args}");
        report("正在生成最终 MP4...", ConcatPhaseEnd, null);
        await RunFFmpegAsync(ffmpegPath, mp4Args, totalDuration,
            fraction => report($"生成 MP4: {fraction * 100:F0}%",
                ConcatPhaseEnd + fraction * (Mp4PhaseEnd - ConcatPhaseEnd), null),
            "生成最终 MP4 失败", cancellationToken);
    }

    private static async Task BuildSegmentsAsync(
        string ffmpegPath,
        IReadOnlyList<string> files,
        PreparedMedia prepared,
        AudioPlan plan,
        IReadOnlyList<string> tsFiles,
        AudioAction?[] produced,
        Action<string> log,
        Action<string, double, string?> report,
        MergeResources resources,
        Action<double>? onTranscodedSeconds,
        CancellationToken cancellationToken)
    {
        var infos = prepared.Infos;
        var count = infos.Length;
        var fractions = new double[count];
        var encode = infos.Select(prepared.Video.NeedsEncoding).ToArray();
        var weights = infos.Select(i => i.Duration > 0 ? i.Duration : 1).ToArray();
        var totalWeight = weights.Sum();
        double total = 0, encoded = 0;
        int completed = 0;

        void Update(int index, double value)
        {
            lock (fractions)
            {
                if (value <= fractions[index]) return;
                var delta = (value - fractions[index]) * weights[index];
                total += delta;
                if (encode[index] && !plan.IsForced && infos[index].Duration > 0)
                {
                    encoded += delta;
                    onTranscodedSeconds?.Invoke(encoded);
                }
                fractions[index] = value;
                if (value == 1) completed++;
                report($"处理分集 · 已完成 {completed}/{count}", total / totalWeight * SegmentPhaseEnd, null);
            }
        }

        // Start long encodes first. The concat list, not worker completion order, determines playback.
        var order = Enumerable.Range(0, count).OrderByDescending(i => encode[i] ? weights[i] : 0);
        await Parallel.ForEachAsync(order, new ParallelOptions
        {
            MaxDegreeOfParallelism = resources.Parallelism,
            CancellationToken = cancellationToken
        }, async (i, token) =>
        {
            var action = plan.Actions[i];
            if (produced[i] != action || !File.Exists(tsFiles[i]))
            {
                var src = files[i];
                var videoTarget = prepared.Video.OutputFor(infos[i]);
                // Retry audio using the original audio source and the already verified video packets.
                var reuse = encode[i] && produced[i] == AudioAction.Copy && File.Exists(tsFiles[i]);
                var output = reuse ? tsFiles[i] + ".retry.ts" : tsFiles[i];
                var args = BuildSegmentArgs(src, output, infos[i], encode[i] ? videoTarget : null, action, plan.Target,
                    resources.EncoderThreads, reuse ? tsFiles[i] : null);
                var video = reuse ? "复用已转码视频" : encode[i] ? "视频重编码" : "视频复制";
                await resources.Slots.WaitAsync(token);
                try
                {
                    lock (fractions) log($"  TS[{i + 1}/{count}] {video}，音频 {action}: {ffmpegPath} {args}");
                    await RunFFmpegAsync(ffmpegPath, args, infos[i].Duration,
                        fraction => Update(i, Math.Min(fraction, 0.999)),
                        $"{(encode[i] ? "统一视频参数" : "转换 TS")}失败: {Path.GetFileName(src)}", token);
                    if (encode[i])
                    {
                        // A codec can silently substitute a different pixel format in a later episode.
                        var segment = await FFmpegHelper.ProbeMediaAsync(output, token);
                        if (segment == null || VideoFormat.From(segment) != videoTarget)
                            throw new InvalidOperationException($"转码结果不符合目标规格 {videoTarget}：{Path.GetFileName(src)}");
                    }
                    if (reuse) File.Move(output, tsFiles[i], true);
                    produced[i] = action;
                }
                finally { resources.Slots.Release(); }
            }
            Update(i, 1);
        });
    }

    private static string EncodeAudio(AudioTarget target) =>
        $"-c:a aac -b:a {target.BitrateKbps}k -ar {target.SampleRate} -ac {target.Channels} " +
        "-af aresample=async=1:first_pts=0";

    private static string EncodeVideo(VideoFormat target, int threads, bool resize)
    {
        var scale = $"scale={target.Width}:{target.Height}:force_original_aspect_ratio=decrease:force_divisible_by=2";
        var pad = $"pad={target.Width}:{target.Height}:(ow-iw)/2:(oh-ih)/2,setsar=1";
        // Several segments can be encoded in parallel. Bound x265's separate worker pool too.
        var encoder = target.Codec == "hevc"
            ? $"libx265 -crf 21 -x265-params pools={threads}:frame-threads=2:log-level=error"
            : "libx264 -crf 18";
        var filter = resize ? $"-vf \"{scale},{pad}\" " : "";
        return $"{filter}-c:v {encoder} -threads:v {threads} -preset veryfast -pix_fmt {target.PixelFormat}";
    }

    private static string BuildSegmentArgs(string src, string tsFile, MediaInfo info, VideoFormat? transcodeTo,
        AudioAction action, AudioTarget? target, int threads, string? previousVideo)
    {
        if (previousVideo != null)
            return $"-xerror -i \"{src}\" -i \"{previousVideo}\" -map 1:V:0 -c:v copy -map 0:a:0 " +
                   $"{EncodeAudio(target!)} -sn -dn -f mpegts -y \"{tsFile}\"";

        var video = "-c:v copy";
        var input = "-xerror ";
        if (transcodeTo is { } format)
        {
            input += "-threads:v 2 -filter_threads 2 ";
            video = EncodeVideo(format, threads, format.Width != info.Width || format.Height != info.Height);
        }
        else if (FFmpegHelper.GetMp4ToAnnexBFilter(info.VideoCodec) is { } bsf)
            video += $" -bsf:v {bsf}";

        input += $"-i \"{src}\" ";
        var audio = "-map 0:a:0? -c:a copy";

        if (action == AudioAction.Transcode && target != null)
            audio = $"-map 0:a:0 {EncodeAudio(target)}";
        else if (action == AudioAction.Silence && target != null)
        {
            var duration = info.Duration > 0 ? $"-t {info.Duration.ToString("0.######", CultureInfo.InvariantCulture)} " : "";
            input += $"-f lavfi {duration}-i anullsrc=channel_layout={target.ChannelLayout}:sample_rate={target.SampleRate} ";
            audio = $"-map 1:a:0 -c:a aac -b:a {target.BitrateKbps}k -shortest";
        }

        return $"{input}-map 0:V:0 {video} {audio} -sn -dn -f mpegts -y \"{tsFile}\"";
    }

    private static async Task<string?> VerifyMergedFileAsync(
        string ffmpegPath,
        string file,
        VideoPlan videoPlan,
        bool hasAudio,
        double expectedDuration,
        long? expectedFrames,
        Action<double> report,
        CancellationToken cancellationToken)
    {
        // Re-encoding the audio cannot restore missing video frames or a wrong video stream.
        // An incompatible direct MP4 is retried as TS by the caller.
        string VideoProblem(string detail) => videoPlan.KeepsSourceSizes
            ? throw new InvalidOperationException(detail) : detail;

        var info = await FFmpegHelper.ProbeMediaAsync(file, cancellationToken);
        if (info == null || info.Duration <= 0)
            return VideoProblem("无法读取合并结果或结果时长无效");
        var reference = videoPlan.Target;
        var decodeVideo = videoPlan.TranscodeCount > 0;
        if (info.VideoCodec != reference.Codec || info.Width != reference.Width || info.Height != reference.Height ||
            ((decodeVideo || videoPlan.KeepsSourceSizes) && info.PixelFormat != reference.PixelFormat))
            return VideoProblem("合并结果缺少有效视频流或视频参数发生改变");

        if (expectedFrames.HasValue && info.VideoFrames != expectedFrames)
            return VideoProblem($"合并后视频帧数不符（期望 {expectedFrames}，实际 {info.VideoFrames}）");
        if (expectedDuration > 0 && Math.Abs(info.Duration - expectedDuration) > Math.Max(1.0, expectedDuration * 0.02))
            return $"总时长与各分集之和不符（期望 {expectedDuration:F1}s，实际 {info.Duration:F1}s）";

        if (hasAudio && info.Audio == null)
            return "合并结果缺少音轨";
        if (info.VideoDuration is > 0 && info.AudioDuration is > 0)
        {
            var diff = Math.Abs(info.VideoDuration.Value - info.AudioDuration.Value);
            if (diff > Math.Max(1.0, info.VideoDuration.Value * 0.02))
                return $"音视频时长不一致（视频 {info.VideoDuration:F1}s，音频 {info.AudioDuration:F1}s）";
        }

        var decode = await FFmpegHelper.VerifyMediaAsync(ffmpegPath, file, decodeVideo, cancellationToken,
            seconds => report(Math.Clamp(seconds / info.Duration, 0, 1)));
        if (!decode.Ok)
            return $"音视频校验出错（退出码 {decode.ExitCode}，{decode.ErrorLines} 行错误，首条: {Truncate(decode.FirstError, 120)}）";

        return null;
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private static async Task RunFFmpegAsync(
        string ffmpegPath,
        string arguments,
        double durationSeconds,
        Action<double>? onProgress,
        string errorContext,
        CancellationToken cancellationToken,
        bool rejectErrors = false)
    {
        const string options = "-hide_banner -nostdin -loglevel error -nostats -progress pipe:1";
        var tail = new Queue<string>();
        Action<double>? seconds = durationSeconds > 0 && onProgress != null
            ? value => onProgress(Math.Clamp(value / durationSeconds, 0, 1)) : null;
        var code = await MediaProcess.RunAsync(ffmpegPath, $"{options} {arguments}", cancellationToken,
            stdout: line => MediaProcess.ReadProgress(line, seconds),
            stderr: line =>
            {
                if (string.IsNullOrWhiteSpace(line)) return;
                tail.Enqueue(Truncate(line.Trim(), 300));
                if (tail.Count > 3) tail.Dequeue();
            });

        if (code != 0 || (rejectErrors && tail.Count > 0))
        {
            var detail = string.Join(" | ", tail);
            throw new InvalidOperationException(
                $"{errorContext} (FFmpeg 退出代码: {code})" +
                (detail.Length > 0 ? $" — {Truncate(detail, 300)}" : ""));
        }
    }
}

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
        CancellationToken cancellationToken)
    {
        var files = group.VideoFiles;
        if (files.Count == 0)
            throw new InvalidOperationException("没有可合并的视频文件。");

        report($"正在分析 {files.Count} 个文件...", 0, null);
        var infos = await ProbeAllAsync(files, cancellationToken);
        var videoPlan = VideoPlan.Create(infos);
        var expectedDuration = infos.All(i => i.Duration > 0) ? infos.Sum(i => i.Duration) : 0;
        var audios = infos.Select(i => i.Audio).ToList();
        var plan = AudioPlan.Create(audios);
        var copySingle = files.Count == 1 && Path.GetExtension(files[0]).Equals(".mp4", StringComparison.OrdinalIgnoreCase)
            && infos[0].FormatName?.Split(',').Contains("mp4") == true;

        log($"  输出文件: {outputFile}");
        log(expectedDuration > 0 ? $"  总时长: {expectedDuration:F2} 秒" : "  总时长未知");
        for (int i = 0; i < files.Count; i++)
            log($"    [{i + 1,3}] {Path.GetFileName(files[i])}: {VideoFormat.From(infos[i])}，{audios[i]?.ToString() ?? "无音轨"}");
        if (videoPlan.TranscodeCount > 0)
        {
            var message = $"视频参数不一致，自动统一为 {videoPlan.Target}，" +
                $"{files.Count - videoPlan.TranscodeCount} 集直接复制，{videoPlan.TranscodeCount} 集重编码。";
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
                if (copySingle)
                {
                    report($"正在复制 {Path.GetFileName(files[0])}...", 5, null);
                    await using var source = File.OpenRead(files[0]);
                    await using var destination = new FileStream(partFile, FileMode.CreateNew, FileAccess.Write,
                        FileShare.None, 81920, useAsync: true);
                    await source.CopyToAsync(destination, cancellationToken);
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
                else
                {
                    await ConcatVideosAsync(ffmpegPath, files, infos, videoPlan.Target, plan, expectedDuration, tempDir!.FullName,
                        partFile, produced, report, log, cancellationToken);
                }

                report(videoPlan.TranscodeCount > 0 ? "正在逐帧校验合并结果..." : "正在校验合并结果...", Mp4PhaseEnd, null);
                var problem = await VerifyMergedFileAsync(ffmpegPath, partFile, videoPlan, plan.HasAudio,
                    expectedDuration, cancellationToken);
                if (problem == null) break;

                log($"  校验未通过: {problem}");
                if (copySingle || plan.IsForced || !plan.Actions.Contains(AudioAction.Copy))
                    throw new InvalidOperationException($"合并结果未通过完整性校验，已放弃输出: {problem}");

                File.Delete(partFile);
                plan = AudioPlan.Create(audios, forceTranscodeAll: true);
                log($"  重试: {plan.Summary}");
                report("正在统一重编码音频后重试...", 0,
                    $"[{DateTime.Now:HH:mm:ss}] ⚠ 校验未通过（{problem}），改用安全模式重试");
            }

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

    private static async Task<MediaInfo[]> ProbeAllAsync(IReadOnlyList<string> files, CancellationToken cancellationToken)
    {
        var infos = new MediaInfo[files.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, files.Count), new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 8),
            CancellationToken = cancellationToken
        }, async (index, token) =>
        {
            var file = files[index];
            var info = await FFmpegHelper.ProbeMediaAsync(file, token)
                ?? throw new InvalidOperationException($"无法读取媒体信息（文件损坏或格式不支持）: {Path.GetFileName(file)}");
            if (info.VideoCodec == null || info.Width <= 0 || info.Height <= 0)
                throw new InvalidOperationException($"没有可用的视频流: {Path.GetFileName(file)}");
            infos[index] = info;
        });

        return infos;
    }

    private static async Task ConcatVideosAsync(
        string ffmpegPath,
        IReadOnlyList<string> files,
        MediaInfo[] infos,
        VideoFormat videoTarget,
        AudioPlan plan,
        double totalDuration,
        string tempDir,
        string partFile,
        AudioAction?[] produced,
        Action<string, double, string?> report,
        Action<string> log,
        CancellationToken cancellationToken)
    {
        var count = files.Count;
        var tsFiles = Enumerable.Range(0, count).Select(i => Path.Combine(tempDir, $"seg_{i:D4}.ts")).ToArray();
        var tsListFile = Path.Combine(tempDir, "concat.txt");
        var mergedTs = Path.Combine(tempDir, "merged.ts");

        report("正在转换为 TS 格式...", 0, plan.AdjustedCount > 0 ? $"[{DateTime.Now:HH:mm:ss}] {plan.Summary}" : null);
        await BuildSegmentsAsync(ffmpegPath, files, infos, videoTarget, plan, tsFiles, produced, log, report, cancellationToken);

        // Only generated ASCII filenames go into the list. FFmpeg resolves them relative to the list file.
        var lines = tsFiles.Select(file => $"file '{Path.GetFileName(file)}'");
        await File.WriteAllLinesAsync(tsListFile, lines, cancellationToken);
        var concatArgs = $"-f concat -i \"{tsListFile}\" -map 0:V:0 -map 0:a:0? -c copy -y \"{mergedTs}\"";
        log($"  合并命令: {ffmpegPath} {concatArgs}");
        report($"正在拼接 {count} 个 TS 片段...", SegmentPhaseEnd, null);
        await RunFFmpegAsync(ffmpegPath, concatArgs, 0, null, "合并 TS 片段失败", cancellationToken);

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
        MediaInfo[] infos,
        VideoFormat videoTarget,
        AudioPlan plan,
        IReadOnlyList<string> tsFiles,
        AudioAction?[] produced,
        Action<string> log,
        Action<string, double, string?> report,
        CancellationToken cancellationToken)
    {
        var count = infos.Length;
        var fractions = new double[count];
        double total = 0;
        int completed = 0;

        void Update(int index, double value)
        {
            lock (fractions)
            {
                if (value <= fractions[index]) return;
                total += value - fractions[index];
                fractions[index] = value;
                if (value == 1) completed++;
                report($"转换 TS: 已完成 {completed}/{count}", total / count * SegmentPhaseEnd, null);
            }
        }

        await Parallel.ForEachAsync(Enumerable.Range(0, count), new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
            CancellationToken = cancellationToken
        }, async (i, token) =>
        {
            var action = plan.Actions[i];
            if (produced[i] != action || !File.Exists(tsFiles[i]))
            {
                var src = files[i];
                var transcode = VideoFormat.From(infos[i]) != videoTarget;
                var args = BuildSegmentArgs(src, tsFiles[i], infos[i], transcode ? videoTarget : null, action, plan.Target);
                var video = transcode ? "视频重编码" : "视频复制";
                lock (fractions) log($"  TS[{i + 1}/{count}] {video}，音频 {action}: {ffmpegPath} {args}");
                await RunFFmpegAsync(ffmpegPath, args, infos[i].Duration,
                    fraction => Update(i, Math.Min(fraction, 0.999)),
                    $"{(transcode ? "统一视频参数" : "转换 TS")}失败: {Path.GetFileName(src)}", token);
                if (transcode)
                {
                    // An encoder can silently substitute a different pixel format. The MP4
                    // header alone would miss such a change in a later episode.
                    var segment = await FFmpegHelper.ProbeMediaAsync(tsFiles[i], token);
                    if (segment == null || VideoFormat.From(segment) != videoTarget)
                        throw new InvalidOperationException($"转码结果不符合目标规格 {videoTarget}：{Path.GetFileName(src)}");
                }
                produced[i] = action;
            }
            Update(i, 1);
        });
    }

    private static string EncodeAudio(AudioTarget target) =>
        $"-c:a aac -b:a {target.BitrateKbps}k -ar {target.SampleRate} -ac {target.Channels} " +
        "-af aresample=async=1:first_pts=0";

    private static string EncodeVideo(VideoFormat target)
    {
        var scale = $"scale={target.Width}:{target.Height}:force_original_aspect_ratio=decrease:force_divisible_by=2";
        var pad = $"pad={target.Width}:{target.Height}:(ow-iw)/2:(oh-ih)/2,setsar=1";
        // Several segments can be encoded in parallel. Bound x265's separate worker pool too.
        var encoder = target.Codec == "hevc"
            ? "libx265 -crf 21 -x265-params pools=2:frame-threads=2:log-level=error"
            : "libx264 -crf 18";
        return $"-vf \"{scale},{pad}\" -c:v {encoder} -threads:v 2 -preset veryfast -pix_fmt {target.PixelFormat}";
    }

    private static string BuildSegmentArgs(string src, string tsFile, MediaInfo info, VideoFormat? transcodeTo,
        AudioAction action, AudioTarget? target)
    {
        var video = "-c:v copy";
        var input = "-xerror ";
        if (transcodeTo is { } format)
        {
            input += "-threads:v 2 -filter_threads 2 ";
            video = EncodeVideo(format);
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
        CancellationToken cancellationToken)
    {
        var info = await FFmpegHelper.ProbeMediaAsync(file, cancellationToken);
        if (info == null || info.Duration <= 0)
            return "无法读取合并结果或结果时长无效";
        var reference = videoPlan.Target;
        var decodeVideo = videoPlan.TranscodeCount > 0;
        if (info.VideoCodec != reference.Codec || info.Width != reference.Width || info.Height != reference.Height ||
            (decodeVideo && info.PixelFormat != reference.PixelFormat))
            return "合并结果缺少有效视频流或视频参数发生改变";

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

        var decode = await FFmpegHelper.VerifyMediaAsync(ffmpegPath, file, decodeVideo, cancellationToken);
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
        CancellationToken cancellationToken)
    {
        const string options = "-hide_banner -nostdin -loglevel error -nostats -progress pipe:1";
        const string timeKey = "out_time_us=";
        var tail = new Queue<string>();
        var code = await MediaProcess.RunAsync(ffmpegPath, $"{options} {arguments}", cancellationToken,
            stdout: line =>
            {
                if (onProgress != null && durationSeconds > 0 && line.StartsWith(timeKey, StringComparison.Ordinal) &&
                    long.TryParse(line.AsSpan(timeKey.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var us))
                    onProgress(Math.Clamp(us / 1_000_000.0 / durationSeconds, 0, 1));
            },
            stderr: line =>
            {
                if (string.IsNullOrWhiteSpace(line)) return;
                tail.Enqueue(Truncate(line.Trim(), 300));
                if (tail.Count > 3) tail.Dequeue();
            });

        if (code != 0)
        {
            var detail = string.Join(" | ", tail);
            throw new InvalidOperationException(
                $"{errorContext} (FFmpeg 退出代码: {code})" +
                (detail.Length > 0 ? $" — {Truncate(detail, 300)}" : ""));
        }
    }
}

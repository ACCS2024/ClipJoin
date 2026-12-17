using System.Text.Json;

namespace ClipJoin.Tests;

public class AudioPlanTests
{
    private static readonly AudioStreamInfo Stereo = new("aac", "LC", 48000, 2);

    [Fact]
    public void KeepsMatchingTracksAndFillsMissingEpisodes()
    {
        AudioStreamInfo?[] tracks = [Stereo, Stereo, new("aac", "LC", 44100, 1), null];
        var plan = AudioPlan.Create(tracks);
        Assert.Equal(new AudioTarget(48000, 2), plan.Target);
        Assert.Equal(new[] { AudioAction.Copy, AudioAction.Copy, AudioAction.Transcode, AudioAction.Silence }, plan.Actions);

        var retry = AudioPlan.Create(tracks, forceTranscodeAll: true);
        Assert.Equal(new[] { AudioAction.Transcode, AudioAction.Transcode, AudioAction.Transcode, AudioAction.Silence }, retry.Actions);
    }

    [Fact]
    public void DoesNotInventAudioForSilentVideos()
    {
        var plan = AudioPlan.Create([null, null]);
        Assert.False(plan.HasAudio);
        Assert.All(plan.Actions, action => Assert.Equal(AudioAction.None, action));
    }

    [Fact]
    public void CopiesCompatibleAudioAndConvertsPcmEvenWhenEveryTrackMatches()
    {
        var pcm = new AudioStreamInfo("pcm_s16le", "", 44100, 2);
        Assert.All(AudioPlan.Create([Stereo, Stereo]).Actions, action => Assert.Equal(AudioAction.Copy, action));
        Assert.All(AudioPlan.Create([pcm, pcm]).Actions, action => Assert.Equal(AudioAction.Transcode, action));
    }
}

public class VideoPlanTests
{
    private static readonly MediaInfo Video = new("h264", 1, null, null, 1)
        { Width = 160, Height = 120, PixelFormat = "yuv420p" };

    [Fact]
    public void MatchingVideosNeedNoEncoder()
    {
        var matching = Video with { PixelFormat = "yuv444p" };
        Assert.Equal(0, VideoPlan.Create([matching, matching]).TranscodeCount);
    }

    [Fact]
    public void TiesUseTheFirstEncodableFormatInPlaybackOrder()
    {
        var first = Video with { PixelFormat = "yuv420p10le" };
        var plan = VideoPlan.Create([Video with { Width = 159 }, first, Video, Video with { VideoCodec = "hevc" }]);
        Assert.Equal(VideoFormat.From(first), plan.Target);
        Assert.Equal(3, plan.TranscodeCount);
    }

    [Fact]
    public void RejectsMixedFormatsWithoutAnEncodableTarget()
    {
        Assert.Throws<InvalidOperationException>(() =>
            VideoPlan.Create([Video with { VideoCodec = "vp9" }, Video with { PixelFormat = "yuv444p" }]));
    }
}

/// <summary>Real FFmpeg integration tests, with short generated inputs and no external downloads.</summary>
public class MediaTests : IDisposable
{
    private const string H264 = "libx264 -preset ultrafast";
    private const string Hevc = "libx265 -preset ultrafast -x265-params pools=none:frame-threads=1:log-level=error";
    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("clipjoin tests ' ");
    private readonly string _ffmpeg = FFmpegHelper.FindFFmpeg() ?? throw new InvalidOperationException("需要在 PATH 中安装 FFmpeg");
    private string Output => Path.Combine(_work.FullName, "合并结果.mp4");

    [Fact]
    public async Task SingleMp4IsByteIdenticalAndLeavesUnrelatedPartFileAlone()
    {
        var video = await CreateVideoAsync("单集.mp4");
        await File.WriteAllTextAsync(Output + ".part", "unrelated");
        await MergeAsync([video]);
        Assert.Equal(await File.ReadAllBytesAsync(video), await File.ReadAllBytesAsync(Output));
        Assert.Equal("unrelated", await File.ReadAllTextAsync(Output + ".part"));
    }

    [Fact]
    public async Task SingleMkvIsRemuxedIntoARealMp4()
    {
        var video = await CreateVideoAsync("单集.mkv", "-c:a pcm_s16le");
        await MergeAsync([video]);
        var info = await FFmpegHelper.ProbeMediaAsync(Output);
        Assert.NotNull(info);
        Assert.Contains("mp4", info.FormatName?.Split(',') ?? []);
        Assert.Equal("h264", info.VideoCodec);
        Assert.Equal("aac", info.Audio?.CodecName);
    }

    [Theory]
    [InlineData(H264)]
    [InlineData(Hevc)]
    public async Task CompatibleMp4UsesDirectConcatAndVerifiesEveryFrameIsPresent(string codec)
    {
        var file = await CreateVideoAsync("第一集 ' 空格.mp4", "-c:a aac -ar 44100 -ac 2", encoder: codec);
        var log = new List<string>();
        await MergeAsync([file, file, file], log: log.Add);

        Assert.Contains(log, line => line.Contains("快速合并："));
        Assert.DoesNotContain(log, line => line.Contains("TS["));
        Assert.Equal(75L, (await FFmpegHelper.ProbeMediaAsync(Output))?.VideoFrames);
        Assert.True((await FFmpegHelper.VerifyAudioDecodeAsync(_ffmpeg, Output)).Ok);
        await AssertUniformFramesAsync();
    }

    [Fact]
    public async Task FailedDirectVerificationFallsBackBeforePublishing()
    {
        var source = await CreateVideoAsync("same.mp4");
        var log = new List<string>();
        var interrupted = false;
        await File.WriteAllTextAsync(Output, "original");
        await MergeAsync([source, source], progress: (phase, _, _) =>
        {
            if (interrupted || !phase.StartsWith("正在校验音视频")) return;
            interrupted = true;
            Assert.Equal("original", File.ReadAllText(Output));
            File.WriteAllText(Assert.Single(_work.GetFiles("*.part")).FullName, "incomplete");
        }, log: log.Add);

        Assert.True(interrupted);
        Assert.Contains(log, line => line.Contains("快速合并："));
        Assert.Equal(2, log.Count(line => line.Contains("TS[")));
        Assert.Equal(50L, (await FFmpegHelper.ProbeMediaAsync(Output))?.VideoFrames);
        Assert.Empty(_work.GetFiles("*.part"));
    }

    [Fact]
    public async Task AudioRetryReusesVideoAlreadyEncodedForAnOutlier()
    {
        var first = await CreateVideoAsync("first.mp4", "-c:a aac -ar 44100 -ac 2", size: "128x96");
        var second = await CreateVideoAsync("matching.mp4", "-c:a aac -ar 44100 -ac 2");
        var silent = await CreateVideoAsync("silent.mp4");
        var log = new List<string>();
        var interrupted = false;
        await MergeAsync([first, second, second], progress: (phase, _, _) =>
        {
            if (interrupted || !phase.StartsWith("正在逐帧校验")) return;
            interrupted = true;
            File.Copy(silent, Assert.Single(_work.GetFiles("*.part")).FullName, overwrite: true);
        }, log: log.Add);

        Assert.True(interrupted);
        Assert.Single(log, line => line.Contains("-c:v libx264"));
        Assert.Single(log, line => line.Contains("复用已转码视频"));
        Assert.True((await FFmpegHelper.VerifyAudioDecodeAsync(_ffmpeg, Output)).Ok);
        await AssertUniformFramesAsync();
    }

    [Fact]
    public async Task DoesNotRestoreFramesBeforeAnMp4EditPoint()
    {
        var source = Path.Combine(_work.FullName, "original.mp4");
        var cut = Path.Combine(_work.FullName, "cut.mp4");
        await GenerateAsync($"-f lavfi -i testsrc2=s=160x120:r=25 -t 6 -c:v {H264} -g 250 -threads 1 \"{source}\"");
        await GenerateAsync($"-ss 5 -i \"{source}\" -c copy \"{cut}\"");
        var log = new List<string>();
        await MergeAsync([cut, cut, cut], log: log.Add);
        Assert.DoesNotContain(log, line => line.Contains("快速合并："));
        await AssertUniformFramesAsync();
    }

    [Fact]
    public async Task DifferentTimeBasesStillUseSegmentsWithoutVideoEncoding()
    {
        var first = await CreateVideoAsync("first.mp4");
        var second = Path.Combine(_work.FullName, "different.mp4");
        await GenerateAsync($"-i \"{first}\" -c copy -video_track_timescale 90000 \"{second}\"");
        var log = new List<string>();
        await MergeAsync([first, second], log: log.Add);
        Assert.DoesNotContain(log, line => line.Contains("快速合并："));
        Assert.Equal(2, log.Count(line => line.Contains("视频复制")));
        Assert.Equal(50L, (await FFmpegHelper.ProbeMediaAsync(Output))?.VideoFrames);
    }

    [Fact]
    public async Task PreparedMediaMeasuresOnlyChangedVideoAndRejectsEditedSources()
    {
        var regular = await CreateVideoAsync("first.mp4");
        var other = await CreateVideoAsync("second.mp4", size: "320x240");
        var group = new MergeGroup { VideoFiles = [regular, regular, other] };
        var prepared = await MediaMerger.PrepareAsync(group, default);
        Assert.Equal(3, prepared.Duration);
        Assert.Equal(1, prepared.TranscodeDuration);
        Assert.False(prepared.CanJoinDirectly(group.VideoFiles));

        await File.WriteAllTextAsync(Output, "original");
        await File.AppendAllTextAsync(other, "changed");
        await Assert.ThrowsAsync<IOException>(() =>
            MediaMerger.MergeAsync(_ffmpeg, group, Output, true, (_, _, _) => { }, _ => { }, default, prepared));
        await AssertOriginalPreservedAsync();
    }

    [Theory]
    [InlineData(4, 2, 2)]
    [InlineData(28, 4, 3)]
    [InlineData(56, 4, 6)]
    public void BatchSharesABoundedEncoderBudget(int cores, int slots, int pool)
    {
        using var resources = new MergeResources(cores);
        Assert.Equal(slots, resources.Slots.CurrentCount);
        Assert.Equal(pool, resources.EncoderThreads);
    }

    [Fact]
    public async Task MergesDifferentSampleRatesAndSilentVideoWithOneContinuousTrack()
    {
        var first = await CreateVideoAsync("第一集.mp4", "-c:a aac -ar 48000 -ac 2");
        var silent = await CreateVideoAsync("第二集.mp4");
        var third = await CreateVideoAsync("第三集.mkv", "-c:a aac -ar 44100 -ac 1");
        await MergeAsync([first, silent, third]);

        var info = await FFmpegHelper.ProbeMediaAsync(Output);
        Assert.NotNull(info);
        Assert.Equal(new AudioStreamInfo("aac", "LC", 48000, 2), info.Audio);
        Assert.InRange(info.VideoDuration ?? 0, 2.8, 3.3);
        Assert.InRange(info.AudioDuration ?? 0, 2.8, 3.3);
        Assert.True((await FFmpegHelper.VerifyAudioDecodeAsync(_ffmpeg, Output)).Ok);
    }

    [Fact]
    public async Task MergesSilentVideosWithoutAddingAnAudioTrack()
    {
        var video = await CreateVideoAsync("无声.mp4");
        await MergeAsync([video, video]);
        var info = await FFmpegHelper.ProbeMediaAsync(Output);
        Assert.NotNull(info);
        Assert.Null(info.Audio);
        Assert.InRange(info.VideoDuration ?? 0, 1.9, 2.1);
    }

    [Theory]
    [InlineData("158x120", "hevc")]
    [InlineData("120x160", "h264")]
    public async Task AdaptsOnlyTheFirstOutlierAndFillsMissingAudio(string size, string targetCodec)
    {
        var first = await CreateVideoAsync("第一集.mp4", size: size, encoder: Hevc);
        var matching = await CreateVideoAsync("后续分集.mp4", "-c:a aac -ar 48000 -ac 2",
            encoder: targetCodec == "hevc" ? Hevc : H264);
        var log = new List<string>();
        await MergeAsync([first, matching, matching], log: log.Add);

        Assert.Equal(2, log.Count(line => line.Contains("-c:v copy ")));
        Assert.Single(log, line => line.Contains("-c:v libx26"));
        var info = await FFmpegHelper.ProbeMediaAsync(Output);
        Assert.NotNull(info);
        Assert.Equal(targetCodec, info.VideoCodec);
        Assert.Equal(new AudioStreamInfo("aac", "LC", 48000, 2), info.Audio);
        Assert.InRange(info.AudioDuration ?? 0, 2.8, 3.3);
        await AssertUniformFramesAsync();
    }

    [Fact]
    public async Task UnsupportedMixedVideoPreservesOriginal()
    {
        var first = await CreateVideoAsync("第一集.mp4", encoder: "mpeg4");
        var second = await CreateVideoAsync("第二集.mp4", size: "320x240", encoder: "mpeg4");
        await File.WriteAllTextAsync(Output, "original");
        await Assert.ThrowsAsync<InvalidOperationException>(() => MergeAsync([first, second]));
        await AssertOriginalPreservedAsync();
    }

    [Fact]
    public async Task RejectsAudioOnlyMp4()
    {
        var file = Path.Combine(_work.FullName, "audio.mp4");
        await GenerateAsync($"-f lavfi -i sine -t 1 -c:a aac \"{file}\"");
        await Assert.ThrowsAsync<InvalidOperationException>(() => MergeAsync([file]));
        Assert.False(File.Exists(Output));
    }

    [Fact]
    public async Task RejectsTruncatedSilentVideoEvenWhenItsHeaderIsIntact()
    {
        var file = Path.Combine(_work.FullName, "truncated.mp4");
        await GenerateAsync($"-f lavfi -i testsrc2=s=160x120 -t 2 -c:v libx264 -threads 1 -movflags +faststart \"{file}\"");
        using (var stream = File.OpenWrite(file))
            stream.SetLength(stream.Length / 2);
        Assert.Equal("h264", (await FFmpegHelper.ProbeMediaAsync(file))?.VideoCodec);
        await File.WriteAllTextAsync(Output, "original");
        await Assert.ThrowsAsync<InvalidOperationException>(() => MergeAsync([file]));
        await AssertOriginalPreservedAsync();
    }

    [Fact]
    public async Task DoesNotOverwriteAFileThatAppearedAfterPreflight()
    {
        var video = await CreateVideoAsync("input.mp4");
        await File.WriteAllTextAsync(Output, "original");
        await Assert.ThrowsAsync<IOException>(() => MergeAsync([video], overwrite: false));
        await AssertOriginalPreservedAsync();
    }

    [Fact]
    public async Task CancellationBeforeVerificationDiscardsPartialFile()
    {
        var video = await CreateVideoAsync("input.mp4");
        await File.WriteAllTextAsync(Output, "original");
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            MergeAsync([video], progress: (_, percent, _) =>
            {
                if (percent >= 90) cancel.Cancel();
            }, token: cancel.Token));
        await AssertOriginalPreservedAsync();
    }

    [Fact]
    public async Task CancellationInterruptsRunningFfmpeg()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var started = false;
        var args = "-nostdin -loglevel error -progress pipe:1 -re -f lavfi -i color=s=64x64 -t 20 -f null -";
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            MediaProcess.RunAsync(_ffmpeg, args, cancel.Token, stdout: line =>
            {
                if (line.StartsWith("frame=", StringComparison.Ordinal))
                {
                    started = true;
                    cancel.Cancel();
                }
            }));
        Assert.True(started);
    }

    private async Task AssertUniformFramesAsync()
    {
        // The MP4 stream header alone cannot detect resolution changes at episode boundaries.
        var args = $"-v error -select_streams V:0 -show_entries frame=width,height,pix_fmt -of json \"{Output}\"";
        var lines = new List<string>();
        var code = await MediaProcess.RunAsync(FFmpegHelper.FindFFprobe()!, args, CancellationToken.None, stdout: lines.Add);
        Assert.Equal(0, code);
        using var json = JsonDocument.Parse(string.Join("\n", lines));
        var frames = json.RootElement.GetProperty("frames");
        Assert.Equal(75, frames.GetArrayLength());
        Assert.All(frames.EnumerateArray(), frame =>
        {
            Assert.Equal(160, frame.GetProperty("width").GetInt32());
            Assert.Equal(120, frame.GetProperty("height").GetInt32());
            Assert.Equal("yuv420p", frame.GetProperty("pix_fmt").GetString());
        });
    }

    private async Task AssertOriginalPreservedAsync()
    {
        Assert.Equal("original", await File.ReadAllTextAsync(Output));
        Assert.Empty(_work.GetFiles("*.part"));
    }

    private Task MergeAsync(List<string> inputs, bool overwrite = true,
        Action<string, double, string?>? progress = null, CancellationToken token = default, Action<string>? log = null) =>
        MediaMerger.MergeAsync(_ffmpeg, new MergeGroup { VideoFiles = inputs }, Output, overwrite,
            progress ?? ((_, _, _) => { }), log ?? (_ => { }), token);

    private async Task<string> CreateVideoAsync(string name, string? audio = null, string size = "160x120", string encoder = H264)
    {
        var file = Path.Combine(_work.FullName, name);
        var sound = audio == null ? "-an" : $"-f lavfi -i sine {audio}";
        await GenerateAsync($"-f lavfi -i color=s={size}:r=25 {sound} -t 1 -c:v {encoder} -threads:v 1 \"{file}\"");
        return file;
    }

    private async Task GenerateAsync(string args)
    {
        var errors = new List<string>();
        var code = await MediaProcess.RunAsync(_ffmpeg, "-nostdin -loglevel error " + args,
            CancellationToken.None, stderr: errors.Add);
        Assert.True(code == 0, string.Join(Environment.NewLine, errors));
    }

    public void Dispose() => _work.Delete(recursive: true);
}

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

/// <summary>Real FFmpeg integration tests, with short generated inputs and no external downloads.</summary>
public class MediaTests : IDisposable
{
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

    [Fact]
    public async Task RejectsMismatchedVideoAndPreservesOriginal()
    {
        var first = await CreateVideoAsync("第一集.mp4");
        var second = await CreateVideoAsync("第二集.mp4", size: "320x240");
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

    private async Task AssertOriginalPreservedAsync()
    {
        Assert.Equal("original", await File.ReadAllTextAsync(Output));
        Assert.Empty(_work.GetFiles("*.part"));
    }

    private Task MergeAsync(List<string> inputs, bool overwrite = true,
        Action<string, double, string?>? progress = null, CancellationToken token = default) =>
        MediaMerger.MergeAsync(_ffmpeg, new MergeGroup { VideoFiles = inputs }, Output, overwrite,
            progress ?? ((_, _, _) => { }), _ => { }, token);

    private async Task<string> CreateVideoAsync(string name, string? audio = null, string size = "160x120")
    {
        var file = Path.Combine(_work.FullName, name);
        var sound = audio == null ? "-an" : $"-f lavfi -i sine {audio}";
        await GenerateAsync($"-f lavfi -i color=s={size}:r=25 {sound} -t 1 -c:v libx264 -threads 1 -preset ultrafast \"{file}\"");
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

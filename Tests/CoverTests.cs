namespace ClipJoin.Tests;

public sealed class CoverTests : IDisposable
{
    private readonly DirectoryInfo _input = Directory.CreateTempSubdirectory("cover ' 测试 ");
    private readonly DirectoryInfo _output = Directory.CreateTempSubdirectory("output ");
    private readonly string _ffmpeg = FFmpegHelper.FindFFmpeg()!;

    [Theory]
    [InlineData("jpg", "1080x1620", 540, 810)]
    [InlineData("jpeg", "2048x1024", 810, 405)]
    [InlineData("bmp", "1200x1200", 540, 540)]
    [InlineData("png", "1080x1920", 456, 810)]
    [InlineData("webp", "1080x1620", 540, 810)]
    public async Task DownscalesWithoutChangingSource(string format, string size, int width, int height)
    {
        var path = await GenerateAsync($"海报.{format}", $"testsrc2=s={size}");
        var original = await File.ReadAllBytesAsync(path);
        var result = await Export(path);

        Assert.Null(result.Warning);
        Assert.True(result.SavedBytes > 0, $"Original={result.OriginalBytes}, output={result.OutputBytes}");
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
        var info = await FFmpegHelper.ProbeMediaAsync(result.Path);
        Assert.NotNull(info);
        Assert.Equal((width, height), (info.Width, info.Height));
        Assert.Equal(format == "webp" ? "webp" : "mjpeg", info.VideoCodec);
        Assert.Equal(format switch { "webp" => ".webp", "jpeg" => ".jpeg", _ => ".jpg" }, Path.GetExtension(result.Path));
        Assert.Empty(_output.GetFiles("*.part"));
    }

    [Fact]
    public async Task PreservesPngAlphaChannel()
    {
        var path = await GenerateAsync("透明.png", "testsrc2=s=1080x1620,format=rgba,colorchannelmixer=aa=0.5");
        var result = await Export(path);
        Assert.Null(result.Warning);
        Assert.True(result.SavedBytes > 0);
        var info = await FFmpegHelper.ProbeMediaAsync(result.Path);
        Assert.Equal("rgba", info?.PixelFormat);
        Assert.Equal(540, info?.Width);
    }

    [Theory]
    [InlineData("cover.jpg", "120x180", true)]
    [InlineData("cover.jpg", "1080x1620", false)]
    [InlineData("cover.gif", "1080x1620", true)]
    public async Task KeepsOriginalForSmallImagesDisabledCompressionAndGif(string name, string size, bool enabled)
    {
        var source = await GenerateAsync(name, $"testsrc2=s={size}");
        var result = await Export(source, enabled);
        Assert.Null(result.Warning);
        Assert.Equal(0, result.SavedBytes);
        Assert.Equal(await File.ReadAllBytesAsync(source), await File.ReadAllBytesAsync(result.Path));
    }

    [Theory]
    [InlineData("png", "-f apng")]
    [InlineData("webp", "-c:v libwebp_anim")]
    public async Task AnimatedImagesRemainByteIdentical(string extension, string codec)
    {
        var source = Path.Combine(_input.FullName, $"animated.{extension}");
        var args = $"-nostdin -v error -f lavfi -i testsrc2=s=720x1080:r=2 -frames:v 2 -threads 1 {codec} \"{source}\"";
        Assert.Equal(0, await MediaProcess.RunAsync(_ffmpeg, args, CancellationToken.None));
        var original = await File.ReadAllBytesAsync(source);
        var result = await Export(source);
        Assert.Null(result.Warning);
        Assert.Equal(original, await File.ReadAllBytesAsync(result.Path));
    }

    [Fact]
    public async Task AnAlreadyHighlyCompressedWebpNeverGrows()
    {
        var source = Path.Combine(_input.FullName, "small.webp");
        var args = $"-nostdin -v error -f lavfi -i testsrc2=s=1080x1620 -frames:v 1 -threads 1 -quality 2 \"{source}\"";
        Assert.Equal(0, await MediaProcess.RunAsync(_ffmpeg, args, CancellationToken.None));
        var result = await Export(source);
        Assert.Null(result.Warning);
        Assert.True(result.OutputBytes <= result.OriginalBytes);
        if (result.SavedBytes == 0)
            Assert.Equal(await File.ReadAllBytesAsync(source), await File.ReadAllBytesAsync(result.Path));
    }

    [Fact]
    public async Task FailedCompressionFallsBackWithoutReplacingExistingFile()
    {
        var source = Path.Combine(_input.FullName, "坏图.jpg");
        var existing = Path.Combine(_output.FullName, "坏图.jpg");
        await File.WriteAllTextAsync(source, "bad jpg");
        await File.WriteAllTextAsync(existing, "existing");
        var result = await Export(source);
        Assert.NotNull(result.Warning);
        Assert.Equal("bad jpg", await File.ReadAllTextAsync(result.Path));
        Assert.Equal("existing", await File.ReadAllTextAsync(existing));
        Assert.Empty(_output.GetFiles("*.part"));
    }

    [Fact]
    public async Task SimultaneousPublicationDoesNotOverwriteACover()
    {
        var original = Path.Combine(_input.FullName, "cover.jpg");
        await File.WriteAllTextAsync(original, "photo");
        var copies = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Export(original, false)));
        Assert.Equal(8, copies.Select(r => r.Path).Distinct().Count());
        Assert.All(copies, r => Assert.Equal("photo", File.ReadAllText(r.Path)));
        Assert.Empty(_output.GetFiles("*.part"));
    }

    [Fact]
    public async Task CancellationDoesNotPublishOrCopyFallback()
    {
        var path = await GenerateAsync("poster.jpg", "testsrc2=s=1080x1620");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CoverExporter.ExportAsync(_ffmpeg, path, _output.FullName, "", true, new CancellationToken(true)));
        Assert.Empty(_output.GetFiles());
    }

    [Fact]
    public async Task BatchReportsSavingsAndKeepsVideoWhenOtherCoversFail()
    {
        var video = await GenerateAsync("1.mp4", "color=s=160x90");
        await GenerateAsync("封面.jpg", "testsrc2=s=1080x1620");
        var analysis = FolderScanner.Analyze(_input.FullName);
        analysis.Groups.Single().ImageFiles.Add(Path.Combine(_input.FullName, "missing.png"));
        var summary = await new VideoMergeService().MergeAsync(analysis, _output.FullName, new Progress<MergeProgress>());
        Assert.Equal(1, summary.SucceededCount);
        Assert.Equal(1, summary.CompressedCovers);
        Assert.True(summary.SavedCoverBytes > 0);
        Assert.Single(summary.Warnings);
        Assert.Empty(summary.Failed);
        Assert.Equal(await File.ReadAllBytesAsync(video), await File.ReadAllBytesAsync(_output.GetFiles("*.mp4").Single().FullName));
        Assert.Single(_output.GetFiles("*.jpg"));
        Assert.Single(_output.GetFiles("ClipJoin_log_*.txt"));
    }

    [Fact]
    public async Task RenamedVideoAndUncompressedCoverStayTogetherAfterAnotherGroupFails()
    {
        var video = await GenerateAsync("1.mp4", "color=s=160x90");
        var image = await GenerateAsync("海报.jpg", "testsrc2=s=1080x1620");
        var bad = _input.CreateSubdirectory("A");
        var good = _input.CreateSubdirectory("B");
        await File.WriteAllTextAsync(Path.Combine(bad.FullName, "1.mp4"), "bad");
        File.Move(video, Path.Combine(good.FullName, "1.mp4"));
        var original = Path.Combine(good.FullName, "海报.jpg");
        File.Move(image, original);
        var existing = Path.Combine(_output.FullName, "B.mp4");
        await File.WriteAllTextAsync(existing, "keep");
        var service = new VideoMergeService();
        var summary = await service.MergeAsync(FolderScanner.Analyze(_input.FullName), _output.FullName,
            new Progress<MergeProgress>(), ConflictResolution.Rename, compressCovers: false);
        Assert.Equal(1, summary.SucceededCount);
        Assert.Equal("A", Assert.Single(summary.Failed).GroupName);
        Assert.Equal(0, summary.CompressedCovers);
        Assert.Equal("keep", await File.ReadAllTextAsync(existing));
        Assert.True(File.Exists(Path.Combine(_output.FullName, "B_2.mp4")));
        Assert.Equal(await File.ReadAllBytesAsync(original),
            await File.ReadAllBytesAsync(Path.Combine(_output.FullName, "B_2_海报.jpg")));
    }

    private async Task<string> GenerateAsync(string name, string filter)
    {
        var path = Path.Combine(_input.FullName, name);
        var errors = new List<string>();
        var quality = name.EndsWith(".webp") ? "-quality 96" : "-q:v 2";
        var args = $"-nostdin -v error -f lavfi -i \"{filter}\" -frames:v 1 -threads 1 {quality} \"{path}\"";
        var code = await MediaProcess.RunAsync(_ffmpeg, args, CancellationToken.None, stderr: errors.Add);
        Assert.True(code == 0, string.Join("\n", errors));
        return path;
    }

    private Task<CoverResult> Export(string path, bool enabled = true) =>
        CoverExporter.ExportAsync(_ffmpeg, path, _output.FullName, "", enabled, CancellationToken.None);

    public void Dispose()
    {
        _input.Delete(true);
        _output.Delete(true);
    }
}

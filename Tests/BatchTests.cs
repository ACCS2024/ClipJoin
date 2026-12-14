namespace ClipJoin.Tests;

public sealed class BatchTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("clipjoin-batch-");
    private string Input => Path.Combine(_temp.FullName, "剧集");
    private string Output => Input + "_out";

    private void Add(string relative, string contents = "data")
    {
        var file = Path.Combine(Input, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, contents);
    }

    [Fact]
    public void NaturallySortsAllGroupsAndOnlyScansOneLevel()
    {
        Add("第10集.mp4");
        Add("第02集.mkv");
        Add("第2集.MP4");
        Add("第1集.mov");
        Add("封面.JPG");
        Add("第11季/EP1.avi");
        Add("第2季/EP1.MPEG");
        Add("第2季/深层/隐藏.ts");
        Add("空文件夹/其他.txt");
        var analysis = FolderScanner.Analyze(Input + Path.DirectorySeparatorChar);
        Assert.Equal(FolderMode.SubDirectory, analysis.Mode);
        Assert.Equal(["剧集", "第2季", "第11季"], analysis.Groups.Select(g => g.Name));
        Assert.Equal(["第1集.mov", "第2集.MP4", "第02集.mkv", "第10集.mp4"],
            analysis.Groups[0].VideoFiles.Select(Path.GetFileName));
        Assert.Single(analysis.Groups[0].ImageFiles);
        Assert.Single(analysis.Groups[1].VideoFiles);
        Assert.Equal(Output, FolderScanner.GetDefaultOutputPath(Input + Path.DirectorySeparatorChar));
    }

    [Fact]
    public void NaturalSortHandlesNumbersBeyondInt64()
    {
        var comparer = NaturalStringComparer.Instance;
        Assert.True(comparer.Compare("EP92233720368547758081", "ep92233720368547758082") < 0);
        Assert.True(comparer.Compare("01", "001") < 0);
        Assert.True(comparer.Compare("EP2", "ep10") < 0);
    }

    [Fact]
    public void ScanCanBeCancelledAndEmptyFolderCannotBeMerged()
    {
        Add("note.txt");
        Assert.Throws<OperationCanceledException>(() => FolderScanner.Analyze(Input, new CancellationToken(true)));
        var analysis = FolderScanner.Analyze(Input);
        Assert.Empty(analysis.Groups);
        Assert.Throws<InvalidOperationException>(() => new MergePlan(analysis, Output));
    }

    [Fact]
    public void RootAndChildWithSameNameKeepSeparateOutputsIncludingReservedSuffixes()
    {
        Add("1.mp4");
        Add("剧集/1.mp4");
        Add("剧集_2/2.mp4");
        var analysis = FolderScanner.Analyze(Input);
        Assert.Equal(["剧集", "剧集_3", "剧集_2"], analysis.Groups.Select(g => g.Name));
        Directory.CreateDirectory(Output);
        File.WriteAllText(Path.Combine(Output, "剧集.mp4"), "previous");
        var plan = new MergePlan(analysis, Output);
        var renamed = plan.Resolve(analysis.Groups[0], ConflictResolution.Rename, default);
        Assert.Equal(Path.Combine(Output, "剧集_4.mp4"), renamed.File);
        Assert.False(renamed.Overwrite);
        Assert.Single(plan.Conflicts);
    }

    [Fact]
    public void ReordersOnlyAnUnchangedSelectionButRefreshesImages()
    {
        Add("1.mp4");
        Add("2.mp4");
        var previous = FolderScanner.Analyze(Input);
        previous.Groups[0].VideoFiles.Reverse();
        Add("poster.jpg");
        var updated = FolderScanner.Analyze(Input).ApplyOrder(previous);
        Assert.NotNull(updated);
        Assert.Equal("2.mp4", Path.GetFileName(updated.Groups[0].VideoFiles[0]));
        Assert.Single(updated.Groups[0].ImageFiles);
        Assert.Empty(previous.Groups[0].ImageFiles);
        Add("3.mp4");
        Assert.Null(FolderScanner.Analyze(Input).ApplyOrder(previous));
        File.Delete(Path.Combine(Input, "2.mp4"));
        Assert.Null(FolderScanner.Analyze(Input).ApplyOrder(previous));
        Directory.Move(Input, Output);
        Assert.Null(FolderScanner.Analyze(Output).ApplyOrder(previous));
    }

    [Fact]
    public void InvalidAndNestedOutputPathsAreRejectedBeforeWriting()
    {
        Add("1.mp4");
        var analysis = FolderScanner.Analyze(Input);
        Assert.Throws<ArgumentException>(() => new MergePlan(analysis, Input));
        Assert.Throws<ArgumentException>(() => new MergePlan(analysis, Path.Combine(Input, "..", "剧集", "输出")));
        Assert.Throws<ArgumentException>(() => new MergePlan(analysis, ""));
        Assert.Throws<IOException>(() => new MergePlan(analysis, Path.Combine(Input, "1.mp4")));
        Assert.False(Directory.Exists(Path.Combine(Input, "输出")));
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(Output, Input);
            Assert.Throws<ArgumentException>(() => new MergePlan(analysis, Path.Combine(Output, "输出")));
        }
    }

    [Fact]
    public async Task AnOverwriteDecisionDoesNotApplyToNewFiles()
    {
        Add("A/1.mp4");
        Add("B/1.mp4");
        Directory.CreateDirectory(Output);
        var first = Path.Combine(Output, "A.mp4");
        var second = Path.Combine(Output, "B.mp4");
        File.WriteAllText(first, "first");
        var plan = new MergePlan(FolderScanner.Analyze(Input), Output);
        File.WriteAllText(second, "new");
        Assert.Single(plan.Conflicts);
        Assert.True(plan.Resolve(plan.Analysis.Groups[0], ConflictResolution.Overwrite, default).Overwrite);
        var summary = await new VideoMergeService().MergeAsync(plan, new Progress<MergeProgress>(), ConflictResolution.Overwrite);
        Assert.Equal(2, summary.Failed.Count);
        Assert.Contains("未确认覆盖", summary.Failed[1].ErrorMessage);
        Assert.Equal("first", File.ReadAllText(first));
        Assert.Equal("new", File.ReadAllText(second));
    }

    [Fact]
    public async Task SkippedIsNotFailedAndDoesNotExportImages()
    {
        Add("1.mp4");
        Add("poster.jpg");
        Directory.CreateDirectory(Output);
        File.WriteAllText(Path.Combine(Output, "剧集.mp4"), "previous");
        var plan = new MergePlan(FolderScanner.Analyze(Input), Output);
        var summary = await new VideoMergeService().MergeAsync(plan, new Progress<MergeProgress>(), ConflictResolution.Skip);
        Assert.Equal(1, summary.SkippedCount);
        Assert.False(summary.HasFailures);
        Assert.False(summary.IsFullSuccess);
        Assert.Empty(Directory.GetFiles(Output, "*.jpg"));
        Assert.Single(Directory.GetFiles(Output, "ClipJoin_log_*.txt"));
    }

    public void Dispose() => _temp.Delete(recursive: true);
}

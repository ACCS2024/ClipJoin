namespace ClipJoin.Tests;

public sealed class MergeSchedulingTests
{
    [Fact]
    public async Task DurationLimitCountsWallTimeOnceAndSupportsLongBatches()
    {
        Assert.Equal(TimeSpan.FromHours(18), MergeDeadline.ForDuration(TimeSpan.FromHours(15)));
        Assert.Equal(TimeSpan.FromSeconds(30), MergeDeadline.ForDuration(TimeSpan.FromSeconds(1)));
        Assert.Equal(TimeSpan.FromHours(20), MergeDeadline.ForDuration(TimeSpan.FromHours(15), 1));

        var clock = new ManualClock();
        await using var limit = new MergeDeadline(TimeSpan.FromDays(60), default, clock);
        clock.Advance(TimeSpan.FromDays(50));
        Assert.False(limit.Token.IsCancellationRequested);
        clock.Advance(TimeSpan.FromDays(10));
        Assert.True(limit.Token.IsCancellationRequested);
    }

    [Fact]
    public void TranscodeUsesCombinedThroughputOnlyAfterWarmup()
    {
        var estimate = new TranscodeEstimate(120);
        estimate.Observe(0.2, TimeSpan.FromSeconds(67));
        estimate.Observe(0.5, TimeSpan.FromSeconds(68));
        Assert.Equal(TimeSpan.Zero, estimate.Total);
        estimate.Observe(20.2, TimeSpan.FromSeconds(77));
        Assert.Equal(TimeSpan.FromSeconds(126.9).TotalSeconds, estimate.Total.TotalSeconds, 4);
    }

    [Fact]
    public async Task OneSlowEpisodeDoesNotPredictEveryEpisodeNeedsEncoding()
    {
        var video = new VideoPlan(new VideoFormat("hevc", 1882, 1080, "yuv420p"), 1);
        var media = new PreparedMedia([], [], video, AudioPlan.Create([]), 9000, 90);
        var first = new MergeJob(0, new MergeGroup { Name = "A" }, "A", false, media);
        var second = new MergeJob(1, new MergeGroup { Name = "B" }, "B", false, media);
        var seen = new List<MergeProgress>();
        var clock = new ManualClock();
        await using var limit = new MergeDeadline(TimeSpan.FromHours(6), default, clock);
        var meter = new BatchProgress(new Collector(seen.Add), 2, clock);
        meter.Begin([first, second], limit, 1);
        var encode = TimeSpan.FromSeconds(180);
        meter.Update(first, "首集转码完成", 0.6, encode, encode);
        Assert.Equal(TimeSpan.Zero, seen[^1].EstimatedRemaining);
        Assert.Equal(TimeSpan.Zero, seen[^1].ActiveGroups[0].EstimatedRemaining);
        meter.Finish(first, "完成", error: false, elapsed: TimeSpan.FromSeconds(210));
        meter.Update(second, "首集转码完成", 0.6, encode, encode);
        Assert.Equal(TimeSpan.FromSeconds(30), seen[^1].EstimatedRemaining);
    }

    [Fact]
    public async Task FallbackShowsCurrentAttemptWithOneDeadlineAndNoDoubleCounting()
    {
        var video = new VideoPlan(new VideoFormat("hevc", 1080, 1920, "yuv420p"), 0, KeepsSourceSizes: true);
        var media = new PreparedMedia([], [], video, AudioPlan.Create([]), 100, 0);
        var job = new MergeJob(0, new MergeGroup { Name = "A" }, "A", false, media);
        var seen = new List<MergeProgress>();
        var clock = new ManualClock();
        await using var deadline = new MergeDeadline(job.Limit, default, clock);
        var meter = new BatchProgress(new Collector(seen.Add), 1, clock);
        meter.Begin([job], deadline, 1);
        clock.Advance(TimeSpan.FromSeconds(60));
        meter.Update(job, "校验", 93, deadline.Elapsed, default);
        Assert.True(seen[^1].ActiveGroups[0].KeepsSourceSizes);
        var strict = job with
        {
            RetryStarted = deadline.Elapsed,
            Media = media with { Video = new VideoPlan(video.Target, 2), TranscodeDuration = 50 }
        };
        clock.Advance(TimeSpan.FromSeconds(15));
        meter.Update(strict, "处理分集", 12, deadline.Elapsed, TimeSpan.FromSeconds(30));
        var view = Assert.Single(seen[^1].ActiveGroups);
        Assert.StartsWith("重试", view.CurrentTask);
        Assert.Equal(12, view.Percent);
        Assert.Equal(93, seen[^1].TotalPercent);
        Assert.False(view.KeepsSourceSizes);
        Assert.Equal(2, view.VideoTranscodeCount);
        Assert.Equal(TimeSpan.FromSeconds(75), view.Elapsed);
        Assert.Equal(TimeSpan.FromSeconds(120), view.TimeLimit);
        meter.Finish(strict, "完成", error: false, elapsed: deadline.Elapsed);
        Assert.Equal(100, seen[^1].TotalPercent);
    }

    [Fact]
    public async Task ConcurrentProgressKeepsQueueOrderAndDoesNotGoBackOnRetry()
    {
        static MergeJob Job(int index, double duration)
        {
            var video = new VideoPlan(new VideoFormat("hevc", 1882, 1080, "yuv420p"), 78);
            var prepared = new PreparedMedia([], [], video, AudioPlan.Create([]), duration, duration * 0.6);
            return new MergeJob(index, new MergeGroup { Name = $"片{index}" }, "", false, prepared);
        }

        var first = Job(0, 9000);
        var second = Job(1, 45000);
        var seen = new List<MergeProgress>();
        var clock = new ManualClock();
        await using var limit = new MergeDeadline(TimeSpan.FromHours(18), default, clock);
        var meter = new BatchProgress(new Collector(seen.Add), 2, clock);
        meter.Begin([first, second], limit, 2);
        meter.Update(second, "开始", 0, default, default);
        meter.Update(first, "开始", 0, default, default);
        clock.Advance(TimeSpan.FromSeconds(67));
        meter.Update(first, "首段", 0.46, limit.Elapsed, default);
        Assert.Equal(TimeSpan.Zero, seen[^1].EstimatedRemaining);
        Assert.Equal(TimeSpan.FromHours(18), seen[^1].BatchTimeLimit);
        Assert.Equal(TimeSpan.FromHours(15), seen[^1].BatchDuration);
        Assert.Equal([1, 2], seen[^1].ActiveGroups.Select(g => g.Index));
        Assert.Equal(TimeSpan.FromMinutes(90), seen[^1].ActiveGroups[0].TranscodeDuration);
        meter.Update(first, "检查", 90, limit.Elapsed, limit.Elapsed, "正在校验");
        meter.Update(first, "重试", 0, limit.Elapsed, limit.Elapsed, "重试音频");
        Assert.Equal(90, seen[^1].ActiveGroups[0].Percent);
        Assert.Equal(15, seen[^1].TotalPercent);
        meter.Finish(second, "完成", error: false);
        meter.Finish(first, "完成", error: false);
        Assert.Equal(100, seen[^1].TotalPercent);
        Assert.Equal(2, seen[^1].CompletedFolders);
        Assert.True(seen.Select(p => p.TotalPercent).SequenceEqual(seen.Select(p => p.TotalPercent).Order()));
    }

    [Theory]
    [InlineData(37, false)]
    [InlineData(73, true)]
    public async Task DeadlinesKeepPreviousFileAndDistinguishUnstartedTasks(int seconds, bool batchExpired)
    {
        var dir = Directory.CreateTempSubdirectory("clipjoin-quota-");
        try
        {
            var input = dir.CreateSubdirectory("input");
            var first = Path.Combine(input.CreateSubdirectory("A").FullName, "1.mp4");
            var second = Path.Combine(input.CreateSubdirectory("B").FullName, "1.mp4");
            var output = dir.CreateSubdirectory("output").FullName;
            var previous = Path.Combine(output, "A.mp4");
            await File.WriteAllTextAsync(previous, "previous");
            await MakeVideoAsync(first);
            File.Copy(first, second);

            var clock = new ManualClock();
            var service = new VideoMergeService { Clock = clock };
            var progress = new Collector(p =>
            {
                if (p.IsPreflight) clock.Advance(TimeSpan.FromHours(1));
                if (p.ActiveGroups.FirstOrDefault()?.Index == 1)
                    clock.Advance(TimeSpan.FromSeconds(seconds));
            });
            var summary = await service.MergeAsync(FolderScanner.Analyze(input.FullName), output, progress,
                ConflictResolution.Overwrite, maxConcurrentGroups: 1);

            Assert.Equal(1, summary.TimedOutCount);
            Assert.Equal(batchExpired ? 1 : 0, summary.NotStartedCount);
            Assert.Equal(batchExpired ? 0 : 1, summary.SucceededCount);
            Assert.Equal(batchExpired, summary.Failed[0].ErrorMessage.Contains("整批超时"));
            Assert.Equal("previous", await File.ReadAllTextAsync(previous));
            Assert.Equal(!batchExpired, File.Exists(Path.Combine(output, "B.mp4")));
            Assert.Empty(Directory.GetFiles(output, "*.part"));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ParallelJobsExcludeSkippedInputsAndRespectUserCancellation(bool cancel)
    {
        var dir = Directory.CreateTempSubdirectory("clipjoin-parallel-");
        try
        {
            var input = dir.CreateSubdirectory("input");
            var first = Path.Combine(input.CreateSubdirectory("A").FullName, "1.mp4");
            await MakeVideoAsync(first);
            await File.WriteAllTextAsync(Path.Combine(input.CreateSubdirectory("B").FullName, "1.mp4"), "unreadable");
            File.Copy(first, Path.Combine(input.CreateSubdirectory("C").FullName, "1.mp4"));
            var output = dir.CreateSubdirectory("output").FullName;
            var existing = Path.Combine(output, "B.mp4");
            await File.WriteAllTextAsync(existing, "keep");

            var seen = new List<MergeProgress>();
            using var stop = new CancellationTokenSource();
            var progress = new Collector(p =>
            {
                seen.Add(p);
                if (cancel && p.ActiveGroups.Count > 0) stop.Cancel();
            });
            var run = new VideoMergeService().MergeAsync(FolderScanner.Analyze(input.FullName), output,
                progress, ConflictResolution.Skip, stop.Token, maxConcurrentGroups: 2);
            if (cancel)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
                Assert.Single(Directory.GetFiles(output, "*.mp4"));
            }
            else
            {
                var summary = await run;
                Assert.Equal(1, summary.SkippedCount);
                Assert.Equal(2, summary.SucceededCount);
                Assert.Empty(summary.Failed);
                Assert.True(seen[^1].IsComplete);
                Assert.Equal(100, seen[^1].TotalPercent);
                Assert.Equal(3, seen[^1].CompletedFolders);
                Assert.Equal(3, Directory.GetFiles(output, "*.mp4").Length);
            }
            Assert.Equal(2, seen.Last(p => p.IsPreflight).PreflightProcessed);
            Assert.Equal(TimeSpan.FromSeconds(72), seen.First(p => p.ActiveGroups.Count > 0).BatchTimeLimit);
            Assert.All(seen, p => Assert.InRange(p.ActiveGroups.Count, 0, 2));
            Assert.Equal("keep", await File.ReadAllTextAsync(existing));
            Assert.Empty(Directory.GetFiles(output, "*.part"));
        }
        finally { dir.Delete(true); }
    }

    private static async Task MakeVideoAsync(string path)
    {
        var args = $"-nostdin -v error -f lavfi -i color=s=160x120:r=1 -t 30 -c:v libx264 -threads 1 \"{path}\"";
        Assert.Equal(0, await MediaProcess.RunAsync(FFmpegHelper.FindFFmpeg()!, args, default));
    }

    private sealed class Collector(Action<MergeProgress> action) : IProgress<MergeProgress>
    {
        public void Report(MergeProgress value) => action(value);
    }

    private sealed class ManualClock : TimeProvider
    {
        private readonly List<Alarm> _alarms = [];
        private long _now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _now;
        public void Advance(TimeSpan delta)
        {
            _now += delta.Ticks;
            foreach (var alarm in _alarms.ToArray()) alarm.Tick();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var alarm = new Alarm(this, () => callback(state));
            alarm.Change(dueTime, period);
            _alarms.Add(alarm);
            return alarm;
        }

        private sealed class Alarm(ManualClock clock, Action notify) : ITimer
        {
            private long _due;
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                _due = dueTime < TimeSpan.Zero ? long.MaxValue : clock._now + dueTime.Ticks;
                return true;
            }
            public void Tick() { if (clock._now >= _due) notify(); }
            public void Dispose() => clock._alarms.Remove(this);
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}

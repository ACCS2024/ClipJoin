namespace ClipJoin.Services;

internal sealed record MergeJob(int Index, MergeGroup Group, string File, bool Overwrite, PreparedMedia Media)
{
    public TimeSpan? RetryStarted { get; init; }
    public TimeSpan Duration { get; } = TimeSpan.FromSeconds(Media.Duration);
    public TimeSpan Limit => MergeDeadline.ForDuration(Duration, Duration == TimeSpan.Zero ? 1 : 0);
    public double Weight => Media.Duration > 0 ? Media.Duration : Group.VideoFiles.Count * 60d;
    public (VideoFormat? Video, bool Audio) CostClass =>
        (Media.TranscodeCount > 0 ? Media.Video.Target : null, Media.Audio.AdjustedCount > 0);
}

/// <summary>Serializes worker updates and publishes complete, ordered snapshots to the UI.</summary>
internal sealed class BatchProgress(IProgress<MergeProgress> sink, int groups, TimeProvider clock)
{
    private readonly long _started = clock.GetTimestamp();
    private readonly object _gate = new();
    private readonly SortedDictionary<int, (ActiveMerge View, double Credit)> _active = [];
    private readonly Dictionary<(VideoFormat? Video, bool Audio), Sample> _samples = [];
    private IReadOnlyList<MergeJob> _jobs = [];
    private MergeDeadline? _batch;
    private TimeSpan _lastReport, _duration;
    private int _processed, _completed, _next, _workers;
    private double _totalWeight, _progress;
    public int TotalFiles { get; set; }
    public TimeSpan Elapsed => clock.GetElapsedTime(_started);

    public void Preflight(string task, int files = 0, string? message = null, bool error = false, bool done = false)
    {
        lock (_gate)
        {
            _processed += files;
            if (done) _completed++;
            if (files > 0 && message == null && Throttled()) return;
            sink.Report(new MergeProgress
            {
                IsPreflight = true, StatusMessage = "正在预检", CurrentTask = task,
                PreflightProcessed = _processed, TotalFiles = TotalFiles, Elapsed = Elapsed,
                TotalFolders = groups, CompletedFolders = _completed, LogMessage = message, IsGroupError = error
            });
        }
    }

    public void Begin(IReadOnlyList<MergeJob> jobs, MergeDeadline batch, int workers)
    {
        _jobs = jobs;
        _batch = batch;
        _workers = workers;
        _totalWeight = jobs.Sum(j => j.Weight);
        if (jobs.All(j => j.Duration > TimeSpan.Zero))
            _duration = TimeSpan.FromSeconds(_totalWeight);
    }

    public void Update(MergeJob job, string task, double percent, TimeSpan elapsed, TimeSpan transcode,
        string? message = null)
    {
        lock (_gate)
        {
            var started = _active.TryGetValue(job.Index, out var old);
            // Show actual retry progress while crediting each portion only once to the batch.
            var credit = Math.Clamp(percent, old.Credit, 99);
            var value = job.RetryStarted.HasValue ? Math.Clamp(percent, 0, 99) : credit;
            _progress += job.Weight * (credit - old.Credit);
            if (!started) _next++;
            var remaining = TimeSpan.Zero;
            var attempt = elapsed - job.RetryStarted.GetValueOrDefault();
            if (percent >= value && attempt.TotalSeconds >= 10)
            {
                if (job.Media.TranscodeCount == 0 && value >= 5)
                    remaining = TranscodeEstimate.Estimate(attempt.TotalSeconds * (100 - value) / value);
                else if (transcode > TimeSpan.Zero)
                    remaining = TranscodeEstimate.Estimate(Predict(job, transcode) - attempt.TotalSeconds);
            }
            if (job.RetryStarted.HasValue) task = "重试 · " + task;
            var view = new ActiveMerge(job.Index + 1, job.Group.Name, task, value,
                job.Duration, TimeSpan.FromSeconds(job.Media.TranscodeDuration), elapsed, transcode, remaining, job.Limit,
                job.Media.TranscodeCount, job.Media.Audio.AdjustedCount, job.Media.Video.KeepsSourceSizes);
            _active[job.Index] = (view, credit);
            if (started && message == null && Throttled()) return;
            Publish(task, message);
        }
    }

    public void Finish(MergeJob job, string message, bool error, TimeSpan elapsed = default)
    {
        lock (_gate)
        {
            _completed++;
            if (_active.Remove(job.Index, out var entry) && !error)
            {
                var task = entry.View;
                _progress += job.Weight * (100 - entry.Credit);
                if (!job.RetryStarted.HasValue && job.Duration > TimeSpan.Zero && elapsed > TimeSpan.Zero &&
                    (job.Media.TranscodeCount == 0 || task.EstimatedTranscode > TimeSpan.Zero))
                {
                    if (!_samples.TryGetValue(job.CostClass, out var sample))
                        _samples[job.CostClass] = sample = new Sample();
                    sample.Duration += job.Media.Duration;
                    sample.Encoded += job.Media.TranscodeDuration;
                    sample.EncodingTime += task.EstimatedTranscode.TotalSeconds;
                    sample.OtherTime += Math.Max(0, (elapsed - task.EstimatedTranscode).TotalSeconds);
                }
            }
            Publish(error ? "任务失败" : "合并完成", message, error);
        }
    }

    public void Complete(string counts, string message) => Publish(counts, message, complete: true);

    private bool Throttled()
    {
        var now = Elapsed;
        if ((now - _lastReport).TotalMilliseconds < 200) return true;
        _lastReport = now;
        return false;
    }

    private void Publish(string task, string? message, bool error = false, bool complete = false)
    {
        var active = _active.Values.Select(entry => entry.View).ToArray();
        var focus = active.FirstOrDefault();
        var percent = _totalWeight > 0 ? Math.Clamp(_progress / _totalWeight, 0, 100) : 0;
        sink.Report(new MergeProgress
        {
            StatusMessage = complete ? "批处理结束" : focus == null ? "批量合并" : $"{focus.Index}/{groups}  {focus.Name}",
            CurrentTask = focus?.CurrentTask ?? task, CompletedFolders = _completed, TotalFolders = groups,
            FolderPercent = focus?.Percent ?? 0, TotalPercent = percent, Elapsed = Elapsed,
            EstimatedRemaining = EstimateBatch(active), ActiveGroups = active,
            BatchDuration = _duration, BatchTimeLimit = _batch?.Limit ?? TimeSpan.Zero,
            BatchElapsed = _batch?.Elapsed ?? TimeSpan.Zero, IsComplete = complete,
            LogMessage = message, IsGroupError = error
        });
    }

    private sealed class Sample
    {
        public double Duration, Encoded, EncodingTime, OtherTime;
    }

    // One slow encode can represent only a few percent of the input. Estimate the rest
    // from matching finished groups, never by projecting the segment phase percentage.
    private double Predict(MergeJob job, TimeSpan transcode = default)
    {
        if (!_samples.TryGetValue(job.CostClass, out var sample) || job.Media.Duration <= 0)
            return 0;
        var seconds = job.Media.Duration * sample.OtherTime / sample.Duration;
        if (job.Media.TranscodeCount == 0) return seconds;
        if (job.Media.TranscodeDuration <= 0 || sample.Encoded <= 0) return 0;
        return seconds + (transcode > TimeSpan.Zero ? transcode.TotalSeconds :
            job.Media.TranscodeDuration * sample.EncodingTime / sample.Encoded);
    }

    // Simulate each pending job on the next free slot only after its type has a sample.
    private TimeSpan EstimateBatch(ActiveMerge[] active)
    {
        if (active.Length == 0 || active.Any(a => a.EstimatedRemaining <= TimeSpan.Zero))
            return TimeSpan.Zero;
        var slots = new double[_workers];
        for (var i = 0; i < active.Length; i++)
            slots[i] = active[i].EstimatedRemaining.TotalSeconds;
        for (var i = _next; i < _jobs.Count; i++)
        {
            var seconds = Predict(_jobs[i]);
            if (seconds <= 0) return TimeSpan.Zero;
            slots[Array.IndexOf(slots, slots.Min())] += seconds;
        }
        return TranscodeEstimate.Estimate(slots.Max());
    }
}

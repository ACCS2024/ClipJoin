namespace ClipJoin.Services;

/// <summary>One probe per input, shared by the budget, progress display and actual merge.</summary>
internal sealed record PreparedMedia(MediaInfo[] Infos, SourceStamp[] Sources, VideoPlan Video, AudioPlan Audio,
    double Duration, double TranscodeDuration)
{
    public int TranscodeCount => Video.TranscodeCount;

    public static PreparedMedia Create(MediaInfo[] infos, SourceStamp[] sources, bool keepSourceSizes)
    {
        var video = VideoPlan.Create(infos, keepSourceSizes);
        var audio = AudioPlan.Create(infos.Select(i => i.Audio).ToList());
        var duration = infos.All(i => i.Duration > 0) ? infos.Sum(i => i.Duration) : 0;
        var transcode = infos.Where(video.NeedsEncoding).ToList();
        return new PreparedMedia(infos, sources, video, audio, duration,
            transcode.All(i => i.Duration > 0) ? transcode.Sum(i => i.Duration) : 0);
    }

    public bool CanJoinDirectly(IReadOnlyList<string> files)
    {
        var first = Infos[0];
        return files.Count > 1 && Duration > 0 && TranscodeCount == 0 && !Video.KeepsSourceSizes &&
               Audio.AdjustedCount == 0 &&
               first.VideoCodec is "h264" or "hevc" && first.PixelFormat != null &&
               first.Audio is null or { IsAacLc: true } && first.CopyConfiguration != null &&
               files.All(f => f.IndexOfAny(['\r', '\n']) < 0 &&
                              Path.GetExtension(f).Equals(".mp4", StringComparison.OrdinalIgnoreCase)) &&
               Infos.All(i => i.FormatName?.Split(',').Contains("mp4") == true &&
                              i.CopyConfiguration == first.CopyConfiguration && i.VideoFrames > 0 &&
                              i.VideoDuration > 0 && Math.Abs(i.VideoDuration.Value - i.Duration) <= 0.1 &&
                              (i.Audio == null || (i.AudioDuration > 0 &&
                                  Math.Abs(i.AudioDuration.Value - i.Duration) <= 0.1)));
    }
}

internal readonly record struct SourceStamp(long Length, DateTime LastWrite)
{
    public static SourceStamp Read(string path)
    {
        var file = new FileInfo(path);
        return new SourceStamp(file.Length, file.LastWriteTimeUtc);
    }
}

/// <summary>All groups in a batch share the same CPU allowance, including final decode passes.</summary>
internal sealed class MergeResources : IDisposable
{
    public int Parallelism { get; }
    public int EncoderThreads { get; }
    public SemaphoreSlim Slots { get; }

    public MergeResources(int? processors = null)
    {
        int cpu = processors ?? Environment.ProcessorCount;
        Parallelism = Math.Clamp(cpu / 2, 1, 4);
        // Leave room for decoding, scaling and AAC alongside the encoder's own worker pool.
        EncoderThreads = Math.Clamp(cpu / (2 * Parallelism), 2, 6);
        Slots = new SemaphoreSlim(Parallelism, Parallelism);
    }

    public void Dispose() => Slots.Dispose();
}

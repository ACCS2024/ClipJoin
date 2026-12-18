namespace ClipJoin.Services;

internal readonly record struct VideoFormat(string? Codec, int Width, int Height, string? PixelFormat)
{
    public static VideoFormat From(MediaInfo info) =>
        new(info.VideoCodec, info.Width, info.Height, info.PixelFormat);

    public bool CanEncode => Codec is "h264" or "hevc" &&
        PixelFormat is "yuv420p" or "yuv420p10le" && Width % 2 == 0 && Height % 2 == 0;

    public override string ToString() => $"{Codec} {Width}×{Height} {PixelFormat}";
}

/// <summary>Keep matching video packets and adapt only the episodes that differ.</summary>
internal sealed record VideoPlan(VideoFormat Target, int TranscodeCount, bool KeepsSourceSizes = false)
{
    public VideoFormat OutputFor(MediaInfo info) => KeepsSourceSizes
        ? Target with { Width = info.Width, Height = info.Height }
        : Target;

    public bool NeedsEncoding(MediaInfo info) =>
        TranscodeCount > 0 && (info.HasDiscardedVideo || VideoFormat.From(info) != OutputFor(info));

    public static VideoPlan Create(IReadOnlyList<MediaInfo> infos, bool keepSourceSizes = false)
    {
        var formats = infos.GroupBy(VideoFormat.From).ToList();
        if (formats.Count == 1 && (infos.Count == 1 || !infos.Any(i => i.HasDiscardedVideo)))
            return new VideoPlan(formats[0].Key, 0);

        // MaxBy keeps the first format in playback order when counts are tied.
        var best = formats.Where(group => group.Key.CanEncode).MaxBy(group => group.Count());
        if (best == null)
            throw new InvalidOperationException("视频参数不一致，无法自动统一。需要至少一集为偶数宽高的 " +
                "H.264 或 HEVC 视频（yuv420p 或 yuv420p10le）。");

        // Choose one codec across sizes only when doing so actually saves encoding.
        // A large group of H.264 episodes may be split across several smaller size groups.
        var first = formats[0].Key;
        if (keepSourceSizes && formats.Count > 1 &&
            formats.All(f => f.Key.CanEncode && f.Key.PixelFormat == first.PixelFormat &&
                             Math.Sign(f.Key.Width - f.Key.Height) == Math.Sign(first.Width - first.Height)) &&
            infos.All(i => i.StartsWithKeyframe && !i.HasDiscardedVideo && i.VideoFrames > 0 && i.Duration > 0))
        {
            var copy = infos.GroupBy(i => i.VideoCodec).MaxBy(g => g.Sum(i => i.Duration))!;
            if (copy.Select(VideoFormat.From).Distinct().Skip(1).Any() &&
                copy.Sum(i => i.Duration) > best.Sum(i => i.Duration))
            {
                // The MP4 header describes the first episode. Other sizes travel in-band via TS.
                return new VideoPlan(first with { Codec = copy.Key }, infos.Count - copy.Count(), KeepsSourceSizes: true);
            }
        }

        return new VideoPlan(best.Key, infos.Count - best.Count(i => !i.HasDiscardedVideo));
    }
}

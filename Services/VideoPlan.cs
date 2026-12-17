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
internal sealed record VideoPlan(VideoFormat Target, int TranscodeCount)
{
    public bool NeedsEncoding(MediaInfo info) =>
        TranscodeCount > 0 && (info.HasDiscardedVideo || VideoFormat.From(info) != Target);

    public static VideoPlan Create(IReadOnlyList<MediaInfo> infos)
    {
        var formats = infos.GroupBy(VideoFormat.From).ToList();
        if (formats.Count == 1 && (infos.Count == 1 || !infos.Any(i => i.HasDiscardedVideo)))
            return new VideoPlan(formats[0].Key, 0);

        // MaxBy keeps the first format in playback order when counts are tied.
        var best = formats.Where(group => group.Key.CanEncode).MaxBy(group => group.Count());
        if (best == null)
            throw new InvalidOperationException("视频参数不一致，无法自动统一。需要至少一集为偶数宽高的 " +
                "H.264 或 HEVC 视频（yuv420p 或 yuv420p10le）。");

        return new VideoPlan(best.Key, infos.Count - best.Count(i => !i.HasDiscardedVideo));
    }
}

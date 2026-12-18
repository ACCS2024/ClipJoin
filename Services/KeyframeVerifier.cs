namespace ClipJoin.Services;

/// <summary>Check the decoded size changes in playback order. The MP4 header only describes the first size.</summary>
internal static class KeyframeVerifier
{
    public static async Task VerifyAsync(string file, IReadOnlyList<VideoFormat> expected, Action<double> report,
        CancellationToken token)
    {
        var ffprobe = FFmpegHelper.FindFFprobe() ?? throw new InvalidOperationException("未找到 FFprobe。");
        var args = "-v error -threads 2 -skip_frame nokey -select_streams V:0 " +
                   $"-show_entries frame=width,height,pix_fmt -of compact=p=0 \"{file}\"";
        var index = 0;
        string? error = null;

        // Each episode starts on a keyframe. Additional keyframes are allowed inside
        // a run, but cannot compensate for missing ones after a size change.
        void ReadFrame(string line)
        {
            if (!line.Contains("width=", StringComparison.Ordinal)) return;
            int width = 0, height = 0;
            string? pixelFormat = null;
            foreach (var field in line.Split('|'))
            {
                if (field.StartsWith("width=", StringComparison.Ordinal)) int.TryParse(field.AsSpan(6), out width);
                if (field.StartsWith("height=", StringComparison.Ordinal)) int.TryParse(field.AsSpan(7), out height);
                if (field.StartsWith("pix_fmt=", StringComparison.Ordinal)) pixelFormat = field[8..];
            }
            var actual = new VideoFormat(expected[0].Codec, width, height, pixelFormat);
            if (index < expected.Count && actual == expected[index])
                report((double)++index / expected.Count);
            else if (index == 0 || actual != expected[index - 1])
                throw new InvalidOperationException($"成片关键帧的分辨率切换顺序与分集不符，检测到 {actual}。");
        }

        var code = await MediaProcess.RunAsync(ffprobe, args, token, stdout: ReadFrame, stderr: line =>
        {
            if (!string.IsNullOrWhiteSpace(line)) error ??= line;
        });
        if (code != 0 || error != null || index != expected.Count)
            throw new InvalidOperationException($"成片关键帧校验失败，已匹配 {index}/{expected.Count} 集。{error}");
    }
}

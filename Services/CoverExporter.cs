using System.ComponentModel;

namespace ClipJoin.Services;

internal sealed record CoverResult(string Path, long OriginalBytes, long OutputBytes, string? Warning)
{
    public long SavedBytes => OriginalBytes - OutputBytes;
}

/// <summary>Build one publishable cover next to the video. Never modify the source or replace another cover.</summary>
internal static class CoverExporter
{
    private static readonly object PublishGate = new();
    internal const int LongSide = 810;
    internal const int ShortSide = 540;
    private const int TargetBytes = 150 * 1024;

    public static async Task<CoverResult> ExportAsync(string ffmpeg, string source, string outputDirectory,
        string prefix, bool compress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var originalBytes = new FileInfo(source).Length;
        var temp = Path.Combine(outputDirectory, $".cover-{Guid.NewGuid():N}.part");
        var extension = Path.GetExtension(source);
        string? warning = null;
        try
        {
            string? encodedExtension = null;
            if (compress && !extension.Equals(".gif", StringComparison.OrdinalIgnoreCase))
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(45));
                try
                {
                    encodedExtension = await TryCompressAsync(ffmpeg, source, temp, originalBytes, timeout.Token);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    warning = "压缩超时，已保留原图。";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception or InvalidDataException)
                {
                    warning = $"压缩失败，已保留原图。{ex.Message}";
                }
            }

            token.ThrowIfCancellationRequested();
            if (encodedExtension == null)
            {
                await using var input = File.OpenRead(source);
                await using var copy = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
                await input.CopyToAsync(copy, token);
            }

            var bytes = new FileInfo(temp).Length;
            var stem = prefix + Path.GetFileNameWithoutExtension(source);
            var ext = encodedExtension ?? extension;
            // Only serialize name allocation and the final rename, never compression or copying.
            lock (PublishGate)
            {
                for (var i = 0; ; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var dest = Path.Combine(outputDirectory, i == 0 ? stem + ext : $"{stem}_{i}{ext}");
                    if (Path.Exists(dest)) continue;
                    try
                    {
                        File.Move(temp, dest);
                        return new CoverResult(dest, originalBytes, bytes, warning);
                    }
                    catch (IOException) when (Path.Exists(dest) && File.Exists(temp)) { }
                }
            }
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task<string?> TryCompressAsync(string ffmpeg, string source, string temp, long originalBytes,
        CancellationToken token)
    {
        if (IsAnimatedWebP(source)) return null;
        var info = await FFmpegHelper.ProbeMediaAsync(source, token);
        if (info?.VideoCodec == null || info.Width < 1 || info.Height < 1)
            throw new InvalidDataException("无法读取封面尺寸。");
        if (Fits(info) && originalBytes <= TargetBytes) return null;
        if (info.VideoCodec is not ("mjpeg" or "webp" or "png" or "bmp"))
            return null; // Includes animated PNGs. Never flatten an animation to its first frame.

        var extension = Path.GetExtension(source);
        var (codec, outputExtension, encoder) = info.VideoCodec switch
        {
            "webp" => ("webp", ".webp", "-c:v libwebp -quality 82"),
            // Indexed images may carry a transparent palette. Preserve it as RGBA.
            "png" or "bmp" when info.PixelFormat is not ("rgb24" or "bgr24" or "rgb48be" or "gray") =>
                ("png", ".png", "-c:v png -pix_fmt rgba -compression_level 9"),
            _ => ("mjpeg", extension.ToLowerInvariant() is ".jpg" or ".jpeg" ? extension : ".jpg",
                "-c:v mjpeg -pix_fmt yuvj420p -q:v 5")
        };

        // FFmpeg applies EXIF rotation before the scale filter, so evaluate dimensions there.
        var filter = $"scale=w='min(iw,if(gt(iw,ih),{LongSide},{ShortSide}))':" +
                     $"h='min(ih,if(gt(iw,ih),{ShortSide},{LongSide}))':" +
                     "force_original_aspect_ratio=decrease:flags=lanczos,setsar=1";

        async Task Encode(string options)
        {
            string? error = null;
            var args = $"-nostdin -hide_banner -v error -xerror -threads 1 -max_pixels 50000000 -i \"{source}\" " +
                       $"-map 0:v:0 -frames:v 1 -map_metadata -1 -vf \"{filter}\" {options} " +
                       $"-threads 1 -f image2 -update 1 -y \"{temp}\"";
            var code = await MediaProcess.RunAsync(ffmpeg, args, token, stderr: line => error ??= line);
            if (code != 0 || !File.Exists(temp) || new FileInfo(temp).Length == 0)
                throw new InvalidDataException(error ?? $"FFmpeg 未生成有效图片（退出代码 {code}）。");
        }

        await Encode(encoder);
        if (codec == "mjpeg" && new FileInfo(temp).Length > TargetBytes)
            await Encode("-c:v mjpeg -pix_fmt yuvj420p -q:v 8");
        if (new FileInfo(temp).Length >= originalBytes) return null;

        var result = await FFmpegHelper.ProbeMediaAsync(temp, token);
        if (result == null || result.VideoCodec != codec || !Fits(result))
            throw new InvalidDataException("压缩结果未通过格式或尺寸检查。");
        return outputExtension;
    }

    private static bool Fits(MediaInfo image) => image.Width > 0 && image.Height > 0 &&
        Math.Max(image.Width, image.Height) <= LongSide && Math.Min(image.Width, image.Height) <= ShortSide;

    private static bool IsAnimatedWebP(string path)
    {
        // Older FFmpeg builds can expose only the first frame of an animated WebP.
        Span<byte> header = stackalloc byte[21];
        using var stream = File.OpenRead(path);
        return stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) == header.Length &&
               header[8..16].SequenceEqual("WEBPVP8X"u8) && (header[20] & 2) != 0;
    }
}

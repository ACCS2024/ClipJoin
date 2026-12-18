using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ClipJoin.Services;

/// <summary>
/// Handles FFmpeg detection, automatic download, and installation.
/// </summary>
public static class FFmpegHelper
{
    private static readonly string AppDataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ClipJoin");

    private static readonly string FFmpegDir = Path.Combine(AppDataDir, "ffmpeg");

    public static string FFmpegExePath => Path.Combine(FFmpegDir, "ffmpeg.exe");
    public static string FFprobeExePath => Path.Combine(FFmpegDir, "ffprobe.exe");

    // Official build recommended by https://ffmpeg.org/download.html#build-windows (BtbN)
    private const string DownloadUrl =
        "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip";

    // Official build recommended by https://ffmpeg.org/download.html#build-windows (gyan.dev)
    // FFmpeg 4.4 – compatible with Windows < 10 build 14393 (no SetThreadDescription call)
    private const string LegacyDownloadUrl =
        "https://www.gyan.dev/ffmpeg/builds/packages/ffmpeg-4.4.1-essentials_build.zip";

    /// <summary>
    /// Returns true when the current OS is too old to support SetThreadDescription
    /// (requires Windows 10 build 14393 / Server 2016 with update).
    /// Modern FFmpeg builds call this API on startup and crash on older systems.
    /// </summary>
    public static bool NeedsLegacyBuild()
    {
        if (!OperatingSystem.IsWindows()) return false;
        var ver = Environment.OSVersion.Version;
        // Major < 10  →  Win 7 / 8 / 8.1 / Server 2012
        // Major == 10, Build < 14393  →  Win 10 TH1/TH2 (rare), Server 2016 RTM without update
        return ver.Major < 10 || (ver.Major == 10 && ver.Build < 14393);
    }

    public static string? FindFFmpeg() => FindTool(FFmpegExePath, "ffmpeg");
    public static string? FindFFprobe() => FindTool(FFprobeExePath, "ffprobe");
    public static bool IsAvailable() => FindFFmpeg() != null && FindFFprobe() != null;

    // Resolving PATH by launching a process blocks startup and used to run ffprobe -version
    // once for every input. Resolve the full executable path without launching anything.
    private static string? FindTool(string localPath, string command)
    {
        if (File.Exists(localPath)) return localPath;
        var name = OperatingSystem.IsWindows() ? command + ".exe" : command;
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var entry in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var directory = entry.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(directory)) continue;
            var file = Path.Combine(directory, name);
            if (File.Exists(file)) return file;
        }
        return null;
    }

    /// <summary>Stages both tools before replacing an existing local installation.</summary>
    public static async Task DownloadAndInstallAsync(
        IProgress<(string message, double percent)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(AppDataDir);
        var stage = Directory.CreateDirectory(Path.Combine(AppDataDir, $"install-{Guid.NewGuid():N}"));
        try
        {
            var zipPath = Path.Combine(stage.FullName, "ffmpeg.zip");
            var legacy = NeedsLegacyBuild();
            progress?.Report((legacy ? "检测到旧版系统，正在下载兼容版 FFmpeg 4.4..." : "正在下载 FFmpeg...", 0));

            await DownloadAsync(legacy ? LegacyDownloadUrl : DownloadUrl, zipPath, progress, cancellationToken)
                .ConfigureAwait(false);
            progress?.Report(("正在解压并检测 FFmpeg...", 80));
            using var archive = ZipFile.OpenRead(zipPath);
            var tools = new[] { "ffmpeg.exe", "ffprobe.exe" };
            foreach (var name in tools)
            {
                var entry = archive.Entries.FirstOrDefault(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (entry == null || entry.Length == 0)
                    throw new InvalidDataException($"FFmpeg 安装包缺少有效的 {name}");

                var stagedFile = Path.Combine(stage.FullName, name);
                await using (var source = entry.Open())
                await using (var output = File.Create(stagedFile))
                    await source.CopyToAsync(output, cancellationToken).ConfigureAwait(false);

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                try
                {
                    if (await MediaProcess.RunAsync(stagedFile, "-version", timeout.Token).ConfigureAwait(false) != 0)
                        throw new InvalidOperationException($"{name} 无法在当前系统运行。");
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException($"检测 {name} 超时。");
                }
            }

            progress?.Report(("正在安装 FFmpeg...", 95));
            cancellationToken.ThrowIfCancellationRequested();
            InstallTools(stage.FullName);
            progress?.Report(("FFmpeg 安装完成！", 100));
        }
        finally
        {
            try { stage.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task DownloadAsync(
        string url, string zipPath, IProgress<(string message, double percent)>? progress,
        CancellationToken cancellationToken)
    {
        using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(30));
        var token = timeout.Token;
        try
        {
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var length = response.Content.Headers.ContentLength;
            await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            await using var output = File.Create(zipPath);
            var buffer = new byte[81920];
            long total = 0;
            var update = Stopwatch.StartNew();
            int read;
            while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                total += read;
                if (update.ElapsedMilliseconds < 100) continue;
                update.Restart();
                var size = length > 0 ? $" / {length / 1048576.0:F1} MB" : "";
                progress?.Report(($"正在下载 FFmpeg... ({total / 1048576.0:F1} MB{size})",
                    length > 0 ? total * 80.0 / length.Value : 0));
            }

            if (length.HasValue && total != length)
                throw new InvalidDataException("FFmpeg 下载不完整，请重试。");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("下载 FFmpeg 超时，请重试。");
        }
    }

    private static void InstallTools(string stage)
    {
        Directory.CreateDirectory(FFmpegDir);
        // Serialize installs across application instances. Keep unrelated files in this directory.
        using var installLock = new FileStream(Path.Combine(FFmpegDir, ".install.lock"),
            FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        var backup = Path.Combine(FFmpegDir, $"ffmpeg-{Guid.NewGuid():N}.bak");
        var ffmpeg = Path.Combine(stage, "ffmpeg.exe");
        var hadOriginal = File.Exists(FFmpegExePath);
        if (hadOriginal) File.Replace(ffmpeg, FFmpegExePath, backup);
        else File.Move(ffmpeg, FFmpegExePath);
        try
        {
            File.Move(Path.Combine(stage, "ffprobe.exe"), FFprobeExePath, overwrite: true);
        }
        catch
        {
            if (hadOriginal) File.Move(backup, FFmpegExePath, overwrite: true);
            else File.Delete(FFmpegExePath);
            throw;
        }

        if (hadOriginal)
        {
            try { File.Delete(backup); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Probes a media file with a single ffprobe call: video codec, the first audio stream's
    /// parameters (codec / profile / sample rate / channels) and the durations.
    /// Returns null when ffprobe cannot read the file.
    /// </summary>
    public static async Task<MediaInfo?> ProbeMediaAsync(
        string filePath,
        CancellationToken cancellationToken = default,
        bool inspectStart = false)
    {
        var ffprobe = FindFFprobe() ?? throw new InvalidOperationException("未找到 FFprobe。");
        var prefix = inspectStart ? "-read_intervals %+#8 -show_entries packet=stream_index,flags:" : "-show_entries ";
        var args = "-v error -show_data_hash sha256 " + prefix
                   + "format=duration,format_name:stream=index,codec_type,codec_name,width,height,pix_fmt,profile,sample_rate,channels,duration"
                   + ",time_base,extradata_hash,nb_frames"
                   + ":stream_disposition=attached_pic "
                   + $"-of json \"{filePath}\"";

        var stdout = new StringBuilder();
        var exitCode = await MediaProcess.RunAsync(ffprobe, args, cancellationToken,
            stdout: line => stdout.AppendLine(line)).ConfigureAwait(false);
        if (exitCode != 0 || stdout.Length == 0)
            return null;

        try
        {
            return ParseProbeJson(stdout.ToString());
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static MediaInfo ParseProbeJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string? videoCodec = null, pixelFormat = null;
        int width = 0, height = 0;
        long? frames = null;
        int videoIndex = -1;
        double? videoDuration = null;
        AudioStreamInfo? audio = null;
        double? audioDuration = null;
        double maxStreamDuration = 0;

        if (root.TryGetProperty("streams", out var streams))
        {
            foreach (var s in streams.EnumerateArray())
            {
                var type = ReadString(s, "codec_type");
                var duration = ReadDouble(s, "duration");
                if (duration is > 0) maxStreamDuration = Math.Max(maxStreamDuration, duration.Value);

                if (type == "video" && videoCodec == null && !IsAttachedPicture(s))
                {
                    videoCodec = ReadString(s, "codec_name");
                    videoIndex = (int)(ReadDouble(s, "index") ?? -1);
                    videoDuration = duration;
                    width = (int)(ReadDouble(s, "width") ?? 0);
                    height = (int)(ReadDouble(s, "height") ?? 0);
                    pixelFormat = ReadString(s, "pix_fmt");
                    if (long.TryParse(ReadString(s, "nb_frames"), out var n) && n > 0) frames = n;
                }
                else if (type == "audio" && audio == null)
                {
                    audio = new AudioStreamInfo(
                        CodecName: ReadString(s, "codec_name") ?? "",
                        Profile: ReadString(s, "profile") ?? "",
                        SampleRate: (int)(ReadDouble(s, "sample_rate") ?? 0),
                        Channels: (int)(ReadDouble(s, "channels") ?? 0));
                    audioDuration = duration;
                }
            }
        }

        double formatDuration = 0;
        string? formatName = null;
        if (root.TryGetProperty("format", out var format))
        {
            formatDuration = ReadDouble(format, "duration") ?? 0;
            formatName = ReadString(format, "format_name");
        }

        // MP4 edit lists can hide frames before a non-keyframe cut. Copying those packets
        // into a later episode would make them visible. Ignore normal AAC priming packets.
        string? firstPacket = null;
        bool discarded = false;
        if (root.TryGetProperty("packets", out var packets))
        {
            foreach (var packet in packets.EnumerateArray())
            {
                if (ReadDouble(packet, "stream_index") != videoIndex) continue;
                var flags = ReadString(packet, "flags");
                firstPacket ??= flags;
                if (flags?.Contains('D') == true) discarded = true;
            }
        }

        return new MediaInfo(
            VideoCodec: string.IsNullOrEmpty(videoCodec) ? null : videoCodec,
            VideoDuration: videoDuration,
            Audio: audio,
            AudioDuration: audioDuration,
            Duration: formatDuration > 0 ? formatDuration : maxStreamDuration)
        {
            Width = width, Height = height, PixelFormat = pixelFormat, FormatName = formatName,
            VideoFrames = frames, HasDiscardedVideo = discarded,
            StartsWithKeyframe = firstPacket?.Contains('K') == true,
            CopyConfiguration = firstPacket?.Contains('K') == true && !discarded ? ReadCopyConfiguration(streams) : null
        };
    }

    // Concat demuxer matches streams by index and assumes one time base and codec configuration.
    // An unavailable hash or any additional track simply chooses the existing segment path.
    private static string? ReadCopyConfiguration(JsonElement streams)
    {
        if (streams.ValueKind != JsonValueKind.Array || streams.GetArrayLength() is < 1 or > 2)
            return null;

        var key = new StringBuilder();
        for (int i = 0; i < streams.GetArrayLength(); i++)
        {
            var stream = streams[i];
            if (ReadString(stream, "codec_type") != (i == 0 ? "video" : "audio") || IsAttachedPicture(stream) ||
                ReadString(stream, "time_base") is not { Length: > 0 } timeBase ||
                ReadString(stream, "extradata_hash") is not { Length: > 0 } hash)
                return null;
            key.Append(timeBase).Append('|').Append(hash).Append('|');
        }
        return key.ToString();
    }

    private static bool IsAttachedPicture(JsonElement stream) =>
        stream.TryGetProperty("disposition", out var d)
        && d.TryGetProperty("attached_pic", out var ap)
        && ap.ValueKind == JsonValueKind.Number
        && ap.GetInt32() == 1;

    private static string? ReadString(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double? ReadDouble(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var number) && double.IsFinite(number))
            return number;
        if (v.ValueKind == JsonValueKind.String &&
            double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d))
            return d;
        return null;
    }

    /// <summary>
    /// Fully decodes the first audio track (no output file) and reports whether the decoder
    /// produced any error at all. This is the only reliable proof that the audio data matches
    /// the parameters declared in the container header: the header only describes the first
    /// episode, so inspecting it with ffprobe says nothing about the remaining ones.
    /// Passing requires exit code 0 and a completely empty stderr at <c>-v error</c>.
    /// </summary>
    public static Task<AudioVerifyResult> VerifyAudioDecodeAsync(
        string ffmpegPath,
        string filePath,
        CancellationToken cancellationToken = default) =>
        VerifyTracksAsync(ffmpegPath, filePath, "-vn -map 0:a:0", cancellationToken);

    // Decode across encoder changes for adapted groups. Keep the TS time base to avoid
    // rounding adjacent timestamps to the same frame at a segment boundary.
    internal static Task<AudioVerifyResult> VerifyMediaAsync(
        string ffmpegPath, string filePath, bool decodeVideo, CancellationToken cancellationToken,
        Action<double>? onSeconds = null)
    {
        var video = decodeVideo ? "-enc_time_base:v 1:90000" : "-c:v copy";
        return VerifyTracksAsync(ffmpegPath, filePath, $"-map 0:V:0 {video} -map 0:a:0?", cancellationToken, onSeconds);
    }

    private static async Task<AudioVerifyResult> VerifyTracksAsync(
        string ffmpegPath, string filePath, string mapping, CancellationToken cancellationToken, Action<double>? onSeconds = null)
    {
        var threads = Math.Clamp(Environment.ProcessorCount / 2, 1, 12);
        var args = $"-hide_banner -nostdin -v error -nostats -progress pipe:1 -xerror -threads:v {threads} " +
                   $"-i \"{filePath}\" -sn -dn {mapping} -f null -";
        var count = 0;
        string? first = null;
        var exitCode = await MediaProcess.RunAsync(ffmpegPath, args, cancellationToken,
            stdout: line => MediaProcess.ReadProgress(line, onSeconds), stderr: line =>
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            count++;
            first ??= line.Trim();
        }).ConfigureAwait(false);
        return new AudioVerifyResult(exitCode == 0 && count == 0, exitCode, count, first ?? "");
    }

    /// <summary>
    /// Returns the appropriate MP4-to-Annex-B bitstream filter name for the given video codec,
    /// or null if the codec does not require one (e.g. VP9, AV1).
    /// </summary>
    public static string? GetMp4ToAnnexBFilter(string? codec) => codec?.ToLowerInvariant() switch
    {
        "h264" or "avc" => "h264_mp4toannexb",
        "hevc" or "h265" => "hevc_mp4toannexb",
        _ => null
    };
}

/// <summary>
/// Audio stream parameters used to detect cross-episode incompatibilities.
/// Two episodes can only share one audio track losslessly when all four fields are identical.
/// </summary>
public record AudioStreamInfo(string CodecName, string Profile, int SampleRate, int Channels)
{
    public bool IsAacLc =>
        CodecName.Equals("aac", StringComparison.OrdinalIgnoreCase) &&
        Profile.Equals("LC", StringComparison.OrdinalIgnoreCase);

    public override string ToString() =>
        $"{CodecName}/{(Profile.Length == 0 ? "-" : Profile)}/{SampleRate}Hz/{Channels}ch";
}

/// <summary>Result of a single ffprobe call.</summary>
public record MediaInfo(
    string? VideoCodec,
    double? VideoDuration,
    AudioStreamInfo? Audio,
    double? AudioDuration,
    double Duration)
{
    public int Width { get; init; }
    public int Height { get; init; }
    public string? PixelFormat { get; init; }
    public string? FormatName { get; init; }
    internal long? VideoFrames { get; init; }
    internal bool HasDiscardedVideo { get; init; }
    internal bool StartsWithKeyframe { get; init; }
    internal string? CopyConfiguration { get; init; }
}

/// <summary>Outcome of checking the selected tracks with FFmpeg.</summary>
public record AudioVerifyResult(bool Ok, int ExitCode, int ErrorLines, string FirstError);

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
        var ver = Environment.OSVersion.Version;
        // Major < 10  →  Win 7 / 8 / 8.1 / Server 2012
        // Major == 10, Build < 14393  →  Win 10 TH1/TH2 (rare), Server 2016 RTM without update
        return ver.Major < 10 || (ver.Major == 10 && ver.Build < 14393);
    }

    /// <summary>
    /// Finds the FFmpeg executable. Checks local app directory first, then system PATH.
    /// Returns the full path or the command name if found in PATH; null otherwise.
    /// </summary>
    public static string? FindFFmpeg()
    {
        if (File.Exists(FFmpegExePath))
            return FFmpegExePath;

        if (IsInPath("ffmpeg"))
            return "ffmpeg";

        return null;
    }

    /// <summary>
    /// Finds the FFprobe executable. Checks local app directory first, then system PATH.
    /// </summary>
    public static string? FindFFprobe()
    {
        if (File.Exists(FFprobeExePath))
            return FFprobeExePath;

        if (IsInPath("ffprobe"))
            return "ffprobe";

        return null;
    }

    /// <summary>
    /// Returns true if both FFmpeg and FFprobe are available.
    /// </summary>
    public static bool IsAvailable() => FindFFmpeg() != null && FindFFprobe() != null;

    /// <summary>
    /// Downloads and installs FFmpeg to the local app data directory.
    /// Automatically selects a legacy build for Windows Server 2012 / Windows &lt; 10 build 14393.
    /// </summary>
    public static async Task DownloadAndInstallAsync(
        IProgress<(string message, double percent)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(FFmpegDir);

        var zipPath = Path.Combine(AppDataDir, "ffmpeg-download.zip");

        var useLegacy = NeedsLegacyBuild();
        var url = useLegacy ? LegacyDownloadUrl : DownloadUrl;

        try
        {
            progress?.Report((useLegacy
                ? "检测到旧版系统，正在下载兼容版 FFmpeg 4.4..."
                : "正在下载 FFmpeg...", 0));

            using var httpClient = new HttpClient();
            httpClient.Timeout = TimeSpan.FromMinutes(30);

            using var response = await httpClient.GetAsync(url,
                HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();

            var totalBytes = response.Content.Headers.ContentLength ?? -1;

            await using var contentStream = await response.Content.ReadAsStreamAsync(cancellationToken);
            await using var fileStream = new FileStream(zipPath, FileMode.Create,
                FileAccess.Write, FileShare.None, 81920, true);

            var buffer = new byte[81920];
            long totalRead = 0;
            int bytesRead;

            while ((bytesRead = await contentStream.ReadAsync(buffer, cancellationToken)) > 0)
            {
                await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                totalRead += bytesRead;

                if (totalBytes > 0)
                {
                    var percent = (double)totalRead / totalBytes * 80;
                    var totalMB = totalBytes / 1024.0 / 1024.0;
                    var readMB = totalRead / 1024.0 / 1024.0;
                    progress?.Report((
                        $"正在下载 FFmpeg... ({readMB:F1}MB / {totalMB:F1}MB)",
                        percent));
                }
            }

            fileStream.Close();

            progress?.Report(("正在解压 FFmpeg...", 80));

            var extractDir = Path.Combine(AppDataDir, "ffmpeg-extract");
            if (Directory.Exists(extractDir))
                Directory.Delete(extractDir, true);

            ZipFile.ExtractToDirectory(zipPath, extractDir);

            progress?.Report(("正在安装 FFmpeg...", 90));

            var binDir = Directory.GetDirectories(extractDir, "bin", SearchOption.AllDirectories)
                .FirstOrDefault();

            string? ffmpegSrc;
            string? ffprobeSrc;

            if (binDir != null)
            {
                // BtbN layout: <root>/<name>/bin/ffmpeg.exe
                ffmpegSrc  = Path.Combine(binDir, "ffmpeg.exe");
                ffprobeSrc = Path.Combine(binDir, "ffprobe.exe");
            }
            else
            {
                // gyan.dev layout: <root>/<name>/ffmpeg.exe  (no bin sub-dir)
                ffmpegSrc = Directory.GetFiles(extractDir, "ffmpeg.exe", SearchOption.AllDirectories)
                    .FirstOrDefault();
                ffprobeSrc = Directory.GetFiles(extractDir, "ffprobe.exe", SearchOption.AllDirectories)
                    .FirstOrDefault();
            }

            if (ffmpegSrc != null && File.Exists(ffmpegSrc))
                File.Copy(ffmpegSrc, FFmpegExePath, true);
            if (ffprobeSrc != null && File.Exists(ffprobeSrc))
                File.Copy(ffprobeSrc, FFprobeExePath, true);

            // Validate both executables were installed
            if (!File.Exists(FFmpegExePath) || !File.Exists(FFprobeExePath))
                throw new InvalidOperationException(
                    "FFmpeg 安装不完整：" +
                    (!File.Exists(FFmpegExePath) ? "缺少 ffmpeg.exe " : "") +
                    (!File.Exists(FFprobeExePath) ? "缺少 ffprobe.exe" : ""));

            if (Directory.Exists(extractDir))
                Directory.Delete(extractDir, true);

            // Add FFmpegDir to the user's PATH environment variable
            AddToUserPath(FFmpegDir);

            progress?.Report(("FFmpeg 安装完成！", 100));
        }
        finally
        {
            if (File.Exists(zipPath))
            {
                try { File.Delete(zipPath); }
                catch { /* ignored */ }
            }
        }
    }

    /// <summary>
    /// Probes a media file with a single ffprobe call: video codec, the first audio stream's
    /// parameters (codec / profile / sample rate / channels) and the durations.
    /// Returns null when ffprobe cannot read the file.
    /// </summary>
    public static async Task<MediaInfo?> ProbeMediaAsync(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        var ffprobe = FindFFprobe() ?? FFprobeExePath;
        var args = "-v error -show_entries "
                   + "format=duration:stream=codec_type,codec_name,profile,sample_rate,channels,duration"
                   + ":stream_disposition=attached_pic "
                   + $"-of json \"{filePath}\"";

        var (exitCode, stdout, _) = await RunCaptureAsync(ffprobe, args, cancellationToken);
        if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
            return null;

        try
        {
            return ParseProbeJson(stdout);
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

        string? videoCodec = null;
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
                    videoDuration = duration;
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
        if (root.TryGetProperty("format", out var format))
            formatDuration = ReadDouble(format, "duration") ?? 0;

        return new MediaInfo(
            VideoCodec: string.IsNullOrEmpty(videoCodec) ? null : videoCodec,
            VideoDuration: videoDuration,
            Audio: audio,
            AudioDuration: audioDuration,
            Duration: formatDuration > 0 ? formatDuration : maxStreamDuration);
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
        if (v.ValueKind == JsonValueKind.Number) return v.GetDouble();
        if (v.ValueKind == JsonValueKind.String &&
            double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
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
    public static async Task<AudioVerifyResult> VerifyAudioDecodeAsync(
        string ffmpegPath,
        string filePath,
        CancellationToken cancellationToken = default)
    {
        var args = $"-hide_banner -nostdin -v error -i \"{filePath}\" -vn -sn -dn -map 0:a:0 -f null -";
        var (exitCode, _, stderr) = await RunCaptureAsync(ffmpegPath, args, cancellationToken);

        var lines = stderr.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return new AudioVerifyResult(
            Ok: exitCode == 0 && lines.Length == 0,
            ExitCode: exitCode,
            ErrorLines: lines.Length,
            FirstError: lines.Length > 0 ? lines[0] : "");
    }

    /// <summary>
    /// Runs a console tool to completion, capturing stdout and stderr concurrently
    /// (so neither pipe can fill up and block the process). Kills the process on cancellation.
    /// </summary>
    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunCaptureAsync(
        string exe,
        string arguments,
        CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = arguments,
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"无法启动进程: {exe}");

        try
        {
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = proc.StandardError.ReadToEndAsync(cancellationToken);
            await proc.WaitForExitAsync(cancellationToken);
            return (proc.ExitCode, await stdoutTask, await stderrTask);
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            throw;
        }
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

    /// <summary>
    /// Adds <paramref name="directory"/> to the current user's PATH environment variable
    /// (HKCU) if it is not already present. This does not require administrator privileges.
    /// </summary>
    private static void AddToUserPath(string directory)
    {
        const string key = "PATH";
        var current = Environment.GetEnvironmentVariable(key, EnvironmentVariableTarget.User) ?? string.Empty;

        // Normalise for comparison
        var entries = current.Split(';', StringSplitOptions.RemoveEmptyEntries);
        if (entries.Any(e => string.Equals(e.Trim(), directory, StringComparison.OrdinalIgnoreCase)))
            return; // already present

        var updated = current.TrimEnd(';') + ";" + directory;
        Environment.SetEnvironmentVariable(key, updated, EnvironmentVariableTarget.User);

        // Also update the current process so ffmpeg is usable immediately
        var processPath = Environment.GetEnvironmentVariable(key, EnvironmentVariableTarget.Process) ?? string.Empty;
        if (!processPath.Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Any(e => string.Equals(e.Trim(), directory, StringComparison.OrdinalIgnoreCase)))
        {
            Environment.SetEnvironmentVariable(key,
                processPath.TrimEnd(';') + ";" + directory,
                EnvironmentVariableTarget.Process);
        }
    }

    private static bool IsInPath(string command)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = command,
                Arguments = "-version",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc != null)
            {
                proc.WaitForExit(5000);
                return proc.ExitCode == 0;
            }
        }
        catch
        {
            /* not found in PATH */
        }

        return false;
    }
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
    double Duration);

/// <summary>Outcome of a full audio decode pass over a merged file.</summary>
public record AudioVerifyResult(bool Ok, int ExitCode, int ErrorLines, string FirstError);

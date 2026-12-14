using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace ClipJoin.Services;

/// <summary>Runs FFmpeg or FFprobe and drains both pipes before callers clean up their files.</summary>
internal static class MediaProcess
{
    public static async Task<int> RunAsync(
        string executable,
        string arguments,
        CancellationToken cancellationToken,
        Action<string>? stdout = null,
        Action<string>? stderr = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = executable,
            Arguments = arguments,
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        }) ?? throw new InvalidOperationException($"无法启动进程: {executable}");

        void Stop()
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { } // Already exited.
            catch (Exception ex) when (ex is Win32Exception or AggregateException or NotSupportedException)
            {
                try { process.Kill(); }
                catch (InvalidOperationException) { }
            }
        }

        async Task DrainAsync(StreamReader pipe, Action<string>? onLine)
        {
            try
            {
                while (await pipe.ReadLineAsync().ConfigureAwait(false) is { } line)
                    onLine?.Invoke(line);
            }
            catch
            {
                // A failed reader must not leave the child blocked on a full pipe.
                Stop();
                throw;
            }
        }

        var output = DrainAsync(process.StandardOutput, stdout);
        var errors = DrainAsync(process.StandardError, stderr);
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Stop();
            await process.WaitForExitAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            await Task.WhenAll(output, errors).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return process.ExitCode;
    }
}

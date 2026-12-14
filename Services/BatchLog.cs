namespace ClipJoin.Services;

/// <summary>Stream the log to disk, including completed work if a batch is cancelled.</summary>
internal sealed class BatchLog : IDisposable
{
    private readonly List<string> _warnings;
    private readonly object _gate = new();
    private StreamWriter? _writer;
    public string? FileName { get; private set; }

    public BatchLog(string directory, List<string> warnings)
    {
        _warnings = warnings;
        FileName = $"ClipJoin_log_{DateTime.Now:yyyyMMdd_HHmmss_fff}_{Path.GetRandomFileName()[..6]}.txt";
        TryWrite(() => _writer = new StreamWriter(Path.Combine(directory, FileName),
            new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.Read }));
    }

    public void Write(string message)
    {
        lock (_gate)
            TryWrite(() => _writer?.WriteLine(message));
    }

    public void Dispose()
    {
        TryWrite(() => _writer?.Dispose());
        _writer = null;
    }

    private void TryWrite(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (FileName != null)
                _warnings.Add($"无法完整保存合并日志：{ex.Message}");
            FileName = null;
            try { _writer?.Dispose(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            _writer = null;
        }
    }
}

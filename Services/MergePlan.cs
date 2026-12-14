namespace ClipJoin.Services;

/// <summary>Snapshot of the exact output paths reviewed before starting a batch.</summary>
public sealed class MergePlan
{
    public FolderAnalysis Analysis { get; }
    public string OutputPath { get; }
    public IReadOnlyList<ConflictItem> Conflicts { get; }

    private readonly HashSet<string> _reserved = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _existing = new(StringComparer.OrdinalIgnoreCase);

    public MergePlan(FolderAnalysis analysis, string outputPath, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (analysis.Groups.Count == 0 || analysis.Groups.Any(g => g.VideoFiles.Count == 0))
            throw new InvalidOperationException("没有可合并的视频文件。");
        if (string.IsNullOrWhiteSpace(outputPath))
            throw new ArgumentException("请指定输出目录。使用磁盘根目录作为输入时，请选择其他盘。");

        Analysis = analysis;
        OutputPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(outputPath));
        if (File.Exists(OutputPath))
            throw new IOException("输出路径是一个文件，请选择文件夹。");

        var output = ResolveDirectory(OutputPath);
        if (analysis.InputPath.Length > 0)
            EnsureSeparate(ResolveDirectory(analysis.InputPath), output);

        var conflicts = new List<ConflictItem>();
        foreach (var group in analysis.Groups)
        {
            token.ThrowIfCancellationRequested();
            // Also check sources reached through junctions and directory symlinks.
            EnsureSeparate(ResolveDirectory(group.SourceDir), output);
            if (string.IsNullOrWhiteSpace(group.Name) || group.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new ArgumentException($"输出文件名无效：{group.Name}");
            var file = OutputFor(group);
            if (!_reserved.Add(file))
                throw new InvalidOperationException($"多个任务使用相同的输出文件：{file}");
            if (Path.Exists(file))
            {
                _existing.Add(file);
                conflicts.Add(new ConflictItem(group.Name, file));
            }
        }
        Conflicts = conflicts;
    }

    private static void EnsureSeparate(string source, string output)
    {
        var prefix = Path.EndsInDirectorySeparator(source) ? source : source + Path.DirectorySeparatorChar;
        if (string.Equals(output, source, StringComparison.OrdinalIgnoreCase) ||
            output.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("输出目录不能与输入目录相同或位于其内部，请选择其他目录。");
    }

    private static string ResolveDirectory(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var root = Path.GetPathRoot(full)!;
        var current = root;
        foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            var dir = new DirectoryInfo(current);
            if (dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint) && dir.LinkTarget != null)
                current = dir.ResolveLinkTarget(true)?.FullName ?? throw new IOException($"无法解析目录：{current}");
        }
        return Path.TrimEndingDirectorySeparator(current);
    }

    private string OutputFor(MergeGroup group) => Path.Combine(OutputPath, group.Name + ".mp4");

    // Only files present at preflight can be overwritten. A file appearing later
    // must survive even if the user approved overwriting other files in this batch.
    internal (string File, bool Skip, bool Overwrite) Resolve(
        MergeGroup group, ConflictResolution resolution, CancellationToken token)
    {
        var file = OutputFor(group);
        if (!Path.Exists(file)) return (file, false, false);
        switch (resolution)
        {
            case ConflictResolution.Skip:
                return (file, true, false);
            case ConflictResolution.Overwrite when _existing.Contains(file):
                if (Directory.Exists(file)) throw new IOException($"目标位置存在同名目录：{file}");
                return (file, false, true);
            case ConflictResolution.Rename:
                for (var i = 2; ; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var candidate = Path.Combine(OutputPath, $"{group.Name}_{i}.mp4");
                    if (!_reserved.Contains(candidate) && !Path.Exists(candidate))
                        return (candidate, false, false);
                }
            default:
                throw new IOException($"输出文件已存在，未确认覆盖：{file}");
        }
    }
}

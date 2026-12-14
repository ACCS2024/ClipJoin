namespace ClipJoin.Services;

public static class FolderScanner
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".flv", ".ts", ".m4v", ".mpg", ".mpeg"
    };

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp"
    };

    public static FolderAnalysis Analyze(string inputPath, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var input = Path.TrimEndingDirectorySeparator(Path.GetFullPath(inputPath));
        var groups = new List<MergeGroup>();
        var warnings = new List<string>();
        AddGroup(input);
        var directCount = groups.Count;
        var subdirs = new List<string>();
        foreach (var dir in Directory.EnumerateDirectories(input))
        {
            token.ThrowIfCancellationRequested();
            subdirs.Add(dir);
        }
        subdirs.Sort(NaturalStringComparer.Instance);
        foreach (var dir in subdirs)
        {
            token.ThrowIfCancellationRequested();
            try { AddGroup(dir); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                warnings.Add($"已跳过无法读取的子目录 {dir}。{ex.Message}");
            }
        }

        if (groups.Count == 0 && warnings.Count > 0)
            throw new IOException($"没有找到可合并的视频，且有 {warnings.Count} 个子目录无法读取。\n{warnings[0]}");

        // The root and one of its children can have the same name. Reserve real names
        // before adding suffixes so that e.g. a real "Show_2" never loses its name.
        var reserved = groups.Select(g => g.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < groups.Count; i++)
        {
            var group = groups[i];
            if (used.Add(group.Name)) continue;
            var suffix = 2;
            string name;
            do name = $"{group.Name}_{suffix++}"; while (!reserved.Add(name));
            groups[i] = group with { Name = name };
        }

        return new FolderAnalysis
        {
            InputPath = input,
            Mode = groups.Count > directCount ? FolderMode.SubDirectory : FolderMode.Direct,
            Groups = groups, ScanWarnings = warnings
        };

        void AddGroup(string directory)
        {
            var videos = new List<string>();
            var images = new List<string>();
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                token.ThrowIfCancellationRequested();
                var extension = Path.GetExtension(file);
                if (VideoExtensions.Contains(extension)) videos.Add(file);
                else if (ImageExtensions.Contains(extension)) images.Add(file);
            }
            if (videos.Count == 0) return;

            videos.Sort(NaturalStringComparer.Instance);
            images.Sort(NaturalStringComparer.Instance);
            var name = Path.GetFileName(directory).Trim().TrimEnd('.');
            groups.Add(new MergeGroup
            {
                Name = string.IsNullOrWhiteSpace(name) ? "output" : name,
                SourceDir = directory,
                VideoFiles = videos,
                ImageFiles = images
            });
        }
    }

    public static string GetDefaultOutputPath(string inputPath)
    {
        var input = Path.TrimEndingDirectorySeparator(Path.GetFullPath(inputPath));
        // A volume root has no sibling. The user must select a folder on a different volume.
        return Path.GetDirectoryName(input) == null ? "" : input + "_out";
    }
}

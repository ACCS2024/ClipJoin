namespace ClipJoin.Services;

/// <summary>Snapshot of one running task. Zero duration/estimate means unavailable.</summary>
public sealed record ActiveMerge(
    int Index, string Name, string CurrentTask, double Percent,
    TimeSpan Duration, TimeSpan TranscodeDuration, TimeSpan Elapsed,
    TimeSpan EstimatedTranscode, TimeSpan EstimatedRemaining, TimeSpan TimeLimit, int VideoTranscodeCount = 0,
    int AudioAdjustedCount = 0, bool KeepsSourceSizes = false);

/// <summary>
/// Progress information reported during the merge operation.
/// </summary>
public class MergeProgress
{
    public string StatusMessage { get; init; } = "";
    public string CurrentTask { get; init; } = "";
    public int CompletedFolders { get; init; }
    public int TotalFolders { get; init; }
    public double FolderPercent { get; init; }
    public double TotalPercent { get; init; }
    public TimeSpan Elapsed { get; init; }
    public TimeSpan EstimatedRemaining { get; init; }
    public bool IsPreflight { get; init; }
    public bool IsComplete { get; init; }
    public int PreflightProcessed { get; init; }
    public int TotalFiles { get; init; }
    public TimeSpan BatchDuration { get; init; }
    public TimeSpan BatchTimeLimit { get; init; }
    public TimeSpan BatchElapsed { get; init; }
    public IReadOnlyList<ActiveMerge> ActiveGroups { get; init; } = [];
    public string? LogMessage { get; init; }
    /// <summary>True when the current group just failed (so UI can highlight it).</summary>
    public bool IsGroupError { get; init; }
}

/// <summary>
/// A single group-level failure recorded during the merge.
/// </summary>
public record FailedGroup(string GroupName, string ErrorMessage)
{
    public bool TimedOut { get; init; }
    public bool NotStarted { get; init; }
}

/// <summary>
/// Summary returned by <see cref="VideoMergeService.MergeAsync"/> after the whole batch completes.
/// </summary>
public class MergeSummary
{
    public int SucceededCount { get; init; }
    public int SkippedCount { get; init; }
    public IReadOnlyList<FailedGroup> Failed { get; init; } = [];
    public TimeSpan TotalElapsed { get; init; }

    public IReadOnlyList<string> Warnings { get; init; } = [];
    public int CompressedCovers { get; init; }
    public long SavedCoverBytes { get; init; }
    public string CoverSummary => $"已压缩 {CompressedCovers} 张封面，节省 " +
        (SavedCoverBytes >= 1048576 ? $"{SavedCoverBytes / 1048576.0:F1} MB" : $"{SavedCoverBytes / 1024.0:F1} KB");

    public bool HasFailures => Failed.Count > 0;
    public int TimedOutCount => Failed.Count(f => f.TimedOut);
    public int NotStartedCount => Failed.Count(f => f.NotStarted);
    public bool IsFullSuccess => SucceededCount > 0 && !HasFailures && SkippedCount == 0 && Warnings.Count == 0;
    public int TotalHandled => SucceededCount + SkippedCount + Failed.Count;
}

/// <summary>
/// Determines how to handle output files that already exist.
/// </summary>
public enum ConflictResolution
{
    /// <summary>Ask the user before starting.</summary>
    Ask,
    /// <summary>Skip groups whose output file already exists.</summary>
    Skip,
    /// <summary>Overwrite existing output files.</summary>
    Overwrite,
    /// <summary>Auto-rename the new output file (e.g. name_2.mp4).</summary>
    Rename
}

/// <summary>
/// Describes a single output file conflict detected in pre-flight.
/// </summary>
public record ConflictItem(string GroupName, string OutputFile);

/// <summary>
/// Indicates whether the input folder contains video files directly or in subdirectories.
/// </summary>
public enum FolderMode
{
    /// <summary>Video files are directly in the selected folder.</summary>
    Direct,
    /// <summary>Multiple subdirectories each contain video files.</summary>
    SubDirectory
}

/// <summary>
/// Result of analyzing the input folder structure.
/// </summary>
public sealed record FolderAnalysis
{
    public string InputPath { get; init; } = "";
    public FolderMode Mode { get; init; }
    public List<MergeGroup> Groups { get; init; } = [];
    public IReadOnlyList<string> ScanWarnings { get; init; } = [];

    // Reuse only the order. Images and other metadata always come from the new scan.
    public FolderAnalysis? ApplyOrder(FolderAnalysis order)
    {
        if (InputPath != order.InputPath || Groups.Count != order.Groups.Count)
            return null;

        var reordered = new List<MergeGroup>(Groups.Count);
        for (var i = 0; i < Groups.Count; i++)
        {
            var group = Groups[i];
            var previous = order.Groups[i];
            if (group.SourceDir != previous.SourceDir || group.VideoFiles.Count != previous.VideoFiles.Count ||
                !group.VideoFiles.ToHashSet(StringComparer.Ordinal).SetEquals(previous.VideoFiles))
                return null;

            reordered.Add(group with { VideoFiles = [.. previous.VideoFiles] });
        }
        return this with { Groups = reordered };
    }
}

/// <summary>
/// A group of video files to be merged into a single output file.
/// </summary>
public sealed record MergeGroup
{
    public string Name { get; init; } = "";
    public string SourceDir { get; init; } = "";
    public List<string> VideoFiles { get; init; } = [];
    public List<string> ImageFiles { get; init; } = [];
}

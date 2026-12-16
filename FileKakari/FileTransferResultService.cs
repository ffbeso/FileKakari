using System.IO;

namespace FileKakari;

internal sealed class FileTransferReloadPlan
{
    public required IReadOnlyList<string> ReloadPaths { get; init; }

    public required IReadOnlyList<string> RevealTargetPaths { get; init; }

    public required string TargetDirectory { get; init; }
}

internal static class FileTransferResultService
{
    // A shell batch can stop partway through. Check all pairs, including
    // overwrites (which disallow undo even when the move itself succeeded).
    public static List<UndoFileOperationItem> VerifyMoves(
        IReadOnlyList<FileTransferItem> items, IReadOnlyList<string> targets)
    {
        var confirmed = new List<UndoFileOperationItem>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var target = targets[i];
            if (Path.Exists(item.SourcePath)) continue;
            if (item.IsDirectory ? Directory.Exists(target) : File.Exists(target))
                confirmed.Add(new UndoFileOperationItem(item.SourcePath, target, item.IsDirectory));
        }
        return confirmed;
    }

    public static FileTransferReloadPlan CreateReloadPlan(
        string targetDirectory,
        IEnumerable<string> executedTargets,
        IEnumerable<string> sourcePaths,
        bool includeSourceDirectories)
    {
        var revealTargetPaths = executedTargets
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var reloadPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            targetDirectory
        };

        if (includeSourceDirectories)
        {
            foreach (var sourcePath in sourcePaths)
            {
                var sourceDirectory = Path.GetDirectoryName(sourcePath);
                if (!string.IsNullOrWhiteSpace(sourceDirectory))
                {
                    reloadPaths.Add(sourceDirectory);
                }
            }
        }

        return new FileTransferReloadPlan
        {
            ReloadPaths = reloadPaths.ToList(),
            RevealTargetPaths = revealTargetPaths,
            TargetDirectory = targetDirectory
        };
    }
}

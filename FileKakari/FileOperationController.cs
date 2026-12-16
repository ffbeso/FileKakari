using System.IO;

namespace FileKakari;

internal enum PendingFileOperationKind
{
    Copy,
    Move
}

internal sealed record FileTransferResult(
    IReadOnlyList<string> SourcePaths,
    List<string> ExecutedTargets,
    bool CanUndo,
    int ErrorCode,
    bool UserAborted,
    Exception? SelfCopyError = null);

// One operation history per window, shared by drag/drop, paste and keyboard commands.
internal sealed class FileOperationController
{
    private readonly FileOperationService _files = new();
    internal UndoService Undo { get; }

    internal FileOperationController() => Undo = new UndoService(_files);

    internal async Task RenameAsync(string source, string target, bool isDirectory)
    {
        await _files.RenameAsync(source, target, isDirectory);
        Undo.RecordRename(source, target, isDirectory);
    }

    internal async Task<string> CreateAsync(string directory, string baseName, string extension, bool isDirectory)
    {
        var path = await Task.Run(() => _files.GetAvailableNewItemPath(directory, baseName, extension, isDirectory));
        if (isDirectory)
            await _files.CreateDirectoryAsync(path);
        else
            await _files.CreateTextFileAsync(path);

        Undo.Clear();
        var created = await Task.Run(() => new UndoFileOperationItem("", path, isDirectory).CaptureForDeletion());
        Undo.RecordFileOperation(UndoOperationKind.Create, [created]);
        return path;
    }

    internal async Task<bool> DeleteAsync(IntPtr owner, IReadOnlyList<FileTransferItem> items)
    {
        if (items.Count == 0) return false;
        Undo.Clear();
        if (items.Count == 1)
        {
            await _files.DeleteAsync(items[0].SourcePath, items[0].IsDirectory);
            return true;
        }

        var paths = items.Select(item => item.SourcePath).ToArray();
        var (errorCode, aborted) = await _files.DeleteMultipleAsync(owner, paths);
        if (aborted) return false;
        if (errorCode != 0) throw new IOException($"Shell delete failed. Error code: {errorCode}");
        return true;
    }

    internal async Task<FileTransferResult?> TransferAsync(
        IntPtr hwnd, IReadOnlyList<FileTransferItem> items, string targetDirectory,
        PendingFileOperationKind operationKind, Func<int, string, bool>? confirmCopy = null)
    {
        if (items.Count == 0) return null;
        var sourcePaths = items.Select(item => item.SourcePath).ToList();
        var copy = operationKind == PendingFileOperationKind.Copy;
        var isSelfCopy = copy && sourcePaths.All(path => Path.GetDirectoryName(path) is { Length: > 0 } parent
            && WorkspacePathService.IsSamePath(Path.GetFullPath(parent), Path.GetFullPath(targetDirectory)));
        if (copy && !isSelfCopy && confirmCopy is not null && !confirmCopy(items.Count, targetDirectory))
            return null;

        int errorCode = 0;
        bool userAborted = false;
        var (resolvedTargetPaths, existingTargets) = await FileOperationService.PrepareTransferAsync(
            items, targetDirectory, copy && !isSelfCopy);

        // Shell may have changed some files even when it reports cancellation or failure.
        Undo.Clear();
        bool canUndo = false;
        List<string> executedTargets;

        if (isSelfCopy)
        {
            var (selfExecuted, selfError) = await _files.CopySelfMultipleAsync(sourcePaths, targetDirectory);
            executedTargets = selfExecuted;
            if (selfError is not null)
                return new(sourcePaths, executedTargets, false, 0, false, selfError);
        }
        else if (operationKind == PendingFileOperationKind.Move)
        {
            (errorCode, userAborted) = await _files.MoveMultipleAsync(hwnd, sourcePaths, targetDirectory);
            var moves = await Task.Run(() => FileTransferResultService.VerifyMoves(items, resolvedTargetPaths));
            executedTargets = moves.Select(move => move.CurrentPath).ToList();
            if (!userAborted && errorCode == 0 && moves.Count == items.Count && existingTargets.Count == 0)
                canUndo = Undo.RecordTransfer(UndoOperationKind.Move, items.Count, moves);
        }
        else
        {
            (errorCode, userAborted) = await _files.CopyMultipleToPathsAsync(hwnd, sourcePaths, resolvedTargetPaths);
            executedTargets = resolvedTargetPaths;
        }

        if (copy && errorCode == 0 && !userAborted)
        {
            var undoItems = await Task.Run(() =>
            {
                var verified = new List<UndoFileOperationItem>();
                for (var i = 0; i < items.Count && i < executedTargets.Count; i++)
                {
                    var item = items[i];
                    var target = executedTargets[i];
                    if (!isSelfCopy && existingTargets.Contains(target)) break;
                    var undoItem = new UndoFileOperationItem(item.SourcePath, target, item.IsDirectory).CaptureForDeletion();
                    if (undoItem.Snapshot is not { } snapshot) break;
                    if (!item.IsDirectory)
                    {
                        var source = new FileInfo(item.SourcePath);
                        if (!source.Exists || source.Length != snapshot.Length ||
                            Math.Abs((snapshot.WrittenUtc - source.LastWriteTimeUtc).TotalSeconds) >= 2)
                            break;
                    }
                    verified.Add(undoItem);
                }
                return verified;
            });
            canUndo = Undo.RecordTransfer(UndoOperationKind.Copy, items.Count, undoItems);
        }

        return new(sourcePaths, executedTargets, canUndo, errorCode, userAborted);
    }
}

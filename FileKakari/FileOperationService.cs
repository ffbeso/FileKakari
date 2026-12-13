using System.Diagnostics;
using System.IO;

namespace FileKakari;

public sealed class FileOperationService
{
    public string GetAvailableCopyPath(string sourcePath, string targetDirectory, bool isDirectory)
    {
        return FileSystemOperations.GetAvailableCopyPath(sourcePath, targetDirectory, isDirectory);
    }

    public string GetAvailableRenamePath(string sourcePath, string targetDirectory, bool isDirectory)
    {
        return FileSystemOperations.GetAvailableRenamePath(sourcePath, targetDirectory, isDirectory);
    }

    public string GetAvailableNewItemPath(string targetDirectory, string baseName, string extension, bool isDirectory)
    {
        return FileSystemOperations.GetAvailableNewItemPath(targetDirectory, baseName, extension, isDirectory);
    }

    public Task CopyAsync(string sourcePath, string targetPath, bool isDirectory)
    {
        return FileSystemOperations.CopyAsync(sourcePath, targetPath, isDirectory);
    }

    public Task MoveAsync(string sourcePath, string targetPath, bool isDirectory)
    {
        return FileSystemOperations.MoveAsync(sourcePath, targetPath, isDirectory);
    }

    internal Task RestoreMoveAsync(UndoFileOperationItem item, IntPtr owner)
    {
        if (!item.IsDirectory) return MoveAsync(item.CurrentPath, item.OriginalPath, false);
        return Task.Run(() =>
        {
            var source = item.CurrentPath;
            var target = item.OriginalPath;
            if (string.Equals(Path.GetPathRoot(source), Path.GetPathRoot(target), StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    Directory.Move(source, target);
                    return;
                }
                // A mounted volume can share a drive letter with its host.
                catch (IOException ex) when (ex.HResult == unchecked((int)0x80070011)) { }
            }
            RestoreDirectoryViaShell(source, target, (path, parent) =>
                FileSystemOperations.MoveMultiple(owner, [path], parent));
        });
    }

    internal static void RestoreDirectoryViaShell(string source, string target,
        Func<string, string, (int ErrorCode, bool UserAborted)> move)
    {
        // Shell takes an existing destination directory and keeps the item's leaf name.
        var parent = Path.GetDirectoryName(target);
        if (parent is null || !Directory.Exists(parent) || !Directory.Exists(source)
            || !string.Equals(Path.GetFileName(source), Path.GetFileName(target), StringComparison.OrdinalIgnoreCase))
            throw new IOException(AppStrings.Format("UndoTargetChanged", target));
        if (File.Exists(target) || Directory.Exists(target))
            throw new IOException(AppStrings.Get("SameNameExists"));

        var result = move(source, parent);
        if (result.UserAborted) throw new OperationCanceledException();
        if (result.ErrorCode != 0 || Directory.Exists(source) || !Directory.Exists(target))
            throw new IOException(AppStrings.Format("UndoMoveIncomplete", source, target, result.ErrorCode));
    }

    public Task<(int ErrorCode, bool UserAborted)> CopyMultipleAsync(IntPtr hwndOwner, IReadOnlyList<string> sourcePaths, string targetDirectory)
    {
        return Task.Run(() => FileSystemOperations.CopyMultiple(hwndOwner, sourcePaths, targetDirectory));
    }

    public Task<(int ErrorCode, bool UserAborted)> CopyMultipleToPathsAsync(IntPtr hwndOwner, IReadOnlyList<string> sourcePaths, IReadOnlyList<string> targetPaths)
    {
        return Task.Run(() => FileSystemOperations.CopyMultipleToPaths(hwndOwner, sourcePaths, targetPaths));
    }

    public Task<(int ErrorCode, bool UserAborted)> MoveMultipleAsync(IntPtr hwndOwner, IReadOnlyList<string> sourcePaths, string targetDirectory)
    {
        return Task.Run(() => FileSystemOperations.MoveMultiple(hwndOwner, sourcePaths, targetDirectory));
    }

    public Task<(List<string> ExecutedPaths, Exception? Error)> CopySelfMultipleAsync(IReadOnlyList<string> sourcePaths, string targetDirectory)
    {
        return FileSystemOperations.CopySelfMultipleAsync(sourcePaths, targetDirectory);
    }

    public Task DeleteAsync(string path, bool isDirectory)
    {
        return FileSystemOperations.DeleteAsync(path, isDirectory);
    }

    public Task<(int ErrorCode, bool UserAborted)> DeleteMultipleAsync(IntPtr hwndOwner, IReadOnlyList<string> sourcePaths)
    {
        return Task.Run(() => FileSystemOperations.DeleteMultiple(hwndOwner, sourcePaths));
    }

    public Task CreateDirectoryAsync(string path)
    {
        return FileSystemOperations.CreateDirectoryAsync(path);
    }

    public Task CreateTextFileAsync(string path)
    {
        return FileSystemOperations.CreateTextFileAsync(path);
    }

    public Task RenameAsync(string sourcePath, string targetPath, bool isDirectory)
    {
        return FileSystemOperations.RenameAsync(sourcePath, targetPath, isDirectory);
    }

    public void OpenWithDefaultApp(string path)
    {
        Process.Start(ExternalProcessStartInfo.CreateShellExecute(path));
    }
}

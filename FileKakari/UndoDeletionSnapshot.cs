using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FileKakari;

// Capture only the item itself. Never crawl a copied tree to decide if it is safe to delete.
internal sealed record UndoDeletionSnapshot(long Length, DateTime CreatedUtc, DateTime WrittenUtc,
    (uint Volume, ulong File)? Identity, bool HasChildren)
{
    internal static UndoDeletionSnapshot Read(UndoFileOperationItem item)
    {
        var path = item.CurrentPath;
        var attributes = File.GetAttributes(path);
        if (attributes.HasFlag(FileAttributes.Directory) != item.IsDirectory ||
            attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException(AppStrings.Format("UndoTargetChanged", path));

        if (item.IsDirectory)
        {
            var dir = new DirectoryInfo(path);
            return new(0, dir.CreationTimeUtc, dir.LastWriteTimeUtc, null,
                Directory.EnumerateFileSystemEntries(path).Any());
        }

        var file = new FileInfo(path);
        return new(file.Length, file.CreationTimeUtc, file.LastWriteTimeUtc, GetIdentity(path), false);
    }

    internal bool NeedsConfirmation(UndoFileOperationItem item) =>
        HasChildren || this != item.Snapshot || (!item.IsDirectory && Identity is null);

    private static (uint, ulong)? GetIdentity(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (GetFileInformationByHandle(handle, out var info))
            {
                var index = ((ulong)info.IndexHigh << 32) | info.IndexLow;
                if (index != 0) return (info.Volume, index);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        public uint Volume, SizeHigh, SizeLow, LinkCount, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);
}

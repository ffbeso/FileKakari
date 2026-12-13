using System.IO;

namespace FileKakari;

// Pure path checks for drag feedback. Verify existence and item types before transfer.
internal static class FileDropPolicy
{
    internal static bool CanDrop(string source, string target, bool move)
    {
        if (!Path.IsPathFullyQualified(source) || !Path.IsPathFullyQualified(target)) return false;
        try
        {
            var from = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
            var to = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
            if (move && string.Equals(Path.GetDirectoryName(from), to, StringComparison.OrdinalIgnoreCase))
                return false;

            // External drag data may describe a directory. Reject descendants even before
            // we know the type, but allow siblings that merely share a name prefix.
            return !to.StartsWith(from, StringComparison.OrdinalIgnoreCase)
                || (to.Length > from.Length && !Path.EndsInDirectorySeparator(from)
                    && to[from.Length] != Path.DirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }
}

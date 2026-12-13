namespace FileKakari;

public abstract record UndoAction;

public sealed record RenameUndoAction(string OriginalPath, string CurrentPath, bool IsDirectory) : UndoAction;

public sealed record FileOperationUndoAction(UndoOperationKind Kind, IReadOnlyList<UndoFileOperationItem> Items) : UndoAction;

public sealed record UndoFileOperationItem(
    string OriginalPath,
    string CurrentPath,
    bool IsDirectory,
    string? ReplacedPath = null,
    bool ReplacedIsDirectory = false,
    bool PrimaryUndoCompleted = false)
{
    internal UndoDeletionSnapshot? Snapshot { get; init; }

    public UndoFileOperationItem CaptureForDeletion()
    {
        try { return this with { Snapshot = UndoDeletionSnapshot.Read(this) }; }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            // Recording a missing or unreadable target must never authorize a silent deletion.
            return this with { Snapshot = null };
        }
    }
}

public enum UndoOperationKind
{
    Create,
    Copy,
    Move
}

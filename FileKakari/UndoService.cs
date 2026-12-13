namespace FileKakari;

public sealed class UndoService
{
    private readonly FileOperationService _fileOperationService;
    private int _undoInProgress;
    public UndoAction? LastAction { get; private set; }

    public UndoService(FileOperationService fileOperationService) => _fileOperationService = fileOperationService;
    public void Clear() => LastAction = null;

    public void RecordRename(string originalPath, string currentPath, bool isDirectory)
    {
        if (LastAction is FileOperationUndoAction { Kind: UndoOperationKind.Create, Items.Count: 1 } createUndo
            && !createUndo.Items[0].PrimaryUndoCompleted
            && string.Equals(createUndo.Items[0].CurrentPath, originalPath, StringComparison.OrdinalIgnoreCase))
        {
            LastAction = createUndo with { Items = [createUndo.Items[0] with { CurrentPath = currentPath, IsDirectory = isDirectory }] };
            return;
        }
        LastAction = new RenameUndoAction(originalPath, currentPath, isDirectory);
    }

    public void RecordFileOperation(UndoOperationKind kind, IReadOnlyList<UndoFileOperationItem> items) =>
        LastAction = items.Count == 0 ? null : new FileOperationUndoAction(kind, items.ToArray());

    // A single Ctrl+Z must account for the whole batch, including conflicts and skips.
    public bool RecordTransfer(UndoOperationKind kind, int requested, IReadOnlyList<UndoFileOperationItem> verified)
    {
        if (requested == 0 || verified.Count != requested ||
            verified.Select(item => item.CurrentPath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != requested)
        {
            Clear();
            return false;
        }
        RecordFileOperation(kind, verified);
        return true;
    }

    public async Task<IReadOnlyCollection<string>> UndoLastAsync(
        Func<string, bool>? confirmChangedDeletion = null, IntPtr owner = default)
    {
        if (Interlocked.CompareExchange(ref _undoInProgress, 1, 0) != 0) return [];
        try
        {
            var action = LastAction;
            if (action is null) return [];
            if (action is RenameUndoAction rename)
            {
                await _fileOperationService.RenameAsync(rename.CurrentPath, rename.OriginalPath, rename.IsDirectory);
                ReplacePending(action, null);
                return [rename.OriginalPath];
            }
            if (action is not FileOperationUndoAction operation)
                throw new InvalidOperationException(AppStrings.Get("UndoUnsupported"));

            // Slice a single snapshot instead of shifting and copying the tail on every item.
            var remaining = new ArraySegment<UndoFileOperationItem>(operation.Items.ToArray());
            var restoredPaths = new List<string>();
            while (remaining.Count > 0)
            {
                var item = remaining[0];
                if (!item.PrimaryUndoCompleted)
                {
                    switch (operation.Kind)
                    {
                        case UndoOperationKind.Copy:
                        case UndoOperationKind.Create:
                            var observed = await Task.Run(() => UndoDeletionSnapshot.Read(item));
                            if (observed.NeedsConfirmation(item))
                            {
                                if (confirmChangedDeletion?.Invoke(item.CurrentPath) != true)
                                    throw new OperationCanceledException();
                                if (observed != await Task.Run(() => UndoDeletionSnapshot.Read(item)))
                                    throw new System.IO.IOException(AppStrings.Format("UndoTargetChanged", item.CurrentPath));
                            }
                            if (!ReferenceEquals(LastAction, action)) throw new OperationCanceledException();
                            await _fileOperationService.DeleteAsync(item.CurrentPath, item.IsDirectory);
                            break;
                        case UndoOperationKind.Move:
                            await _fileOperationService.RestoreMoveAsync(item, owner);
                            break;
                        default:
                            throw new InvalidOperationException(AppStrings.Get("UndoUnsupported"));
                    }
                }

                if (item.ReplacedPath is not null)
                {
                    try
                    {
                        await _fileOperationService.MoveAsync(item.ReplacedPath, item.CurrentPath, item.ReplacedIsDirectory);
                    }
                    catch
                    {
                        // Only a failed second step needs a partial-item checkpoint.
                        var retry = remaining.ToArray();
                        retry[0] = item with { PrimaryUndoCompleted = true };
                        ReplacePending(action, operation with { Items = retry });
                        throw;
                    }
                }
                if (operation.Kind == UndoOperationKind.Move) restoredPaths.Add(item.OriginalPath);
                remaining = remaining.Slice(1);
                UndoAction? next = remaining.Count == 0 ? null : operation with { Items = remaining };
                ReplacePending(action, next);
                if (next is not null) action = next;
            }
            return restoredPaths;
        }
        finally { Interlocked.Exchange(ref _undoInProgress, 0); }
    }

    private void ReplacePending(UndoAction expected, UndoAction? next)
    {
        // Do not erase an operation recorded while this asynchronous undo was running.
        if (ReferenceEquals(LastAction, expected)) LastAction = next;
    }
}

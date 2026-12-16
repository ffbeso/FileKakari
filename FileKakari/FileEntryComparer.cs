using System.Collections;
using System.Collections.Generic;

namespace FileKakari;

public sealed class FileEntryComparer : IComparer
{
    private readonly string _columnId;
    private readonly bool _ascending;
    private readonly bool _foldersFirst;
    private readonly Dictionary<string, int>? _currentOrder;
    private readonly GroupMode _groupMode;
    private readonly SimilarNameGroupIndex? _groupIndex;
    private GroupRepresentativeIndex? _representativeIndex;
    private readonly Dictionary<string, string> _groupCompareKeys = new(StringComparer.Ordinal);

    public FileEntryComparer(
        string columnId,
        bool ascending,
        bool foldersFirst,
        Dictionary<string, int>? currentOrder = null,
        GroupMode groupMode = GroupMode.None,
        SimilarNameGroupIndex? groupIndex = null,
        GroupRepresentativeIndex? representativeIndex = null)
    {
        _columnId = ColumnLayoutService.NormalizeColumnId(columnId);
        _ascending = ascending;
        _foldersFirst = foldersFirst;
        _currentOrder = currentOrder;
        _groupMode = groupMode;
        _groupIndex = groupIndex;
        _representativeIndex = representativeIndex;
    }

    internal string ColumnId => _columnId;
    internal bool Ascending => _ascending;
    internal bool FoldersFirst => _foldersFirst;
    internal bool UsesGroupRepresentatives => _representativeIndex is not null;

    // The view keeps this comparer while individual rows are inserted or removed.
    internal void UpdateRepresentatives(GroupRepresentativeIndex representatives) => _representativeIndex = representatives;

    public int Compare(object? x, object? y)
    {
        if (ReferenceEquals(x, y))
        {
            return 0;
        }

        if (x is not FileEntry left)
        {
            return _ascending ? -1 : 1;
        }

        if (y is not FileEntry right)
        {
            return _ascending ? 1 : -1;
        }

        if (_groupMode != GroupMode.None)
        {
            string groupLeft = FileGroupHelper.GetGroupKey(left, _groupMode, _groupIndex);
            string groupRight = FileGroupHelper.GetGroupKey(right, _groupMode, _groupIndex);

            if (!string.Equals(groupLeft, groupRight, StringComparison.Ordinal))
            {
                if (string.Equals(groupLeft, "フォルダ", StringComparison.OrdinalIgnoreCase)) return -1;
                if (string.Equals(groupRight, "フォルダ", StringComparison.OrdinalIgnoreCase)) return 1;

                var repLeft = _representativeIndex?.GetRepresentative(groupLeft) ?? left;
                var repRight = _representativeIndex?.GetRepresentative(groupRight) ?? right;

                int groupResult = CompareByColumn(repLeft, repRight);
                if (groupResult != 0)
                {
                    return _ascending ? groupResult : -groupResult;
                }

                string keyL = GetGroupCompareKey(groupLeft);
                string keyR = GetGroupCompareKey(groupRight);
                // WPF groups by exact title, even when normalized sort keys coincide.
                var order = string.Compare(keyL, keyR, StringComparison.OrdinalIgnoreCase);
                return order != 0 ? order : string.CompareOrdinal(groupLeft, groupRight);
            }
        }

        if (_foldersFirst && left.IsDirectory != right.IsDirectory)
        {
            return left.IsDirectory ? -1 : 1;
        }

        var result = CompareByColumn(left, right);
        if (result != 0)
        {
            return _ascending ? result : -result;
        }

        if (_currentOrder is not null
            && _currentOrder.TryGetValue(left.FullPath, out var leftIndex)
            && _currentOrder.TryGetValue(right.FullPath, out var rightIndex))
        {
            return leftIndex.CompareTo(rightIndex);
        }

        if (!string.Equals(_columnId, "Name", StringComparison.Ordinal))
        {
            result = CompareText(left.Name, right.Name);
        }

        if (result == 0)
        {
            result = CompareText(left.FullPath, right.FullPath);
        }

        return _ascending ? result : -result;
    }

    private int CompareByColumn(FileEntry left, FileEntry right)
    {
        return _columnId switch
        {
            "Kind" => CompareText(left.Kind, right.Kind),
            "Size" => CompareNullableLong(left.Size, right.Size),
            "ModifiedAt" => DateTime.Compare(left.ModifiedAt, right.ModifiedAt),
            "CreatedAt" => DateTime.Compare(left.CreatedAt, right.CreatedAt),
            "AccessedAt" => DateTime.Compare(left.AccessedAt, right.AccessedAt),
            "Extension" => CompareText(left.Extension, right.Extension),
            "Attributes" => CompareText(left.AttributesText, right.AttributesText),
            "FullPath" => CompareText(left.FullPath, right.FullPath),
            "ParentPath" => CompareText(left.ParentPath, right.ParentPath),
            "BaseName" => CompareText(left.BaseName, right.BaseName),
            _ => CompareText(left.Name, right.Name)
        };
    }

    private string GetGroupCompareKey(string group)
    {
        if (!_groupCompareKeys.TryGetValue(group, out var key))
        {
            key = FileNameNormalizer.BuildCompareKey(group);
            _groupCompareKeys[group] = key;
        }
        return key;
    }

    private static int CompareText(string left, string right)
    {
        return string.Compare(left, right, StringComparison.CurrentCultureIgnoreCase);
    }

    private static int CompareNullableLong(long? left, long? right)
    {
        return (left, right) switch
        {
            (long leftValue, long rightValue) => leftValue.CompareTo(rightValue),
            (not null, null) => 1,
            (null, not null) => -1,
            _ => 0
        };
    }
}

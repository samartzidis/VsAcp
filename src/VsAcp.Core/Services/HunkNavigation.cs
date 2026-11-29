using VsAcp.Core.Abstractions;

namespace VsAcp.Core.Services;

/// <summary>
/// Previous / next change across the pending files, in the order the pending list shows them (the agent's files, then
/// "Other changes", each by path): within the file at the caret first, then on to the neighbouring file, wrapping at
/// either end. Deleted files have nothing to show in an editor and are skipped.
/// </summary>
public static class HunkNavigation
{
    /// <summary>The order of the pending list: the agent's files first, then the others, each group by path.</summary>
    public static IReadOnlyList<PendingChange> InListOrder(IEnumerable<PendingChange> changes) =>
        changes
            .OrderBy(c => c.Source == DiffSource.Agent ? 0 : 1)
            .ThenBy(c => c.FilePath, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// The hunk after (<paramref name="forward"/>) or before the caret at <paramref name="line"/> (0-based) of
    /// <paramref name="filePath"/>: next = the first hunk starting below the line; previous = the last hunk ending above
    /// it, so a caret inside a hunk steps to its neighbour. From a file with no pending change (or none open:
    /// <paramref name="filePath"/> null) it goes to the first or the last change of the list. Null when nothing can be
    /// shown.
    /// </summary>
    public static (PendingChange Change, LineHunk Hunk)? Adjacent(IEnumerable<PendingChange> changes, string? filePath, int line, bool forward)
    {
        var files = InListOrder(changes).Where(c => c.Kind != DiffKind.Deleted && c.Hunks.Count > 0).ToList();
        if (files.Count == 0) return null;

        var index = filePath is null ? -1 : files.FindIndex(c => SamePath(c.FilePath, filePath));
        if (index >= 0)
        {
            var current = files[index];
            var inFile = forward
                ? current.Hunks.FirstOrDefault(h => h.NewStart > line)
                : current.Hunks.LastOrDefault(h => LastLine(h) < line);
            if (inFile is not null) return (current, inFile);
        }

        var next = index < 0
            ? (forward ? 0 : files.Count - 1)
            : (index + (forward ? 1 : -1) + files.Count) % files.Count;
        var file = files[next];
        return (file, forward ? file.Hunks[0] : file.Hunks[file.Hunks.Count - 1]);
    }

    // A hunk that only removed lines sits on one line (where the red marker is).
    static int LastLine(LineHunk hunk) => hunk.NewStart + Math.Max(hunk.NewCount, 1) - 1;

    static bool SamePath(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
        catch (Exception) { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
    }
}

using VsAcp.Core.Abstractions;
using VsAcp.Core.Services;

namespace VsAcp.Core.Tests;

public class HunkNavigationTests
{
    static string L(params string[] lines) => string.Join("\n", lines) + "\n";

    // Ten lines, with lines 2 and 6 (0-based) changed: two hunks.
    static PendingChange TwoHunks(string path, DiffSource source = DiffSource.Agent) =>
        new(path, FileText.FromText(L("0", "1", "2", "3", "4", "5", "6", "7", "8", "9")),
            L("0", "1", "two", "3", "4", "5", "six", "7", "8", "9"), DiffKind.Modified, source);

    static (string, int)? Go(IEnumerable<PendingChange> changes, string? path, int line, bool forward) =>
        HunkNavigation.Adjacent(changes, path, line, forward) is { } found ? (found.Change.FilePath, found.Hunk.NewStart) : null;

    [Fact]
    public void Within_a_file_next_and_previous_step_from_the_caret()
    {
        var a = TwoHunks(@"C:\ws\a.txt");

        Assert.Equal((@"C:\ws\a.txt", 2), Go(new[] { a }, a.FilePath, 0, forward: true));
        Assert.Equal((@"C:\ws\a.txt", 6), Go(new[] { a }, a.FilePath, 2, forward: true));  // on a hunk: the next one
        Assert.Equal((@"C:\ws\a.txt", 2), Go(new[] { a }, a.FilePath, 6, forward: false)); // on a hunk: the one before
        Assert.Equal((@"C:\ws\a.txt", 6), Go(new[] { a }, a.FilePath, 9, forward: false));
    }

    [Fact]
    public void Past_the_last_change_of_a_file_it_goes_on_to_the_next_file_and_wraps()
    {
        var a = TwoHunks(@"C:\ws\a.txt");
        var b = TwoHunks(@"C:\ws\b.txt");
        var list = new[] { b, a };

        Assert.Equal((@"C:\ws\b.txt", 2), Go(list, a.FilePath, 6, forward: true));
        Assert.Equal((@"C:\ws\a.txt", 2), Go(list, b.FilePath, 6, forward: true));  // wraps to the first
        Assert.Equal((@"C:\ws\b.txt", 6), Go(list, a.FilePath, 2, forward: false)); // wraps to the last
        Assert.Equal((@"C:\ws\a.txt", 2), Go(new[] { a }, a.FilePath, 6, forward: true)); // one file: back to its top
    }

    [Fact]
    public void It_follows_the_lists_order_and_skips_deleted_files()
    {
        var other = TwoHunks(@"C:\ws\a-other.txt", DiffSource.Scan);
        var agent = TwoHunks(@"C:\ws\z-agent.txt");
        var deleted = new PendingChange(@"C:\ws\m-gone.txt", FileText.FromText(L("x")), "", DiffKind.Deleted);
        var list = new[] { other, deleted, agent };

        // The agent's files come first, as in the list, so "Other changes" follow them.
        Assert.Equal((@"C:\ws\a-other.txt", 2), Go(list, agent.FilePath, 6, forward: true));
        Assert.Equal((@"C:\ws\z-agent.txt", 2), Go(list, other.FilePath, 6, forward: true));
    }

    [Fact]
    public void From_a_file_with_no_changes_it_starts_at_either_end_of_the_list()
    {
        var a = TwoHunks(@"C:\ws\a.txt");
        var b = TwoHunks(@"C:\ws\b.txt");

        Assert.Equal((@"C:\ws\a.txt", 2), Go(new[] { a, b }, @"C:\ws\unrelated.txt", 5, forward: true));
        Assert.Equal((@"C:\ws\b.txt", 6), Go(new[] { a, b }, null, 0, forward: false));
        Assert.Null(Go(Array.Empty<PendingChange>(), null, 0, forward: true));
    }
}

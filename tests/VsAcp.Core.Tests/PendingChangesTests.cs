using System.Text;
using Microsoft.Extensions.Options;
using VsAcp.Core.Abstractions;
using VsAcp.Core.Configuration;
using VsAcp.Core.Services;
using VsAcp.Core.Tests.Support;

namespace VsAcp.Core.Tests;

/// <summary>
/// The pending-changes list without Visual Studio: an Undo writes the original back byte for byte, and the list is
/// saved with its chat and listed again (compared with the disk) when the chat opens after a restart.
/// </summary>
public sealed class PendingChangesTests : IDisposable
{
    static readonly byte[] Bom = { 0xEF, 0xBB, 0xBF };

    readonly TempDirectory _dir = new("ws");
    readonly TestLog _log = new();
    readonly List<PendingChanges> _lists = new();

    public void Dispose()
    {
        foreach (var list in _lists) list.Dispose();
        _dir.Dispose();
    }

    IOptions<VsAcpOptions> Options() =>
        Microsoft.Extensions.Options.Options.Create(new VsAcpOptions { WorkingDirectory = _dir.Path, HasProjectDirectory = true });

    ShadowGitCheckpointService Checkpoints() => new(Options(), new TestLogger<ShadowGitCheckpointService>(_log));

    PendingChanges NewList()
    {
        var list = new PendingChanges(Checkpoints(), Options(), new TestLogger<PendingChanges>(_log));
        _lists.Add(list);
        return list;
    }

    static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

    void WriteBytes(string relative, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_dir.Combine(relative))!);
        File.WriteAllBytes(_dir.Combine(relative), bytes);
    }

    byte[] ReadBytes(string relative) => File.ReadAllBytes(_dir.Combine(relative));

    DiffRequest Report(string relative, byte[] original, DiffKind kind = DiffKind.Modified, DiffSource source = DiffSource.Agent)
    {
        var path = _dir.Combine(relative);
        return new DiffRequest
        {
            RequestId = Guid.NewGuid().ToString("N"),
            FilePath = path,
            OriginalContent = FileText.Decode(original).Text,
            OriginalBytes = kind == DiffKind.Added ? null : original,
            ProposedContent = File.Exists(path) ? File.ReadAllText(path) : "",
            Kind = kind,
            Source = source,
        };
    }

    // ---- exact originals ----

    [Fact]
    public void Undo_writes_the_original_back_with_its_byte_order_mark()
    {
        var original = Concat(Bom, Encoding.UTF8.GetBytes("line one\r\nline two\r\n"));
        WriteBytes("a.cs", Concat(Bom, Encoding.UTF8.GetBytes("line one\r\nchanged\r\n")));
        var list = NewList();
        list.Apply(Report("a.cs", original));

        list.Undo(_dir.Combine("a.cs"));

        Assert.Equal(original, ReadBytes("a.cs"));
    }

    [Fact]
    public void Undo_restores_utf16_and_bytes_that_are_not_valid_utf8()
    {
        var utf16 = Concat(new byte[] { 0xFF, 0xFE }, Encoding.Unicode.GetBytes("wide\n"));
        var latin1 = Encoding.GetEncoding(28591).GetBytes("café\n"); // 0xE9 alone is not UTF-8
        WriteBytes("wide.txt", Encoding.UTF8.GetBytes("changed\n"));
        WriteBytes("latin.txt", Encoding.UTF8.GetBytes("changed\n"));
        var list = NewList();
        list.Apply(Report("wide.txt", utf16));
        list.Apply(Report("latin.txt", latin1));

        list.UndoAll(null);

        Assert.Equal(utf16, ReadBytes("wide.txt"));
        Assert.Equal(latin1, ReadBytes("latin.txt"));
    }

    [Fact]
    public void After_keeping_a_hunk_undo_keeps_the_encoding()
    {
        var original = Concat(Bom, Encoding.UTF8.GetBytes("a\nb\nc\nd\ne\n"));
        WriteBytes("a.txt", Concat(Bom, Encoding.UTF8.GetBytes("A\nb\nc\nd\nE\n")));
        var list = NewList();
        list.Apply(Report("a.txt", original));
        var change = list.Get(_dir.Combine("a.txt"))!;

        list.KeepHunk(change, change.Hunks[0]);
        list.Undo(_dir.Combine("a.txt"));

        Assert.Equal(Concat(Bom, Encoding.UTF8.GetBytes("A\nb\nc\nd\ne\n")), ReadBytes("a.txt"));
    }

    // ---- saving ----

    [Fact]
    public async Task A_saved_list_comes_back_after_a_restart_with_its_exact_originals()
    {
        var original = Concat(Bom, Encoding.UTF8.GetBytes("before\n"));
        WriteBytes("edit.txt", Concat(Bom, Encoding.UTF8.GetBytes("after\n")));
        WriteBytes("made.txt", Encoding.UTF8.GetBytes("new\n"));
        var gone = Encoding.UTF8.GetBytes("was here\n");

        var list = NewList();
        await list.AttachStoreAsync("chat-1");
        list.Apply(Report("edit.txt", original));
        list.Apply(Report("made.txt", Array.Empty<byte>(), DiffKind.Added, DiffSource.Scan));
        list.Apply(Report("gone.txt", gone, DiffKind.Deleted));
        list.Dispose(); // VS closes

        var reopened = NewList();
        var listed = await reopened.AttachStoreAsync("chat-1");

        Assert.Equal(3, listed.Count);
        var edit = reopened.Get(_dir.Combine("edit.txt"))!;
        Assert.Equal((DiffKind.Modified, DiffSource.Agent, "after\n"), (edit.Kind, edit.Source, edit.NewContent));
        Assert.Equal((DiffKind.Added, DiffSource.Scan), (reopened.Get(_dir.Combine("made.txt"))!.Kind, reopened.Get(_dir.Combine("made.txt"))!.Source));
        Assert.Equal(DiffKind.Deleted, reopened.Get(_dir.Combine("gone.txt"))!.Kind);

        reopened.UndoAll(null);
        Assert.Equal(original, ReadBytes("edit.txt"));
        Assert.False(File.Exists(_dir.Combine("made.txt")));
        Assert.Equal(gone, ReadBytes("gone.txt"));
    }

    [Fact]
    public async Task Reopening_compares_the_saved_list_with_the_disk()
    {
        WriteBytes("reverted.txt", Encoding.UTF8.GetBytes("after\n"));
        WriteBytes("made.txt", Encoding.UTF8.GetBytes("new\n"));
        WriteBytes("removed.txt", Encoding.UTF8.GetBytes("after\n"));
        var list = NewList();
        await list.AttachStoreAsync("chat-1");
        list.Apply(Report("reverted.txt", Encoding.UTF8.GetBytes("before\n")));
        list.Apply(Report("made.txt", Array.Empty<byte>(), DiffKind.Added));
        list.Apply(Report("removed.txt", Encoding.UTF8.GetBytes("before\n")));
        list.Dispose();

        // While VS was closed: one file back to its original, the created one deleted, one modified file deleted.
        WriteBytes("reverted.txt", Encoding.UTF8.GetBytes("before\n"));
        File.Delete(_dir.Combine("made.txt"));
        File.Delete(_dir.Combine("removed.txt"));

        var reopened = NewList();
        var listed = await reopened.AttachStoreAsync("chat-1");

        Assert.Equal(new[] { _dir.Combine("removed.txt") }, listed);
        Assert.Equal(DiffKind.Deleted, reopened.Get(_dir.Combine("removed.txt"))!.Kind);
    }

    [Fact]
    public async Task Kept_files_are_not_listed_again_and_each_chat_has_its_own_list()
    {
        WriteBytes("a.txt", Encoding.UTF8.GetBytes("after\n"));
        WriteBytes("b.txt", Encoding.UTF8.GetBytes("after\n"));
        var list = NewList();
        await list.AttachStoreAsync("chat-1");
        list.Apply(Report("a.txt", Encoding.UTF8.GetBytes("before\n")));
        list.Apply(Report("b.txt", Encoding.UTF8.GetBytes("before\n")));
        list.Keep(_dir.Combine("a.txt"));
        list.Dispose();

        var reopened = NewList();
        Assert.Equal(new[] { _dir.Combine("b.txt") }, await reopened.AttachStoreAsync("chat-1"));
        Assert.Empty(await NewList().AttachStoreAsync("chat-2"));
    }

    [Fact]
    public async Task A_deleted_chat_leaves_no_saved_list_even_when_its_tab_closes_afterwards()
    {
        WriteBytes("a.txt", Encoding.UTF8.GetBytes("after\n"));
        var list = NewList();
        await list.AttachStoreAsync("chat-1");
        list.Apply(Report("a.txt", Encoding.UTF8.GetBytes("before\n")));

        list.DeleteStore();
        list.Dispose(); // the tab closes after the chat was deleted

        Assert.False(File.Exists(PendingChanges.PendingChangesFile(Path.Combine(_dir.Path, ".vs", "vsacp", "sessions"), "chat-1")));
        Assert.Empty(await NewList().AttachStoreAsync("chat-1"));
    }

    [Fact]
    public async Task The_list_is_saved_soon_after_a_change_without_closing()
    {
        WriteBytes("a.txt", Encoding.UTF8.GetBytes("after\n"));
        var list = NewList();
        await list.AttachStoreAsync("chat-1");
        list.Apply(Report("a.txt", Encoding.UTF8.GetBytes("before\n")));

        var file = PendingChanges.PendingChangesFile(Path.Combine(_dir.Path, ".vs", "vsacp", "sessions"), "chat-1");
        for (var i = 0; i < 100 && !File.Exists(file); i++) await Task.Delay(20);

        Assert.True(File.Exists(file), _log.ToString());
        Assert.Contains("a.txt", File.ReadAllText(file));
    }
}

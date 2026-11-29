using System.Text;
using VsAcp.Core.Services;
using VsAcp.Core.Tests.Support;

namespace VsAcp.Core.Tests;

public sealed class ClientWritesTests : IDisposable
{
    readonly TempDirectory _dir = new("ws");

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void A_file_is_unchanged_while_it_holds_what_the_undo_wrote()
    {
        var writes = new ClientWrites();
        _dir.Write("a.txt", "undone");
        writes.Wrote(_dir.Combine("a.txt"), File.ReadAllBytes(_dir.Combine("a.txt")));

        Assert.True(writes.IsUnchanged(_dir.Combine("a.txt")));
        _dir.Write("a.txt", "edited again");
        Assert.False(writes.IsUnchanged(_dir.Combine("a.txt")));
        Assert.False(writes.IsUnchanged(_dir.Combine("never-written.txt")));
    }

    [Fact]
    public void A_file_the_undo_deleted_is_unchanged_while_it_is_gone()
    {
        var writes = new ClientWrites();
        writes.Wrote(_dir.Combine("gone.txt"), null);

        Assert.True(writes.IsUnchanged(_dir.Combine("gone.txt")));
        _dir.Write("gone.txt", "back");
        Assert.False(writes.IsUnchanged(_dir.Combine("gone.txt")));
    }

    [Fact]
    public void A_new_turn_forgets_the_undos()
    {
        var writes = new ClientWrites();
        _dir.Write("a.txt", "undone");
        writes.RecordCurrent(_dir.Combine("a.txt"));

        writes.Clear();

        Assert.False(writes.IsUnchanged(_dir.Combine("a.txt")));
    }

    [Fact]
    public void The_blob_id_is_gits()
    {
        // git hash-object of "hello\n"
        Assert.Equal("ce013625030ba8dba906f756967f9e9ca394464a", ClientWrites.GitBlobId(Encoding.ASCII.GetBytes("hello\n")));
    }
}

using VsAcp.Core.Abstractions;
using VsAcp.Core.Models;
using VsAcp.Core.Services;

namespace VsAcp.Core.Tests;

/// <summary>Where a chat's conversation can be cut cleanly for "Revert to here" and "Fork from here".</summary>
public class CutPointsTests
{
    private static PersistedMessage User(int ordinal) => new() { Id = "u" + ordinal, Ordinal = ordinal, ItemType = "User" };

    private static PersistedMessage Reply(int ordinal, string? agentMessageId) =>
        new() { Id = "a" + ordinal, Ordinal = ordinal, ItemType = "Assistant", Content = "reply", AgentMessageId = agentMessageId };

    private static PersistedMessage Item(int ordinal, string type, string? agentMessageId = null) =>
        new() { Id = type + ordinal, Ordinal = ordinal, ItemType = type, AgentMessageId = agentMessageId };

    private static CutPoint At(PersistedMessage[] messages, string id) => CutPoints.At(CutPoints.Shape(messages), id);

    [Fact]
    public void The_first_user_message_keeps_nothing()
    {
        var messages = new[] { Item(0, "Notice"), User(1), Reply(2, "m2") };

        Assert.Equal(CutPoint.Fresh, At(messages, "u1"));
    }

    [Fact]
    public void A_user_message_after_a_reply_forks_at_that_reply()
    {
        var messages = new[] { User(0), Item(1, "ToolStep"), Reply(2, "m2"), User(3) };

        Assert.Equal(new CutPoint(CutKind.Fork, "m2"), At(messages, "u3"));
    }

    [Fact]
    public void Notices_and_compactions_between_the_reply_and_the_message_do_not_count()
    {
        var messages = new[] { User(0), Reply(1, "m1"), Item(2, "Compaction"), Item(3, "Notice"), User(4) };

        Assert.Equal(new CutPoint(CutKind.Fork, "m1"), At(messages, "u4"));
    }

    [Theory]
    [InlineData("ToolStep")] // the turn was stopped mid-tool, or ended on a tool call
    [InlineData("Thinking")]
    [InlineData("User")]     // a turn with no output at all
    public void A_user_message_after_a_turn_that_did_not_end_on_a_reply_has_no_cut(string last)
    {
        var messages = new[] { User(0), Reply(1, "m1"), Item(2, last, "m2"), User(3) };

        Assert.Equal(CutPoint.None, At(messages, "u3"));
    }

    [Fact]
    public void A_reply_without_an_agent_message_id_has_no_cut()
    {
        var messages = new[] { User(0), Reply(1, null), User(2) };

        Assert.Equal(CutPoint.None, At(messages, "u2"));
        Assert.Equal(CutPoint.None, At(messages, "a1"));
    }

    [Fact]
    public void A_reply_that_ends_its_turn_forks_at_itself()
    {
        var messages = new[] { User(0), Reply(1, "m1"), Item(2, "Notice"), User(3), Reply(4, "m4") };

        Assert.Equal(new CutPoint(CutKind.Fork, "m1"), At(messages, "a1"));
        Assert.Equal(new CutPoint(CutKind.Fork, "m4"), At(messages, "a4"));
    }

    [Fact]
    public void A_reply_in_the_middle_of_a_turn_has_no_cut()
    {
        // Its agent message also carries the tool call after it: a fork there would cut that call from its result.
        var messages = new[] { User(0), Reply(1, "m1"), Item(2, "ToolStep"), Reply(3, "m3") };

        Assert.Equal(CutPoint.None, At(messages, "a1"));
    }

    [Fact]
    public void Other_kinds_of_message_and_unknown_ids_have_no_cut()
    {
        var messages = new[] { User(0), Item(1, "ToolStep"), Item(2, "Thinking", "m2"), Reply(3, "m3") };

        Assert.Equal(CutPoint.None, At(messages, "ToolStep1"));
        Assert.Equal(CutPoint.None, At(messages, "Thinking2"));
        Assert.Equal(CutPoint.None, At(messages, "missing"));
    }

    [Fact]
    public void Persisted_messages_are_taken_in_creation_order()
    {
        var messages = new[] { User(3), Reply(2, "m2"), User(0), Reply(1, "m1") };

        Assert.Equal(new CutPoint(CutKind.Fork, "m2"), At(messages, "u3"));
        Assert.Equal(CutPoint.Fresh, At(messages, "u0"));
    }
}

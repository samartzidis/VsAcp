using VsAcp.Core.Abstractions;
using VsAcp.Core.Models;

namespace VsAcp.Core.Services;

/// <summary>How the agent's conversation can be cut at a point of the chat ("Revert to here", "Fork from here").</summary>
public enum CutKind
{
    /// <summary>No clean cut: the agent could not be given the conversation up to here, so the action is not offered.</summary>
    None,

    /// <summary>Nothing would be kept (the first message): a new agent session, with any agent.</summary>
    Fresh,

    /// <summary>The kept part ends on a reply that ends its turn: the agent session is forked at that reply.</summary>
    Fork
}

/// <summary>A cut point: its kind, and for <see cref="CutKind.Fork"/> the agent message id the session is forked at.</summary>
public readonly record struct CutPoint(CutKind Kind, string? AgentMessageId = null)
{
    public static readonly CutPoint None = new(CutKind.None);
    public static readonly CutPoint Fresh = new(CutKind.Fresh);
}

/// <summary>
/// Where a chat's conversation can be cut so the agent keeps exactly the conversation the chat keeps. The agent session
/// is copied with <c>session/fork</c> up to an agent message id, so a cut is clean only after a reply that has an id
/// and ends its turn: a reply in the middle of a turn shares its agent message with the tool call after it, so a fork
/// there would cut that call from its result; a tool step or thinking has no id to fork at. There is no text fallback:
/// where no clean cut exists, the chat does not offer the action.
/// </summary>
public static class CutPoints
{
    /// <summary>The cut at the message <paramref name="index"/>: before it for a user message, after it for a reply.</summary>
    public static CutPoint At(IReadOnlyList<(string Id, ChatItemType Type, string? AgentMessageId)> messages, int index)
    {
        if (index < 0 || index >= messages.Count) return CutPoint.None;
        return messages[index].Type switch
        {
            ChatItemType.User => BeforeUserMessage(messages, index),
            ChatItemType.Assistant => AfterReply(messages, index),
            _ => CutPoint.None
        };
    }

    /// <summary>The cut at the message <paramref name="messageId"/>, as for its index; <see cref="CutPoint.None"/> for an unknown id.</summary>
    public static CutPoint At(IReadOnlyList<(string Id, ChatItemType Type, string? AgentMessageId)> messages, string messageId)
    {
        for (var i = 0; i < messages.Count; i++)
        {
            if (messages[i].Id == messageId) return At(messages, i);
        }
        return CutPoint.None;
    }

    // Everything before the user message at index: forked at the reply right before it, or nothing kept.
    static CutPoint BeforeUserMessage(IReadOnlyList<(string Id, ChatItemType Type, string? AgentMessageId)> messages, int index)
    {
        for (var i = index - 1; i >= 0; i--)
        {
            var (_, type, agentMessageId) = messages[i];
            if (IsAside(type)) continue;
            // Right before a user message, a reply ends its turn by definition.
            return type == ChatItemType.Assistant && agentMessageId is { Length: > 0 }
                ? new CutPoint(CutKind.Fork, agentMessageId)
                : CutPoint.None;
        }
        return CutPoint.Fresh;
    }

    // Everything up to and including the reply at index: only when it has an id and ends its turn.
    static CutPoint AfterReply(IReadOnlyList<(string Id, ChatItemType Type, string? AgentMessageId)> messages, int index)
    {
        if (messages[index].AgentMessageId is not { Length: > 0 } id)
            return CutPoint.None;

        for (var i = index + 1; i < messages.Count; i++)
        {
            if (IsAside(messages[i].Type)) continue;
            return messages[i].Type == ChatItemType.User ? new CutPoint(CutKind.Fork, id) : CutPoint.None;
        }
        return new CutPoint(CutKind.Fork, id);
    }

    /// <summary>The persisted messages in creation order, as <see cref="At"/> takes them.</summary>
    public static List<(string Id, ChatItemType Type, string? AgentMessageId)> Shape(IEnumerable<PersistedMessage> messages) =>
        messages.OrderBy(m => m.Ordinal)
            .Select(m => (m.Id, Enum.TryParse<ChatItemType>(m.ItemType, out var type) ? type : ChatItemType.ToolStep, m.AgentMessageId))
            .ToList();

    /// <summary>The chat's messages in order, as <see cref="At"/> takes them.</summary>
    public static List<(string Id, ChatItemType Type, string? AgentMessageId)> Shape(IEnumerable<ChatMessage> messages) =>
        messages.OrderBy(m => m.Ordinal).Select(m => (m.Id, m.Type, m.AgentMessageId)).ToList();

    // Notices are transient and compactions are the agent's own bookkeeping: neither is a turn's content.
    static bool IsAside(ChatItemType type) => type is ChatItemType.Notice or ChatItemType.Compaction;
}

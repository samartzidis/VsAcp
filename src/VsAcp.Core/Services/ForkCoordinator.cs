using System.Text.Json;
using VsAcp.Core.Abstractions;
using VsAcp.Core.Models;

namespace VsAcp.Core.Services;

/// <summary>What <see cref="ForkCoordinator.ForkAsync"/> made: the new chat, and how its agent gets the conversation.</summary>
public sealed class ForkResult
{
    /// <summary>The new chat's index entry; its <see cref="SessionEntry.AcpSessionId"/> is the forked agent session, if any.</summary>
    public required SessionEntry Entry { get; init; }

    /// <summary>The messages copied into the new chat, in creation order.</summary>
    public required IReadOnlyList<PersistedMessage> Messages { get; init; }

    /// <summary>
    /// The agent session was forked, so the new chat's agent resumes the real conversation. Otherwise nothing was kept
    /// (a fork from the first message) and the new chat starts a new agent session.
    /// </summary>
    public bool AgentForked { get; init; }

    /// <summary>Forked from a user message: that message, to put back into the new chat's input.</summary>
    public PersistedMessage? Draft { get; init; }
}

/// <summary>
/// "Fork from here": copies a chat up to one of its messages into a new chat. From a reply, the new chat keeps
/// everything up to and including it; from a user message, everything before it, and that message goes into the new
/// chat's input. The conversation is forked, the workspace files are not.
/// <para>
/// The source chat's agent copies its session up to there (<c>session/fork</c>) and the new chat resumes the copy; this
/// needs a clean cut (<see cref="CutPoints"/>: a reply that ends its turn), and a fork the agent cannot do throws
/// before the chat is made. A fork from the first message keeps nothing and needs no agent fork. The copied user messages get
/// copies of their checkpoints: the shadow repo is shared, and a revert in the source chat deletes the checkpoints of
/// the messages it discards.
/// </para>
/// </summary>
public sealed class ForkCoordinator
{
    private readonly ICheckpointService? _checkpointService;
    private readonly IChatService? _sourceAgent;

    public ForkCoordinator(ICheckpointService? checkpointService, IChatService? sourceAgent)
    {
        _checkpointService = checkpointService;
        _sourceAgent = sourceAgent;
    }

    public async Task<ForkResult> ForkAsync(ISessionStore store, string sourceSessionId, string messageId)
    {
        var allMessages = await store.GetMessagesAsync(sourceSessionId);
        var target = allMessages.FirstOrDefault(m => m.Id == messageId)
            ?? throw new InvalidOperationException($"Message {messageId} is not a message of chat {sourceSessionId}; nothing was forked.");

        var fromUser = target.ItemType == nameof(ChatItemType.User);
        var kept = allMessages
            .Where(m => fromUser ? m.Ordinal < target.Ordinal : m.Ordinal <= target.Ordinal)
            .OrderBy(m => m.Ordinal)
            .ToList();

        // Only where the agent's conversation can be cut cleanly (CutPoints): the chat offers no Fork elsewhere, and a
        // request for one anyway is refused before a chat is made.
        var cut = CutPoints.At(CutPoints.Shape(allMessages), messageId);
        if (cut.Kind == CutKind.None)
            throw new ForkFailedException("The agent's conversation cannot be cut at this message.");
        string? agentSessionId = null;
        if (cut.Kind == CutKind.Fork)
        {
            if (_sourceAgent is null)
                throw new ForkFailedException("The chat has no agent to fork.");
            agentSessionId = await _sourceAgent.ForkSessionForOtherChatAsync(cut.AgentMessageId!);
        }
        Serilog.Log.Information("[Fork] Forking chat {SessionId} at {MessageId} ({Kept} messages kept): {Outcome}",
            sourceSessionId, messageId, kept.Count, agentSessionId is not null ? $"agent session forked as {agentSessionId}"
                : "nothing kept, the new chat starts a new agent session");

        var checkpointIds = kept.Select(m => m.CheckpointId).OfType<string>().ToList();
        IReadOnlyDictionary<string, string> checkpointCopies = _checkpointService is not null && checkpointIds.Count > 0
            ? await _checkpointService.CloneCheckpointsAsync(checkpointIds)
            : new Dictionary<string, string>();

        var source = (await store.GetSessionIndexAsync()).FirstOrDefault(e => e.Id == sourceSessionId);
        var entry = await store.CreateSessionAsync($"Fork of {source?.Title ?? "chat"}");
        // Locked, or the agent's title for its copy ("<title> (fork)", published without the suffix) would replace it.
        entry.TitleLocked = true;
        entry.AcpSessionId = agentSessionId;
        entry.AgentCommand = source?.AgentCommand;
        entry.AgentArgs = source?.AgentArgs;
        entry.AgentPreset = source?.AgentPreset;
        await store.UpdateSessionAsync(entry);

        var messages = kept.Select(m => Copy(m, checkpointCopies)).ToList();
        foreach (var message in messages)
            await store.AppendMessageAsync(entry.Id, message);

        return new ForkResult
        {
            Entry = entry,
            Messages = messages,
            AgentForked = agentSessionId is not null,
            Draft = fromUser ? target : null
        };
    }

    // A message of the new chat: the same content, with its own copy of the checkpoint (none if it could not be copied:
    // the original belongs to the source chat, whose revert may delete it).
    private static PersistedMessage Copy(PersistedMessage message, IReadOnlyDictionary<string, string> checkpointCopies)
    {
        var copy = JsonSerializer.Deserialize<PersistedMessage>(JsonSerializer.Serialize(message))!;
        copy.CheckpointId = message.CheckpointId is not null && checkpointCopies.TryGetValue(message.CheckpointId, out var id) ? id : null;
        return copy;
    }
}
